using System.Drawing.Drawing2D;
using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace YajarvisHub;

/// <summary>
/// Win32 host window that creates WebView2 ONLY when opened and disposes it
/// completely when closed to the system tray (0 msedgewebview2.exe processes in tray!).
/// Includes a sleek custom GDI+ dark pill switcher bar to jump between Bridge PC and
/// any discovered physical speaker (:8080) with zero WinForms scrollbar artifacts.
/// </summary>
public sealed class PanelForm : Form
{
    private readonly string _homeUrl;
    private readonly ConfigStore? _config;
    private readonly WebView2 _webView;
    private readonly SwitchBar _navBar;
    private bool _ready;
    private string? _pendingUrl;
    private string _activeSpeakerUrl = "";
    private double _zoomFactor = 1.0;
    private Rectangle _lastNormalBounds = new(0, 0, 1000, 840);
    private bool _boundsInitialized;

    public PanelForm(string url, int zoomPercent = 100, string theme = "jarvis", bool showSpeakerIcons = true, ConfigStore? config = null)
    {
        _homeUrl = url;
        _config = config;
        _zoomFactor = Math.Clamp(zoomPercent, 100, 150) / 100.0;
        Text = "Yajarvis Hub";
        MinimumSize = new Size(740, 560);
        BackColor = Color.FromArgb(14, 18, 28);
        RestoreBoundsFromConfig();

        using var icoStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("YajarvisHub.Assets.icon.ico");
        if (icoStream is not null) Icon = new Icon(icoStream);

        _navBar = new SwitchBar
        {
            Dock = DockStyle.Top,
            Height = 40,
            Visible = false
        };
        _navBar.SetTheme(theme);
        _navBar.SetShowIcons(showSpeakerIcons);
        _navBar.HomeClicked += () => NavigateHome();
        _navBar.SpeakerClicked += (spUrl, spName) => NavigateSpeaker(spUrl, spName);

        _webView = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(14, 18, 28) };
        Controls.Add(_webView);
        Controls.Add(_navBar);

        Load += async (_, _) =>
        {
            if (WindowState == FormWindowState.Normal) _lastNormalBounds = Bounds;
            _boundsInitialized = true;
            await InitWebViewAsync();
        };
        Move += (_, _) => TrackNormalBounds();
        Resize += (_, _) => TrackNormalBounds();
        ResizeEnd += (_, _) => TrackNormalBounds();
        FormClosing += (_, _) => SaveBounds();
    }

    private void RestoreBoundsFromConfig()
    {
        int w = 1000;
        int h = 840;
        int? x = null;
        int? y = null;
        bool maximized = false;

        if (_config?.Get()["ui"] is JsonObject ui)
        {
            w = Math.Clamp(JsonUtil.AsInt(ui["panel_width"], 1000), MinimumSize.Width, 4096);
            h = Math.Clamp(JsonUtil.AsInt(ui["panel_height"], 840), MinimumSize.Height, 4096);
            if (ui["panel_x"] is JsonValue jx && jx.TryGetValue<int>(out var px)) x = px;
            if (ui["panel_y"] is JsonValue jy && jy.TryGetValue<int>(out var py)) y = py;
            maximized = ui["panel_maximized"]?.GetValue<bool>() == true;
        }

        Width = w;
        Height = h;

        if (x.HasValue && y.HasValue)
        {
            var candidate = new Rectangle(x.Value, y.Value, w, h);
            bool visibleOnAnyScreen = Screen.AllScreens.Any(s =>
            {
                var inter = Rectangle.Intersect(s.WorkingArea, candidate);
                return inter.Width >= 100 && inter.Height >= 60;
            });
            if (visibleOnAnyScreen)
            {
                StartPosition = FormStartPosition.Manual;
                Location = candidate.Location;
                _lastNormalBounds = candidate;
            }
            else
            {
                StartPosition = FormStartPosition.CenterScreen;
                _lastNormalBounds = new Rectangle(0, 0, w, h);
            }
        }
        else
        {
            StartPosition = FormStartPosition.CenterScreen;
            _lastNormalBounds = new Rectangle(0, 0, w, h);
        }

        if (maximized) WindowState = FormWindowState.Maximized;
    }

    private void TrackNormalBounds()
    {
        if (!_boundsInitialized || IsDisposed || WindowState != FormWindowState.Normal) return;
        if (Width >= MinimumSize.Width && Height >= MinimumSize.Height)
            _lastNormalBounds = Bounds;
    }

    public void SaveBounds()
    {
        if (_config is null || IsDisposed) return;
        var rect = WindowState == FormWindowState.Normal ? Bounds : _lastNormalBounds;
        if (rect.Width < MinimumSize.Width || rect.Height < MinimumSize.Height) return;

        bool maximized = WindowState == FormWindowState.Maximized;
        var uiPatch = new JsonObject
        {
            ["panel_width"] = rect.Width,
            ["panel_height"] = rect.Height,
            ["panel_maximized"] = maximized
        };
        if (_boundsInitialized || (rect.X != 0 || rect.Y != 0))
        {
            uiPatch["panel_x"] = rect.X;
            uiPatch["panel_y"] = rect.Y;
        }
        _config.Update(new JsonObject { ["ui"] = uiPatch });
    }

    public void SetZoom(int zoomPercent)
    {
        _zoomFactor = Math.Clamp(zoomPercent, 100, 150) / 100.0;
        if (IsDisposed || !IsHandleCreated || !_ready) return;
        BeginInvoke(() =>
        {
            try { _webView.ZoomFactor = _zoomFactor; } catch { }
        });
    }

    public void SetTheme(string theme)
    {
        if (IsDisposed || !IsHandleCreated) return;
        BeginInvoke(() => _navBar.SetTheme(theme));
    }

    public void SetShowSpeakerIcons(bool show)
    {
        if (IsDisposed || !IsHandleCreated) return;
        BeginInvoke(() => _navBar.SetShowIcons(show));
    }

    public void UpdateSpeakerChips(List<SpeakerDiscovery.FoundSpeaker> speakers)
    {
        if (IsDisposed || !IsHandleCreated) return;
        BeginInvoke(() => _navBar.SetSpeakers(speakers, _activeSpeakerUrl));
    }

    public void NavigateSpeaker(string speakerUrl, string? displayName = null, List<SpeakerDiscovery.FoundSpeaker>? speakers = null)
    {
        _activeSpeakerUrl = speakerUrl;
        _navBar.Visible = true;
        var title = string.IsNullOrWhiteSpace(displayName) ? speakerUrl : $"{displayName} ({speakerUrl})";
        Text = $"Yajarvis Hub — {title}";
        if (speakers is not null) _navBar.SetSpeakers(speakers, _activeSpeakerUrl);
        else _navBar.SetActiveUrl(_activeSpeakerUrl);
        if (_ready && _webView.CoreWebView2 is not null)
            _webView.Source = new Uri(speakerUrl);
        else
            _pendingUrl = speakerUrl;
    }

    public void NavigateHome()
    {
        _activeSpeakerUrl = "";
        _navBar.Visible = false;
        Text = "Yajarvis Hub";
        _pendingUrl = null;
        if (_ready && _webView.CoreWebView2 is not null)
            _webView.Source = new Uri(_homeUrl);
    }

    private async Task InitWebViewAsync()
    {
        try
        {
            var userDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "YajarvisHub", "WebView2Cache");
            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
            await _webView.EnsureCoreWebView2Async(env);
            _webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            _webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
            try { _webView.ZoomFactor = _zoomFactor; } catch { }
            _ready = true;
            _webView.Source = new Uri(_pendingUrl ?? _homeUrl);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Не удалось запустить WebView2: {ex.Message}\nОткройте панель в браузере: {_homeUrl}",
                "Yajarvis Hub", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _webView.Dispose(); } catch { }
        }
        base.Dispose(disposing);
    }

    /// <summary>
    /// Crisp custom GDI+ dark pill bar (rounded corners, green online dots, zero white scrollbars).
    /// </summary>
    private sealed class SwitchBar : Control
    {
        private sealed record PillItem(Rectangle Rect, string Label, string Url, string Model, bool Online, bool Active, bool IsHome);

        private List<SpeakerDiscovery.FoundSpeaker> _speakers = new();
        private List<PillItem> _pills = new();
        private string _activeUrl = "";
        private int _hoverIdx = -1;
        private bool _showIcons = true;

        private Color _bg = Color.FromArgb(19, 20, 26);
        private Color _pillBg = Color.FromArgb(30, 32, 42);
        private Color _pillHover = Color.FromArgb(44, 47, 60);
        private Color _border = Color.FromArgb(46, 50, 64);
        private Color _text = Color.FromArgb(234, 236, 242);
        private Color _muted = Color.FromArgb(150, 156, 172);
        private Color _accent = Color.FromArgb(244, 122, 46);
        private Color _accentSoft = Color.FromArgb(52, 244, 122, 46);
        private Color _onlineDot = Color.FromArgb(76, 207, 134);

        public event Action? HomeClicked;
        public event Action<string, string>? SpeakerClicked;

        public SwitchBar()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Default;
        }

        public void SetTheme(string theme)
        {
            switch (theme)
            {
                case "bridge":
                    _bg = Color.FromArgb(13, 18, 29);
                    _pillBg = Color.FromArgb(24, 32, 50);
                    _pillHover = Color.FromArgb(34, 46, 70);
                    _border = Color.FromArgb(42, 55, 80);
                    _accent = Color.FromArgb(56, 189, 248);
                    _accentSoft = Color.FromArgb(48, 56, 189, 248);
                    _onlineDot = Color.FromArgb(34, 197, 94);
                    break;
                case "emerald":
                    _bg = Color.FromArgb(15, 20, 20);
                    _pillBg = Color.FromArgb(27, 36, 36);
                    _pillHover = Color.FromArgb(36, 48, 48);
                    _border = Color.FromArgb(44, 58, 58);
                    _accent = Color.FromArgb(52, 211, 153);
                    _accentSoft = Color.FromArgb(48, 52, 211, 153);
                    _onlineDot = Color.FromArgb(74, 222, 128);
                    break;
                default: // jarvis
                    _bg = Color.FromArgb(19, 19, 25);
                    _pillBg = Color.FromArgb(34, 34, 44);
                    _pillHover = Color.FromArgb(46, 46, 58);
                    _border = Color.FromArgb(50, 50, 62);
                    _accent = Color.FromArgb(244, 122, 46);
                    _accentSoft = Color.FromArgb(52, 244, 122, 46);
                    _onlineDot = Color.FromArgb(76, 207, 134);
                    break;
            }
            Invalidate();
        }

        public void SetShowIcons(bool show)
        {
            _showIcons = show;
            Invalidate();
        }

        public void SetSpeakers(List<SpeakerDiscovery.FoundSpeaker> speakers, string activeUrl)
        {
            _speakers = speakers;
            _activeUrl = activeUrl;
            Invalidate();
        }

        public void SetActiveUrl(string activeUrl)
        {
            _activeUrl = activeUrl;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int idx = -1;
            for (int i = 0; i < _pills.Count; i++)
            {
                if (_pills[i].Rect.Contains(e.Location)) { idx = i; break; }
            }
            if (idx != _hoverIdx)
            {
                _hoverIdx = idx;
                Cursor = idx >= 0 ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            if (_hoverIdx != -1) { _hoverIdx = -1; Cursor = Cursors.Default; Invalidate(); }
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            foreach (var p in _pills)
            {
                if (!p.Rect.Contains(e.Location)) continue;
                if (p.IsHome) HomeClicked?.Invoke();
                else SpeakerClicked?.Invoke(p.Url, p.Label);
                return;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(_bg);

            using (var sep = new Pen(_border, 1f))
                g.DrawLine(sep, 0, Height - 1, Width, Height - 1);

            using var font = new Font("Segoe UI", 8.8f, FontStyle.Bold);
            using var fontReg = new Font("Segoe UI", 8.8f, FontStyle.Regular);
            var pills = new List<PillItem>();

            int x = 10;
            int y = 6;
            int h = Height - 12;

            // Back button: ← Мост PC
            string homeLabel = "← Yajarvis Hub";
            int hw = (int)Math.Ceiling(g.MeasureString(homeLabel, font).Width) + 22;
            var homeRect = new Rectangle(x, y, hw, h);
            pills.Add(new PillItem(homeRect, homeLabel, "", "", true, false, true));
            x += hw + 10;

            // Vertical subtle divider
            using (var div = new Pen(_border, 1f))
                g.DrawLine(div, x - 5, y + 5, x - 5, y + h - 5);

            // Speaker pills
            foreach (var sp in _speakers)
            {
                var url = $"http://{sp.Ip}:{sp.Port}/";
                bool active = string.Equals(url, _activeUrl, StringComparison.OrdinalIgnoreCase);
                var label = string.IsNullOrWhiteSpace(sp.Name) ? sp.Ip : sp.Name;
                var f = active ? font : fontReg;
                int iconExtra = _showIcons ? 18 : 0;
                int w = (int)Math.Ceiling(g.MeasureString(label, f).Width) + 34 + iconExtra;
                if (x + w > Width - 8) break;
                pills.Add(new PillItem(new Rectangle(x, y, w, h), label, url, sp.Model, sp.Online, active, false));
                x += w + 7;
            }
            _pills = pills;

            var sf = new StringFormat { LineAlignment = StringAlignment.Center, Alignment = StringAlignment.Center };
            for (int i = 0; i < _pills.Count; i++)
            {
                var p = _pills[i];
                bool hover = i == _hoverIdx;
                var fill = p.Active ? _accentSoft : (hover ? _pillHover : _pillBg);
                var bdr = p.Active ? _accent : (hover ? Color.FromArgb(140, _accent) : _border);
                var fg = p.Active ? Color.White : (p.Online || p.IsHome ? _text : _muted);

                using var path = RoundRect(p.Rect, h / 2);
                using (var br = new SolidBrush(fill)) g.FillPath(br, path);
                using (var pen = new Pen(bdr, 1f)) g.DrawPath(pen, path);

                if (p.IsHome)
                {
                    using var fbr = new SolidBrush(fg);
                    g.DrawString(p.Label, font, fbr, p.Rect, sf);
                }
                else
                {
                    int curX = p.Rect.X + 11;
                    int dotSz = 7;
                    int dotY = p.Rect.Y + (p.Rect.Height - dotSz) / 2;
                    var dotColor = p.Online ? _onlineDot : Color.FromArgb(100, 110, 128);
                    using (var dbr = new SolidBrush(dotColor))
                        g.FillEllipse(dbr, curX, dotY, dotSz, dotSz);
                    curX += dotSz + 6;

                    if (_showIcons)
                    {
                        DrawMiniSpeakerIcon(g, curX, p.Rect.Y + (p.Rect.Height - 13) / 2, p.Model, fg);
                        curX += 17;
                    }

                    var textRect = new Rectangle(curX, p.Rect.Y, p.Rect.Right - curX - 8, p.Rect.Height);
                    var sfLeft = new StringFormat { LineAlignment = StringAlignment.Center, Alignment = StringAlignment.Near };
                    using var fbr = new SolidBrush(fg);
                    g.DrawString(p.Label, p.Active ? font : fontReg, fbr, textRect, sfLeft);
                }
            }
        }

        private static void DrawMiniSpeakerIcon(Graphics g, int x, int y, string model, Color color)
        {
            var m = (model ?? "").Trim().ToLowerInvariant();
            using var br = new SolidBrush(Color.FromArgb(225, color));
            if (m is "station1" or "max")
            {
                using var body = RoundRect(new Rectangle(x + 2, y, 9, 13), 2);
                g.FillPath(br, body);
            }
            else if (m is "station2" or "midi" or "station3")
            {
                using var body = RoundRect(new Rectangle(x + 1, y + 1, 11, 11), 3);
                g.FillPath(br, body);
            }
            else // lite, lite2, mini1..3pro, default puck
            {
                g.FillEllipse(br, x, y + 3, 13, 5);
                g.FillRectangle(br, x, y + 5, 13, 4);
                g.FillEllipse(br, x, y + 7, 13, 5);
            }
        }

        private static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            var path = new GraphicsPath();
            int d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
