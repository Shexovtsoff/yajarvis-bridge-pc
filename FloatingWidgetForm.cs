using System.Drawing.Drawing2D;
using System.Text.Json.Nodes;

namespace YajarvisHub;

/// <summary>
/// Rich compact borderless always-on-top native floating widget (zero WebView2 / GDI+ only).
/// Matches all 3 app themes (`jarvis` amber, `bridge` blue, `emerald` green) with large clickable buttons.
/// </summary>
public sealed class FloatingWidgetForm : Form
{
    private const int SlimW = 224;
    private const int WideW = 456;
    private const int CompactH = 74;
    private const int ExpandedH = 196;

    private readonly BridgeEngine _engine;
    private readonly Action _openPanel;
    private readonly System.Windows.Forms.Timer _timer;

    private bool _dragging;
    private bool _volDragging;
    private Point _dragStartMouse;
    private Point _dragStartForm;
    private bool _movedDuringDrag;
    private bool _wide;
    private bool _expanded;

    // Large easy-to-click compact row hitboxes (34x34 buttons!)
    private readonly Rectangle _orbRect = new(12, 12, 50, 50);
    private readonly Rectangle _btnWideRect = new(180, 20, 34, 34); // stays pinned so collapse/expand never moves under cursor
    private readonly Rectangle _btnPrevRect = new(219, 20, 34, 34);
    private readonly Rectangle _btnPlayRect = new(258, 20, 34, 34);
    private readonly Rectangle _btnNextRect = new(297, 20, 34, 34);
    private readonly Rectangle _btnMicRect = new(336, 20, 34, 34);
    private readonly Rectangle _btnExpRect = new(375, 20, 34, 34);
    private readonly Rectangle _btnPanelRect = new(414, 20, 34, 34);

    // Expanded drawer hitboxes
    private readonly Rectangle _wwBtnRect = new(14, 84, 126, 30);
    private readonly Rectangle _muteBtnRect = new(148, 84, 72, 30);
    private readonly Rectangle _volBarRect = new(230, 88, 212, 22);
    private readonly Rectangle[] _routeRects =
    {
        new(14, 124, 102, 30),
        new(122, 124, 102, 30),
        new(230, 124, 102, 30),
        new(338, 124, 104, 30),
    };
    private static readonly (string id, string label)[] Routes =
    {
        ("self", "ПК"),
        ("station", "Колонка"),
        ("both", "Оба"),
        ("all", "Все"),
    };

    // Exact theme palette matching Web/index.html
    private Color _bg = Color.FromArgb(17, 17, 22);
    private Color _surface = Color.FromArgb(34, 34, 42);
    private Color _border = Color.FromArgb(42, 42, 51);
    private Color _text = Color.FromArgb(237, 237, 242);
    private Color _muted = Color.FromArgb(156, 156, 171);
    private Color _accent = Color.FromArgb(244, 122, 46);
    private Color _accentSoft = Color.FromArgb(52, 244, 122, 46);

    private string _dialogState = "";
    private bool _connected;
    private bool _micMuted;
    private bool _mutedVol;
    private bool _wwEnabled = true;
    private string _route = "self";
    private int _volume = 85;
    private string _nodeName = "";
    private float _micLevel, _rxLevel, _wakeProb;

    public FloatingWidgetForm(BridgeEngine engine, Action openPanel)
    {
        _engine = engine;
        _openPanel = openPanel;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        StartPosition = FormStartPosition.Manual;
        Size = new Size(SlimW, CompactH);

        ApplyConfig();

        _timer = new System.Windows.Forms.Timer { Interval = 100 };
        _timer.Tick += (_, _) => RefreshState();
        _timer.Start();

        MouseDown += OnWidgetMouseDown;
        MouseMove += OnWidgetMouseMove;
        MouseUp += OnWidgetMouseUp;
        MouseDoubleClick += (_, e) =>
        {
            if (!HitAnyButton(e.Location)) _openPanel();
        };
    }

    private void ApplyThemePalette(string theme)
    {
        switch (theme)
        {
            case "bridge": // Blue (default :root)
                _bg = Color.FromArgb(17, 23, 36);
                _surface = Color.FromArgb(24, 32, 50);
                _border = Color.FromArgb(37, 48, 71);
                _text = Color.FromArgb(238, 242, 248);
                _muted = Color.FromArgb(139, 152, 178);
                _accent = Color.FromArgb(56, 189, 248);
                _accentSoft = Color.FromArgb(46, 56, 189, 248);
                break;
            case "emerald": // Graphite / Emerald
                _bg = Color.FromArgb(19, 25, 25);
                _surface = Color.FromArgb(27, 36, 36);
                _border = Color.FromArgb(39, 52, 52);
                _text = Color.FromArgb(237, 243, 242);
                _muted = Color.FromArgb(141, 160, 157);
                _accent = Color.FromArgb(52, 211, 153);
                _accentSoft = Color.FromArgb(46, 52, 211, 153);
                break;
            default: // jarvis (Amber)
                _bg = Color.FromArgb(26, 26, 33);
                _surface = Color.FromArgb(34, 34, 42);
                _border = Color.FromArgb(42, 42, 51);
                _text = Color.FromArgb(237, 237, 242);
                _muted = Color.FromArgb(156, 156, 171);
                _accent = Color.FromArgb(244, 122, 46);
                _accentSoft = Color.FromArgb(52, 244, 122, 46);
                break;
        }
        BackColor = _bg;
    }

    public void ApplyConfig()
    {
        var ui = _engine.Config.Get()["ui"]!;
        TopMost = ui["widget_always_on_top"]?.GetValue<bool>() != false;
        Opacity = Math.Clamp(JsonUtil.AsDouble(ui["widget_opacity"], 0.96), 0.45, 1.0);
        _wide = ui["widget_wide"]?.GetValue<bool>() == true;
        _expanded = _wide && ui["widget_expanded"]?.GetValue<bool>() == true;
        Size = new Size(_wide ? WideW : SlimW, _expanded ? ExpandedH : CompactH);
        ApplyThemePalette(ui["theme"]?.ToString() ?? "jarvis");
        ApplyRoundedRegion(18);

        var screen = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        int x = JsonUtil.AsNullableInt(ui["widget_x"]) ?? (screen.Right - Width - 28);
        int y = JsonUtil.AsNullableInt(ui["widget_y"]) ?? (screen.Bottom - Height - 28);
        Location = new Point(Math.Clamp(x, screen.Left - 20, screen.Right - 40), Math.Clamp(y, screen.Top, screen.Bottom - 30));
        Invalidate();
    }

    private void ApplyRoundedRegion(int radius)
    {
        using var path = new GraphicsPath();
        int d = radius * 2;
        path.AddArc(0, 0, d, d, 180, 90);
        path.AddArc(Width - d, 0, d, d, 270, 90);
        path.AddArc(Width - d, Height - d, d, d, 0, 90);
        path.AddArc(0, Height - d, d, d, 90, 90);
        path.CloseFigure();
        Region = new Region(path);
    }

    private bool HitAnyButton(Point p)
    {
        if (_orbRect.Contains(p) || _btnWideRect.Contains(p))
            return true;
        if (_wide && (_btnPrevRect.Contains(p) || _btnPlayRect.Contains(p) ||
                      _btnNextRect.Contains(p) || _btnMicRect.Contains(p) ||
                      _btnExpRect.Contains(p) || _btnPanelRect.Contains(p)))
            return true;
        if (_wide && _expanded && (_wwBtnRect.Contains(p) || _muteBtnRect.Contains(p) || _volBarRect.Contains(p) ||
                                   _routeRects.Any(r => r.Contains(p))))
            return true;
        return false;
    }

    private void RefreshState()
    {
        if (!Visible) return;
        var s = _engine.Snapshot();
        var cfg = s["config"]!;
        ApplyThemePalette(cfg["ui"]?["theme"]?.ToString() ?? "jarvis");
        _connected = s["connected"]?.GetValue<bool>() == true;
        _dialogState = s["dialog_state"]?.ToString() ?? "";
        _micMuted = s["mic_muted"]?.GetValue<bool>() == true;
        _mutedVol = cfg["audio"]?["muted"]?.GetValue<bool>() == true;
        _volume = JsonUtil.AsInt(cfg["audio"]?["volume"], 85);
        _wwEnabled = cfg["wakeword"]?["enabled"]?.GetValue<bool>() != false;
        _route = cfg["connection"]?["reply_target"]?.ToString() ?? "self";
        _nodeName = s["node_name"]?.ToString() ?? "";
        _micLevel = (float)JsonUtil.AsDouble(s["mic_level"], 0);
        _rxLevel = (float)JsonUtil.AsDouble(s["rx_level"], 0);
        _wakeProb = (float)JsonUtil.AsDouble(s["wake_prob"], 0);
        Invalidate();
    }

    private void SetVolumeFromPoint(int x)
    {
        float frac = Math.Clamp((x - _volBarRect.X) / (float)_volBarRect.Width, 0f, 1f);
        int vol = (int)Math.Round(frac * 150f);
        _volume = vol;
        _engine.ApplyConfigPatch(new JsonObject { ["audio"] = new JsonObject { ["volume"] = vol, ["muted"] = false } });
    }

    private void OnWidgetMouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        if (_expanded && _volBarRect.Contains(e.Location))
        {
            _volDragging = true;
            SetVolumeFromPoint(e.X);
            return;
        }
        if (HitAnyButton(e.Location)) return;
        _dragging = true;
        _movedDuringDrag = false;
        _dragStartMouse = Cursor.Position;
        _dragStartForm = Location;
    }

    private void OnWidgetMouseMove(object? sender, MouseEventArgs e)
    {
        if (_volDragging) { SetVolumeFromPoint(e.X); return; }
        if (!_dragging) return;
        var cur = Cursor.Position;
        int dx = cur.X - _dragStartMouse.X;
        int dy = cur.Y - _dragStartMouse.Y;
        if (Math.Abs(dx) > 2 || Math.Abs(dy) > 2) _movedDuringDrag = true;
        Location = new Point(_dragStartForm.X + dx, _dragStartForm.Y + dy);
    }

    private void OnWidgetMouseUp(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        if (_volDragging) { _volDragging = false; return; }
        if (_dragging)
        {
            _dragging = false;
            if (_movedDuringDrag)
                _engine.Config.Update(new JsonObject { ["ui"] = new JsonObject { ["widget_x"] = Left, ["widget_y"] = Top } });
            return;
        }

        if (_orbRect.Contains(e.Location))
        {
            _engine.Trigger("widget");
        }
        else if (_btnWideRect.Contains(e.Location))
        {
            _wide = !_wide;
            if (!_wide) _expanded = false;
            _engine.Config.Update(new JsonObject
            {
                ["ui"] = new JsonObject
                {
                    ["widget_wide"] = _wide,
                    ["widget_expanded"] = _expanded
                }
            });
            Size = new Size(_wide ? WideW : SlimW, _expanded ? ExpandedH : CompactH);
            ApplyRoundedRegion(18);
            Invalidate();
        }
        else if (!_wide) return;
        else if (_btnPrevRect.Contains(e.Location)) _engine.Media("prev");
        else if (_btnPlayRect.Contains(e.Location)) _engine.Media("play_pause");
        else if (_btnNextRect.Contains(e.Location)) _engine.Media("next");
        else if (_btnMicRect.Contains(e.Location))
            _engine.ToggleMicMute();
        else if (_btnExpRect.Contains(e.Location))
        {
            _expanded = !_expanded;
            _engine.Config.Update(new JsonObject { ["ui"] = new JsonObject { ["widget_expanded"] = _expanded } });
            Size = new Size(WideW, _expanded ? ExpandedH : CompactH);
            ApplyRoundedRegion(18);
            Invalidate();
        }
        else if (_btnPanelRect.Contains(e.Location)) _openPanel();
        else if (_expanded)
        {
            if (_wwBtnRect.Contains(e.Location))
                _engine.ToggleWakeWord();
            else if (_muteBtnRect.Contains(e.Location))
                _engine.ApplyConfigPatch(new JsonObject { ["audio"] = new JsonObject { ["muted"] = !_mutedVol } });
            else
            {
                for (int i = 0; i < _routeRects.Length; i++)
                {
                    if (_routeRects[i].Contains(e.Location))
                    {
                        _engine.ApplyConfigPatch(new JsonObject { ["connection"] = new JsonObject { ["reply_target"] = Routes[i].id } });
                        break;
                    }
                }
            }
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(_bg);

        using (var borderPen = new Pen(_connected ? Color.FromArgb(135, _accent) : _border, 1.6f))
        {
            using var path = new GraphicsPath();
            int d = 34;
            path.AddArc(1, 1, d, d, 180, 90);
            path.AddArc(Width - d - 2, 1, d, d, 270, 90);
            path.AddArc(Width - d - 2, Height - d - 2, d, d, 0, 90);
            path.AddArc(1, Height - d - 2, d, d, 90, 90);
            path.CloseFigure();
            g.DrawPath(borderPen, path);
        }

        // Pulsing Orb
        bool active = _dialogState is "listening" or "thinking" or "speaking";
        var orbColor = _dialogState switch
        {
            "listening" => Color.FromArgb(34, 197, 94),
            "thinking" => Color.FromArgb(251, 191, 36),
            "speaking" => _accent,
            _ => _connected ? _accent : _muted
        };
        float cx = _orbRect.X + _orbRect.Width / 2f, cy = _orbRect.Y + _orbRect.Height / 2f;
        float rOuter = active ? 22f + (float)(Math.Sin(Environment.TickCount64 / 200.0) * 2.5) + _micLevel * 3f : 21f;
        using (var glow = new SolidBrush(Color.FromArgb(active ? 80 : 42, orbColor)))
            g.FillEllipse(glow, cx - rOuter, cy - rOuter, rOuter * 2, rOuter * 2);
        using (var core = new SolidBrush(orbColor))
            g.FillEllipse(core, cx - 14, cy - 14, 28, 28);
        using (var fIcon = new Font("Segoe UI", 11f, FontStyle.Bold))
        {
            var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(active ? "■" : "●", fIcon, Brushes.White, _orbRect, sf);
        }

        string title = string.IsNullOrEmpty(_nodeName) ? "Джарвис" : _nodeName;
        string sub = _dialogState switch
        {
            "listening" => "Слушаю…", "thinking" => "Думаю…", "speaking" => "Отвечаю…",
            _ => _connected ? "Онлайн" : "Нет связи"
        };
        using (var fTitle = new Font("Segoe UI", 10.0f, FontStyle.Bold))
        using (var fSub = new Font("Segoe UI", 8.2f))
        using (var brTitle = new SolidBrush(_text))
        using (var brSub = new SolidBrush(_connected ? _accent : _muted))
        {
            g.DrawString(title, fTitle, brTitle, new RectangleF(68, 17, 108, 20));
            g.DrawString(sub, fSub, brSub, new RectangleF(68, 38, 108, 18));
        }

        DrawMiniBtn(g, _btnWideRect, _wide ? "◂" : "▸", _wide ? _accentSoft : _surface, _wide ? _accent : _border);
        if (!_wide) return;

        DrawMiniBtn(g, _btnPrevRect, "⏮", _surface, _border);
        DrawMiniBtn(g, _btnPlayRect, "⏯", _surface, _border);
        DrawMiniBtn(g, _btnNextRect, "⏭", _surface, _border);
        DrawMicBtn(g, _btnMicRect, _micMuted, _micMuted ? Color.FromArgb(135, 42, 42) : _surface, _micMuted ? Color.FromArgb(239, 68, 68) : _border);
        DrawMiniBtn(g, _btnExpRect, _expanded ? "▴" : "▾", _surface, _border);
        DrawMiniBtn(g, _btnPanelRect, "⚙", _surface, _border);

        if (!_expanded) return;

        using var sepPen = new Pen(_border, 1f);
        g.DrawLine(sepPen, 14, 74, Width - 14, 74);

        DrawPill(g, _wwBtnRect, _wwEnabled ? "WW: Вкл" : "WW: Выкл", _wwEnabled ? _accentSoft : _surface, _wwEnabled ? _accent : _muted, _wwEnabled ? _accent : _border);
        DrawPill(g, _muteBtnRect, _mutedVol ? "Muted" : $"{_volume}%", _mutedVol ? Color.FromArgb(115, 42, 42) : _surface, _text, _border);

        // Volume slider bar (thick hit area & visible knob)
        using (var bgBr = new SolidBrush(_surface))
            g.FillRectangle(bgBr, _volBarRect.X, _volBarRect.Y + 7, _volBarRect.Width, 8);
        int vw = (int)(_volBarRect.Width * (_mutedVol ? 0f : Math.Clamp(_volume / 150f, 0f, 1f)));
        using (var fgBr = new SolidBrush(_accent))
            g.FillRectangle(fgBr, _volBarRect.X, _volBarRect.Y + 7, vw, 8);
        using (var knobBr = new SolidBrush(_text))
            g.FillEllipse(knobBr, _volBarRect.X + vw - 7, _volBarRect.Y + 4, 14, 14);

        for (int i = 0; i < Routes.Length; i++)
        {
            bool sel = _route == Routes[i].id;
            DrawPill(g, _routeRects[i], Routes[i].label, sel ? _accentSoft : _surface, sel ? _accent : _muted, sel ? _accent : _border);
        }

        DrawTinyMeter(g, 14, 162, 136, "RX", _rxLevel, _accent);
        DrawTinyMeter(g, 160, 162, 136, "MIC", _micLevel, Color.FromArgb(52, 211, 153));
        DrawTinyMeter(g, 306, 162, 136, "WW", _wakeProb, Color.FromArgb(167, 139, 250));
    }

    private static void DrawMicBtn(Graphics g, Rectangle r, bool muted, Color bg, Color border)
    {
        using var br = new SolidBrush(bg);
        using var pen = new Pen(border, 1.2f);
        g.FillEllipse(br, r);
        g.DrawEllipse(pen, r);

        float cx = r.X + r.Width / 2f;
        float cy = r.Y + r.Height / 2f;
        var fg = muted ? Color.FromArgb(255, 220, 220) : Color.White;
        using var micPen = new Pen(fg, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        using var micBr = new SolidBrush(fg);

        // Capsule body
        using (var cap = new GraphicsPath())
        {
            float mw = 6f, mh = 10f;
            float mx = cx - mw / 2f, my = cy - 7.5f;
            cap.AddArc(mx, my, mw, mw, 180, 180);
            cap.AddArc(mx, my + mh - mw, mw, mw, 0, 180);
            cap.CloseFigure();
            g.FillPath(micBr, cap);
        }
        // U-cradle & stand
        g.DrawArc(micPen, cx - 5.5f, cy - 4.5f, 11f, 9f, 0, 180);
        g.DrawLine(micPen, cx, cy + 4.5f, cx, cy + 8f);
        g.DrawLine(micPen, cx - 3.5f, cy + 8f, cx + 3.5f, cy + 8f);

        // Clear diagonal slash across microphone when muted
        if (muted)
        {
            using var bgSlash = new Pen(bg, 3.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            using var fgSlash = new Pen(Color.FromArgb(255, 110, 110), 2.1f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(bgSlash, cx - 7.5f, cy - 7.5f, cx + 7.5f, cy + 7.5f);
            g.DrawLine(fgSlash, cx - 7.5f, cy - 7.5f, cx + 7.5f, cy + 7.5f);
        }
    }

    private static void DrawMiniBtn(Graphics g, Rectangle r, string glyph, Color bg, Color border)
    {
        using var br = new SolidBrush(bg);
        using var pen = new Pen(border, 1f);
        g.FillEllipse(br, r);
        g.DrawEllipse(pen, r);
        using var f = new Font("Segoe UI Emoji", 10.5f);
        var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(glyph, f, Brushes.White, r, sf);
    }

    private static void DrawPill(Graphics g, Rectangle r, string text, Color bg, Color fg, Color border)
    {
        using var br = new SolidBrush(bg);
        using var pen = new Pen(border, 1f);
        using var path = new GraphicsPath();
        int d = 12;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        g.FillPath(br, path);
        g.DrawPath(pen, path);
        using var f = new Font("Segoe UI", 8.8f, FontStyle.Bold);
        using var fbr = new SolidBrush(fg);
        var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(text, f, fbr, r, sf);
    }

    private void DrawTinyMeter(Graphics g, int x, int y, int w, string label, float val, Color col)
    {
        using var f = new Font("Segoe UI", 7.5f, FontStyle.Bold);
        using var lbr = new SolidBrush(_muted);
        g.DrawString(label, f, lbr, x, y);
        using var bg = new SolidBrush(_surface);
        g.FillRectangle(bg, x, y + 15, w, 6);
        using var fg = new SolidBrush(col);
        g.FillRectangle(fg, x, y + 15, (int)(w * Math.Clamp(val, 0f, 1f)), 6);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }
}
