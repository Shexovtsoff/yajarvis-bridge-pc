using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;

namespace YajarvisHub;

public sealed class PanelServer : IDisposable
{
    private readonly BridgeEngine _engine;
    private readonly Action<string, JsonObject?> _onUiAction;
    private readonly Action? _onMediaChange;
    private readonly PcAudioStreamer _pcStreamer = new(8776);
    private readonly HttpListener _listener = new();
    public SpeakerDiscovery Discovery { get; }
    private readonly CancellationTokenSource _cts = new();
    private readonly byte[] _indexHtml;
    private readonly byte[] _iconPng;
    private readonly byte[] _iconIco;

    public string Url { get; }
    public string BoundHost { get; }
    public int BoundPort { get; }

    public PanelServer(BridgeEngine engine, SpeakerDiscovery discovery, Action<string, JsonObject?> onUiAction, string host = "127.0.0.1", int port = 8775, Action? onMediaChange = null)
    {
        _engine = engine;
        Discovery = discovery;
        _onUiAction = onUiAction;
        _onMediaChange = onMediaChange;
        BoundHost = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host;
        BoundPort = port;
        Url = $"http://{(BoundHost is "0.0.0.0" or "::" ? "127.0.0.1" : BoundHost)}:{BoundPort}";

        _indexHtml = LoadResource("YajarvisHub.Web.index.html");
        _iconPng = LoadResource("YajarvisHub.Assets.icon.png");
        _iconIco = LoadResource("YajarvisHub.Assets.icon.ico");
    }

    private static byte[] LoadResource(string name)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        if (s is null) return Array.Empty<byte>();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    public void Start()
    {
        var prefix = $"http://{(BoundHost is "0.0.0.0" or "::" ? "+" : BoundHost)}:{BoundPort}/";
        _listener.Prefixes.Add(prefix);
        _listener.Start();
        Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested && _listener.IsListening)
        {
            try
            {
                var ctx = await _listener.GetContextAsync();
                _ = Task.Run(() => HandleContextAsync(ctx));
            }
            catch { break; }
        }
    }

    private async Task HandleContextAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var resp = ctx.Response;
        var path = req.Url?.AbsolutePath ?? "/";
        var method = req.HttpMethod.ToUpperInvariant();

        try
        {
            if (path == "/ws/ui" && req.IsWebSocketRequest)
            {
                await HandleWsAsync(ctx);
                return;
            }
            if (method == "GET" && path == "/") { await WriteBytes(resp, _indexHtml, "text/html; charset=utf-8"); return; }
            if (method == "GET" && path == "/icon.png") { await WriteBytes(resp, _iconPng, "image/png"); return; }
            if (method == "GET" && path == "/favicon.ico") { await WriteBytes(resp, _iconIco, "image/x-icon"); return; }
            if (method == "GET" && path == "/api/state") { await WriteJson(resp, _engine.Snapshot()); return; }
            if (method == "GET" && path == "/api/devices") { await WriteJson(resp, AudioEngine.ListDevices()); return; }
            if (method == "GET" && path == "/api/logs") { await WriteJson(resp, new JsonObject { ["logs"] = _engine.GetLogs() }); return; }
            if (method == "GET" && path == "/api/server-info")
            {
                var ui = _engine.Config.Get()["ui"]!;
                var ch = ui["panel_host"]?.ToString() ?? "127.0.0.1";
                var cp = JsonUtil.AsInt(ui["panel_port"], 8775);
                var lanIp = PcAudioStreamer.DetectLanIp();
                var lanUrl = BoundHost is "0.0.0.0" or "::" ? $"http://{lanIp}:{BoundPort}" : (BoundHost == lanIp ? Url : "");
                var st = _pcStreamer.Status();
                await WriteJson(resp, new JsonObject
                {
                    ["ok"] = true, ["bound_host"] = BoundHost, ["bound_port"] = BoundPort,
                    ["url"] = Url, ["lan_ip"] = lanIp, ["lan_url"] = lanUrl,
                    ["configured_host"] = ch, ["configured_port"] = cp,
                    ["restart_needed"] = ch != BoundHost || cp != BoundPort,
                    ["stream_port"] = JsonUtil.AsInt(st["port"], 8776),
                    ["stream_url"] = st["url"]?.ToString() ?? $"http://{lanIp}:8776/pc.mp3",
                    ["runtime"] = "win32-csharp-net11-webview2"
                });
                return;
            }
            if (method == "POST" && path == "/api/config")
            {
                var patch = await ReadJsonBody(req);
                var snap = _engine.ApplyConfigPatch(patch);
                if (patch.ContainsKey("hotkeys")) _onUiAction("reload_hotkeys", null);
                if (patch.ContainsKey("ui")) _onUiAction("apply_ui", null);
                await WriteJson(resp, new JsonObject { ["ok"] = true, ["snapshot"] = snap });
                return;
            }
            if (method == "POST" && path == "/api/health")
            {
                var b = await ReadJsonBody(req);
                var h = await _engine.CheckHealthAsync(b["host"]?.ToString(), JsonUtil.AsNullableInt(b["port"]));
                await WriteJson(resp, h);
                return;
            }
            if (method == "POST" && path.StartsWith("/api/action/"))
            {
                var name = path["/api/action/".Length..];
                var b = await ReadJsonBody(req);
                switch (name)
                {
                    case "connect": _engine.Connect(); break;
                    case "disconnect": _engine.Disconnect(); break;
                    case "trigger": _engine.Trigger("button"); break;
                    case "cancel": _engine.Cancel(); break;
                    case "manual_mic": _engine.ToggleManualMic(b["enabled"]?.GetValue<bool>()); break;
                    case "toggle_mic_mute":
                        _engine.ToggleMicMute(b["muted"]?.GetValue<bool>());
                        break;
                    case "toggle_mute":
                        _engine.ToggleMute();
                        break;
                    case "volume_delta":
                        _engine.AdjustVolume(JsonUtil.AsInt(b["delta"], 0));
                        break;
                    case "toggle_wakeword":
                        _engine.ToggleWakeWord();
                        break;
                    case "media":
                        _engine.Media(b["action"]?.ToString() ?? "play_pause");
                        _onMediaChange?.Invoke();
                        break;
                    case "get_outputs": _engine.RefreshOutputs(); break;
                    case "set_output": _engine.SetOutput(b); break;
                    case "toggle_widget": _onUiAction("toggle_widget", null); break;
                    case "show_widget": _onUiAction("show_widget", null); break;
                    case "open_speaker_ui": _onUiAction("open_speaker_ui", b); break;
                    case "quit": _onUiAction("quit", null); break;
                    default:
                        resp.StatusCode = 400;
                        await WriteJson(resp, new JsonObject { ["ok"] = false, ["error"] = $"Unknown action: {name}" });
                        return;
                }
                await WriteJson(resp, new JsonObject { ["ok"] = true, ["snapshot"] = _engine.Snapshot() });
                return;
            }
            if (method == "GET" && path == "/api/autostart") { await WriteJson(resp, new JsonObject { ["ok"] = true, ["enabled"] = AutostartHelper.IsEnabled() }); return; }
            if (method == "POST" && path == "/api/autostart")
            {
                var b = await ReadJsonBody(req);
                var (ok, en, err) = AutostartHelper.SetEnabled(b["enabled"]?.GetValue<bool>() == true);
                await WriteJson(resp, new JsonObject { ["ok"] = ok, ["enabled"] = en, ["error"] = err });
                return;
            }
            if (method == "GET" && path == "/api/player/status") { await WriteJson(resp, _engine.SpeakerApi.Status()); return; }
            if (method == "POST" && path == "/api/player/login")
            {
                var b = await ReadJsonBody(req);
                var (body, code) = await _engine.SpeakerApi.LoginAsync(b["password"]?.ToString(), b["host"]?.ToString(), JsonUtil.AsNullableInt(b["panel_port"]));
                resp.StatusCode = code;
                await WriteJson(resp, body);
                return;
            }
            if (method == "POST" && path == "/api/player/logout") { _engine.SpeakerApi.Logout(); await WriteJson(resp, new JsonObject { ["ok"] = true, ["status"] = _engine.SpeakerApi.Status() }); return; }
            if (method == "GET" && path == "/api/player/state")
            {
                var st = await _engine.SpeakerApi.GetMusicAsync();
                st["http_status"] = _engine.SpeakerApi.Status();
                await WriteJson(resp, st);
                return;
            }
            if (method == "POST" && path == "/api/player/action")
            {
                var res = await _engine.SpeakerApi.MusicActionAsync(await ReadJsonBody(req));
                if (res["ok"]?.GetValue<bool>() == true) _onMediaChange?.Invoke();
                await WriteJson(resp, res);
                return;
            }
            if (method == "POST" && path == "/api/player/like")
            {
                var b = await ReadJsonBody(req);
                await WriteJson(resp, await _engine.SpeakerApi.SetLikeAsync(b["source"]?.ToString() ?? "", b["id"]?.ToString() ?? "", b["liked"]?.GetValue<bool>() ?? true, b["title"]?.ToString() ?? "", b["author"]?.ToString() ?? ""));
                return;
            }
            if (method == "GET" && path == "/api/player/search")
            {
                var q = req.QueryString["q"] ?? "";
                if (string.IsNullOrWhiteSpace(q)) { await WriteJson(resp, new JsonObject { ["ok"] = true, ["data"] = new JsonObject { ["items"] = new JsonArray() } }); return; }
                await WriteJson(resp, await _engine.SpeakerApi.SearchAsync(q, req.QueryString["source"] ?? "", req.QueryString["type"] ?? "", req.QueryString["sort"] ?? "relevance"));
                return;
            }
            if (method == "GET" && path == "/api/player/library") { await WriteJson(resp, await _engine.SpeakerApi.LibraryAsync(req.QueryString["source"] ?? "", req.QueryString["refresh"] == "true")); return; }
            if (method == "GET" && path.StartsWith("/api/player/playlist/"))
            {
                var id = Uri.UnescapeDataString(path["/api/player/playlist/".Length..]);
                await WriteJson(resp, await _engine.SpeakerApi.PlaylistItemsAsync(id, req.QueryString["source"] ?? "", req.QueryString["refresh"] == "true"));
                return;
            }
            if (method == "GET" && path == "/api/player/volume") { await WriteJson(resp, await _engine.SpeakerApi.GetSpeakerVolumeAsync()); return; }
            if (method == "POST" && path == "/api/player/volume")
            {
                var b = await ReadJsonBody(req);
                await WriteJson(resp, await _engine.SpeakerApi.SetSpeakerVolumeAsync(JsonUtil.AsInt(b["percent"], 50)));
                return;
            }
            if (method == "GET" && path == "/api/speakers")
            {
                var conn = _engine.Config.Get()["connection"]!;
                var curHost = (conn["host"]?.ToString() ?? "").Trim();
                int curPort = JsonUtil.AsInt(conn["panel_port"], 8080);
                var outputs = _engine.Snapshot()["outputs"];
                var localName = outputs?["local_name"]?.ToString();
                string? localModel = null;
                if (outputs?["outputs"] is JsonArray arrScan)
                {
                    localModel = arrScan.OfType<JsonObject>()
                        .FirstOrDefault(x => x["kind"]?.ToString() == "station")?["model"]?.ToString();
                }
                if (!string.IsNullOrEmpty(curHost))
                    Discovery.EnsureKnownSpeaker(curHost, curPort, localName, localModel);
                // Safe 1:1 enrichment: if exactly 1 online unnamed/unmodeled LAN speaker and 1 house peer exist, map its name + model.
                if (outputs?["outputs"] is JsonArray outArr)
                {
                    var housePeers = outArr
                        .OfType<JsonObject>()
                        .Where(x => x["kind"]?.ToString() == "house" && x["online"]?.GetValue<bool>() == true)
                        .Select(x => (Label: (x["label"]?.ToString() ?? "").Trim(), Model: (x["model"]?.ToString() ?? "").Trim()))
                        .Where(p => !string.IsNullOrEmpty(p.Label))
                        .ToList();
                    var others = Discovery.GetList(curHost, curPort)
                        .Where(s => s.Online && !string.Equals(s.Ip, curHost, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    if (housePeers.Count == 1 && others.Count == 1)
                        Discovery.EnsureKnownSpeaker(others[0].Ip, others[0].Port, housePeers[0].Label, housePeers[0].Model);
                }
                await WriteJson(resp, Discovery.SnapshotJson(curHost, curPort));
                return;
            }
            if (method == "POST" && path == "/api/speakers/scan")
            {
                var conn = _engine.Config.Get()["connection"]!;
                var curHost = (conn["host"]?.ToString() ?? "").Trim();
                int curPort = JsonUtil.AsInt(conn["panel_port"], 8080);
                var localName = _engine.Snapshot()["outputs"]?["local_name"]?.ToString();
                Discovery.StartScanInBackground(curHost, curPort, localName);
                await WriteJson(resp, Discovery.SnapshotJson(curHost, curPort));
                return;
            }
            if (method == "GET" && path == "/api/pc-stream/status")
            {
                await WriteJson(resp, _pcStreamer.Status());
                return;
            }
            if (method == "GET" && path == "/api/pc-stream/devices")
            {
                var devs = await Task.Run(PcAudioStreamer.ListDshowAudioDevices);
                var arr = new JsonArray();
                foreach (var d in devs) arr.Add(d);
                await WriteJson(resp, new JsonObject { ["devices"] = arr });
                return;
            }
            if (method == "POST" && path == "/api/pc-stream/start")
            {
                var b = await ReadJsonBody(req);
                var res = await Task.Run(() => _pcStreamer.Start(b["device"]?.ToString(), b["bitrate"]?.ToString()));
                if (res["ok"]?.GetValue<bool>() == true)
                    _engine.Log("info", $"HTTP-поток ПК запущен: {res["status"]?["url"]} ({res["status"]?["device"]})");
                await WriteJson(resp, res);
                return;
            }
            if (method == "POST" && path == "/api/pc-stream/stop")
            {
                var res = await Task.Run(_pcStreamer.Stop);
                _engine.Log("info", "HTTP-поток ПК остановлен");
                await WriteJson(resp, res);
                return;
            }
            if (path == "/api/import-legacy") { resp.StatusCode = 404; await WriteJson(resp, new JsonObject { ["ok"] = false, ["error"] = "Legacy импорт не используется" }); return; }
            resp.StatusCode = 404;
            await WriteJson(resp, new JsonObject { ["ok"] = false, ["error"] = "Not found" });
        }
        catch (Exception ex)
        {
            try { resp.StatusCode = 500; await WriteJson(resp, new JsonObject { ["ok"] = false, ["error"] = ex.Message }); } catch { }
        }
    }

    private async Task HandleWsAsync(HttpListenerContext ctx)
    {
        var wsCtx = await ctx.AcceptWebSocketAsync(null);
        var ws = wsCtx.WebSocket;
        try
        {
            while (ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
            {
                var payload = new JsonObject { ["type"] = "tick", ["snapshot"] = _engine.Snapshot(), ["logs"] = _engine.GetLogs(40) };
                var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, _cts.Token);
                await Task.Delay(150, _cts.Token);
            }
        }
        catch { }
        finally { ws.Dispose(); }
    }

    private static async Task<JsonObject> ReadJsonBody(HttpListenerRequest req)
    {
        if (!req.HasEntityBody) return new JsonObject();
        using var sr = new StreamReader(req.InputStream, Encoding.UTF8);
        var raw = await sr.ReadToEndAsync();
        if (string.IsNullOrWhiteSpace(raw)) return new JsonObject();
        return JsonNode.Parse(raw) as JsonObject ?? new JsonObject();
    }

    private static async Task WriteJson(HttpListenerResponse resp, JsonObject obj)
    {
        resp.Headers["Cache-Control"] = "no-store";
        await WriteBytes(resp, Encoding.UTF8.GetBytes(obj.ToJsonString()), "application/json; charset=utf-8");
    }

    private static async Task WriteBytes(HttpListenerResponse resp, byte[] bytes, string contentType)
    {
        resp.ContentType = contentType;
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes);
        resp.OutputStream.Close();
    }

    public void Dispose()
    {
        try { _pcStreamer.Dispose(); } catch { }
        _cts.Cancel();
        try { _listener.Stop(); _listener.Close(); } catch { }
        _cts.Dispose();
    }
}
