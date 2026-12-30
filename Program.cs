using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;

namespace YajarvisHub;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        using var single = new SingleInstance();
        bool noPanel = args.Any(a => a == "--no-panel");
        var cfg = new ConfigStore();
        var uiCfg = cfg.Get()["ui"]!;
        var host = uiCfg["panel_host"]?.ToString() ?? "127.0.0.1";
        var port = JsonUtil.AsInt(uiCfg["panel_port"], 8775);

        if (!single.Acquired)
        {
            if (!noPanel)
            {
                try { Process.Start(new ProcessStartInfo($"http://{host}:{port}/") { UseShellExecute = true }); } catch { }
            }
            return;
        }

        using var engine = new BridgeEngine(cfg);
        using var ctx = new TrayAppContext(engine, host, port, noPanel);
        Application.Run(ctx);
    }
}

internal sealed class TrayAppContext : ApplicationContext
{
    private readonly BridgeEngine _engine;
    private readonly SpeakerDiscovery _discovery;
    private readonly PanelServer _server;
    private readonly GlobalHotkeys _hotkeys;
    private readonly NotifyIcon _tray;
    private readonly FloatingWidgetForm _widget;
    private readonly WindowsSmtcService _smtc;
    private readonly SynchronizationContext _uiSync;
    private PanelForm? _panelForm;

    public TrayAppContext(BridgeEngine engine, string host, int port, bool noPanel)
    {
        _uiSync = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _engine = engine;
        _hotkeys = new GlobalHotkeys(a => HandleAction(a));
        _hotkeys.Reload(_engine.Config.Get()["hotkeys"] as JsonObject ?? new JsonObject());

        _smtc = new WindowsSmtcService(_engine);
        _discovery = new SpeakerDiscovery();
        _discovery.Changed += () =>
        {
            var conn = _engine.Config.Get()["connection"]!;
            var h = (conn["host"]?.ToString() ?? "").Trim();
            int p = JsonUtil.AsInt(conn["panel_port"], 8080);
            _panelForm?.UpdateSpeakerChips(_discovery.GetList(h, p));
        };
        _server = new PanelServer(_engine, _discovery, HandleActionFromAnyThread, host, port, () => _smtc.Notify());
        _server.Start();
        _engine.Start();
        _smtc.Start();
        {
            var conn = _engine.Config.Get()["connection"]!;
            _discovery.StartScanInBackground(conn["host"]?.ToString(), JsonUtil.AsInt(conn["panel_port"], 8080));
        }

        _widget = new FloatingWidgetForm(_engine, ShowOrFocusPanel);
        bool showWidget = _engine.Config.Get()["ui"]?["show_widget"]?.GetValue<bool>() != false;
        if (showWidget) _widget.Show();

        var menu = new ContextMenuStrip();
        menu.Items.Add("Открыть панель", null, (_, _) => ShowOrFocusPanel());
        var wItem = new ToolStripMenuItem("Плавающий виджет") { Checked = showWidget };
        wItem.Click += (_, _) =>
        {
            ToggleWidget();
            wItem.Checked = _widget.Visible;
        };
        menu.Items.Add(wItem);
        menu.Items.Add("Активировать Джарвиса", null, (_, _) => _engine.Trigger("tray"));
        menu.Items.Add("WakeWord вкл/выкл", null, (_, _) => HandleAction("toggle_wakeword"));
        menu.Items.Add(new ToolStripSeparator());
        var autoItem = new ToolStripMenuItem("Автозапуск с Windows") { Checked = AutostartHelper.IsEnabled() };
        autoItem.Click += (_, _) =>
        {
            var (_, en, _) = AutostartHelper.SetEnabled(!AutostartHelper.IsEnabled());
            autoItem.Checked = en;
        };
        menu.Items.Add(autoItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => ExitThread());

        Icon? ico = null;
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("YajarvisHub.Assets.icon.ico"))
            if (s is not null) ico = new Icon(s);

        _tray = new NotifyIcon
        {
            Text = "Yajarvis Hub",
            Icon = ico ?? SystemIcons.Application,
            ContextMenuStrip = menu,
            Visible = true
        };
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowOrFocusPanel(); };

        bool openOnStart = _engine.Config.Get()["ui"]?["open_panel_on_start"]?.GetValue<bool>() ?? true;
        if (!noPanel && openOnStart) ShowOrFocusPanel();
    }

    private void HandleActionFromAnyThread(string action, JsonObject? payload = null) =>
        _uiSync.Post(_ => HandleAction(action, payload), null);

    private void ShowOrFocusPanel()
    {
        if (_panelForm is { IsDisposed: false })
        {
            if (_panelForm.WindowState == FormWindowState.Minimized)
                _panelForm.WindowState = FormWindowState.Normal;
            _panelForm.Activate();
            return;
        }
        // WebView2 created on demand — disposed completely when closed (0 edge processes in tray!)
        var ui = _engine.Config.Get()["ui"]!;
        int zoomPct = JsonUtil.AsInt(ui["zoom_percent"], 100);
        string theme = ui["theme"]?.ToString() ?? "jarvis";
        bool showSpkIcons = ui["show_speaker_icons"]?.GetValue<bool>() != false;
        _panelForm = new PanelForm(_server.Url, zoomPct, theme, showSpkIcons, _engine.Config);
        _panelForm.FormClosed += (_, _) =>
        {
            _panelForm?.Dispose();
            _panelForm = null;
            GC.Collect();
        };
        _panelForm.Show();
    }

    private void ToggleWidget()
    {
        bool next = !_widget.Visible;
        _engine.Config.Update(new JsonObject { ["ui"] = new JsonObject { ["show_widget"] = next } });
        if (next) _widget.Show();
        else _widget.Hide();
    }

    private void HandleAction(string action, JsonObject? payload = null)
    {
        switch (action)
        {
            case "trigger": _engine.Trigger("hotkey"); break;
            case "toggle_wakeword":
                _engine.ToggleWakeWord();
                break;
            case "play_pause": _engine.Media("play_pause"); break;
            case "next_track": _engine.Media("next"); break;
            case "prev_track": _engine.Media("prev"); break;
            case "toggle_panel":
                if (_panelForm is { IsDisposed: false }) _panelForm.Close();
                else ShowOrFocusPanel();
                break;
            case "toggle_widget": ToggleWidget(); break;
            case "show_widget":
                _engine.Config.Update(new JsonObject { ["ui"] = new JsonObject { ["show_widget"] = true } });
                _widget.Show();
                break;
            case "open_speaker_ui":
                {
                    var conn = _engine.Config.Get()["connection"]!;
                    var h = (payload?["host"]?.ToString() ?? conn["host"]?.ToString() ?? "").Trim();
                    int p = JsonUtil.AsNullableInt(payload?["port"]) ?? JsonUtil.AsInt(conn["panel_port"], 8080);
                    var displayName = (payload?["name"]?.ToString() ?? "").Trim();
                    if (string.IsNullOrEmpty(h))
                    {
                        _engine.Log("warn", "Укажите IP колонки в настройках подключения");
                        break;
                    }
                    var url = $"http://{h}:{p}/";
                    var curHost = (conn["host"]?.ToString() ?? "").Trim();
                    int curPort = JsonUtil.AsInt(conn["panel_port"], 8080);
                    ShowOrFocusPanel();
                    _panelForm?.NavigateSpeaker(url, displayName, _discovery.GetList(curHost, curPort));
                    break;
                }
            case "apply_ui":
                _widget.ApplyConfig();
                var uiNow = _engine.Config.Get()["ui"]!;
                _panelForm?.SetZoom(JsonUtil.AsInt(uiNow["zoom_percent"], 100));
                _panelForm?.SetTheme(uiNow["theme"]?.ToString() ?? "jarvis");
                _panelForm?.SetShowSpeakerIcons(uiNow["show_speaker_icons"]?.GetValue<bool>() != false);
                if (uiNow["show_widget"]?.GetValue<bool>() != false) _widget.Show();
                else _widget.Hide();
                break;
            case "reload_hotkeys":
                _hotkeys.Reload(_engine.Config.Get()["hotkeys"] as JsonObject ?? new JsonObject());
                break;
            case "quit":
                ExitThread();
                break;
        }
    }

    protected override void ExitThreadCore()
    {
        _tray.Visible = false;
        _tray.Dispose();
        _smtc.Dispose();
        _widget.Dispose();
        _panelForm?.SaveBounds();
        _panelForm?.Dispose();
        _hotkeys.Dispose();
        _server.Dispose();
        _engine.Dispose();
        base.ExitThreadCore();
    }
}
