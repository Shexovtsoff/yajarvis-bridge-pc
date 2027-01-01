using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace YajarvisHub;

public sealed class BridgeEngine : IDisposable
{
    public ConfigStore Config { get; }
    public AudioEngine Audio { get; }
    public SpeakerApiClient SpeakerApi { get; }
    public PcAudioStreamer PcStream { get; }

    private readonly object _logLock = new();
    private readonly LinkedList<JsonObject> _logs = new();
    private readonly object _stateLock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _reconnectSignal = new(0, 1);
    private readonly Channel<string> _cmdTx = Channel.CreateUnbounded<string>();
    private readonly Channel<byte[]> _micTx = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(48) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Channel<byte[]> _mediaTx = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(32) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Stopwatch _sw = Stopwatch.StartNew();

    private volatile bool _wantConnect;
    private Task? _wsTask;

    // Runtime state
    private bool _connected;
    private string _connStatus = "disconnected";
    private string _connMessage = "Отключено";
    private string _nodeId = "";
    private string _nodeName = "";
    private string _dialogState = "";
    private bool _inOwnDialog;
    private bool _busy;
    private string _busyById = "";
    private string _busyByName = "";
    private bool _pendingTrigger;
    private string _pendingTriggerSource = "";
    private string _pendingTriggerRoute = "self";
    private int _pendingTriggerSeq;
    private bool _musicPlaying;
    private bool _allowMediaIn;
    private bool _mediaInActive;
    private string _mediaInNodeId = "";
    private string _mediaInByName = "";
    private ushort _mediaSeq;
    private string _rxStreamLabel = "";
    private string _rxFormat = "";
    private bool _manualMic;
    private bool _micStreaming;
    private long _sentFrames;
    private long _recvFrames;
    private bool _clockSynced;
    private double _clockRttMs;
    private string _errorText = "";
    private JsonNode? _outputs;
    private List<string>? _pendingOrder;
    private long _pendingOrderUntil;
    private long _lastOutputsRefreshTicks;
    private int _refreshScheduled;
    private int _refreshPendingAgain;
    private ushort _micSeq;
    private readonly Dictionary<long, double> _probes = new();
    private long _probeSeq;

    public BridgeEngine(ConfigStore config)
    {
        Config = config;
        SpeakerApi = new SpeakerApiClient(config);
        _wantConnect = config.Get()["connection"]?["auto_connect"]?.GetValue<bool>() ?? true;
        Audio = new AudioEngine(config, pcm => _micTx.Writer.TryWrite(pcm), OnWakeDetected, Log);
        PcStream = new PcAudioStreamer(pcm => _mediaTx.Writer.TryWrite(pcm), Log);
    }

    private void OnWakeDetected(float prob)
    {
        Log("info", $"Услышано «Джарвис» (p={prob:F2})");
        if (_connected) Trigger("wakeword");
        else
        {
            if (Config.Get()["audio"]?["local_chime"]?.GetValue<bool>() != false) Audio.PlayChime("wake");
            Log("warn", "Колонка не подключена — сигнал не отправлен");
        }
    }

    public void Start()
    {
        Audio.Start();
        Log("info", "Запущен Yajarvis Hub (C# Win32 + WebView2 по требованию)");
        _wsTask = Task.Run(() => WsLoopAsync(_cts.Token));
    }

    public void Log(string level, string text)
    {
        var entry = new JsonObject
        {
            ["ts"] = DateTime.Now.ToString("HH:mm:ss"),
            ["level"] = level,
            ["message"] = text,
            ["text"] = text
        };
        lock (_logLock)
        {
            _logs.AddFirst(entry);
            while (_logs.Count > 200) _logs.RemoveLast();
        }
    }

    public JsonArray GetLogs(int max = 200)
    {
        var arr = new JsonArray();
        lock (_logLock)
        {
            int n = 0;
            foreach (var e in _logs)
            {
                arr.Add(e.DeepClone());
                if (++n >= max) break;
            }
        }
        return arr;
    }

    public JsonObject Snapshot()
    {
        var cfg = Config.PublicView();
        lock (_stateLock)
        {
            return new JsonObject
            {
                ["connected"] = _connected,
                ["conn_status"] = _connStatus,
                ["conn_message"] = _connMessage,
                ["node_id"] = _nodeId,
                ["node_name"] = !string.IsNullOrEmpty(_nodeName) ? _nodeName : cfg["connection"]?["node_name"]?.ToString() ?? "",
                ["dialog_state"] = _dialogState,
                ["busy"] = _busy,
                ["busy_by_id"] = _busyById,
                ["busy_by_name"] = _busyByName,
                ["busy_by_other"] = IsBusyByOtherLocked(),
                ["music_playing"] = _musicPlaying,
                ["music_receiving"] = Audio.MusicReceiving,
                ["rx_stream_label"] = _rxStreamLabel,
                ["rx_format"] = _rxFormat,
                ["rx_level"] = Math.Round(Audio.RxLevel, 3),
                ["mic_level"] = Math.Round(Audio.MicLevel, 3),
                ["mic_streaming"] = _micStreaming,
                ["manual_mic"] = _manualMic,
                ["mic_muted"] = cfg["audio"]?["mic_muted"]?.GetValue<bool>() ?? false,
                ["aec_available"] = Audio.AecAvailable,
                ["aec_active"] = Audio.AecActive,
                ["aec_engine"] = Audio.AecEngineName,
                ["ns_active"] = Audio.NsActive,
                ["agc_active"] = Audio.AgcActive,
                ["vad_prob"] = Math.Round(Audio.VadProb, 3),
                ["wake_prob"] = Math.Round(Audio.WakeProb, 3),
                ["wake_threshold"] = Math.Round(Audio.WakeThreshold, 3),
                ["speech_active"] = Audio.SpeechActive,
                ["gate_open"] = Audio.GateOpen,
                ["vad_engine"] = Audio.VadEngineName,
                ["wake_engine"] = Audio.WakeEngineName,
                ["last_wake_event"] = Audio.LastWakeEvent,
                ["sent_frames"] = _sentFrames,
                ["recv_frames"] = _recvFrames,
                ["clock_synced"] = _clockSynced,
                ["clock_rtt_ms"] = Math.Round(_clockRttMs, 1),
                ["error_text"] = _errorText,
                ["outputs"] = _outputs?.DeepClone(),
                ["pc_stream"] = BuildPcStreamStatusLocked(),
                ["config"] = cfg
            };
        }
    }

    private JsonObject BuildPcStreamStatusLocked()
    {
        var st = PcStream.Status();
        st["allowed"] = _allowMediaIn;
        st["connected"] = _connected;
        st["server_active"] = _mediaInActive;
        st["server_by_name"] = _mediaInByName;
        return st;
    }

    public JsonObject PcStreamStatus()
    {
        lock (_stateLock) return BuildPcStreamStatusLocked();
    }

    public JsonObject StartPcStream(string? deviceId = null)
    {
        string nodeName;
        lock (_stateLock)
        {
            if (!_connected)
                return new JsonObject { ["ok"] = false, ["error"] = "Сначала подключитесь к колонке" };
            if (!_allowMediaIn)
                return new JsonObject { ["ok"] = false, ["error"] = "Включите «Приём звука с клиентов» в настройках плагина «Аудиомост» на колонке" };
            nodeName = string.IsNullOrEmpty(_nodeName) ? "ПК" : _nodeName;
        }
        var dev = string.IsNullOrWhiteSpace(deviceId)
            ? (Config.Get()["pc_stream"]?["device"]?.ToString() ?? "loopback:default")
            : deviceId.Trim();
        Config.Update(new JsonObject { ["pc_stream"] = new JsonObject { ["device"] = dev } });
        while (_mediaTx.Reader.TryRead(out _)) { }
        var res = PcStream.Start(dev);
        if (res["ok"]?.GetValue<bool>() == true)
        {
            SendJson(new JsonObject
            {
                ["type"] = "media_in_start",
                ["title"] = $"Звук с «{nodeName}»",
                ["artist"] = PcStream.DeviceName
            });
            res["status"] = PcStreamStatus();
        }
        return res;
    }

    public JsonObject StopPcStream(bool sendWs = true)
    {
        bool wasRunning = PcStream.IsRunning;
        PcStream.Stop();
        while (_mediaTx.Reader.TryRead(out _)) { }
        if (sendWs && wasRunning)
        {
            bool conn;
            lock (_stateLock) conn = _connected;
            if (conn) SendJson(new JsonObject { ["type"] = "media_in_stop" });
        }
        if (wasRunning) Log("info", "Трансляция звука ПК остановлена");
        return new JsonObject { ["ok"] = true, ["status"] = PcStreamStatus() };
    }

    public JsonObject ApplyConfigPatch(JsonObject patch)
    {
        var oldConn = (JsonObject)Config.Get()["connection"]!.DeepClone();
        var updated = Config.Update(patch);
        Audio.ApplyConfig();
        Audio.ApplyDevices(force: false);
        var newConn = updated["connection"]!;
        if (newConn["reply_target"]?.ToString() != oldConn["reply_target"]?.ToString())
        {
            SendJson(new JsonObject
            {
                ["type"] = "config",
                ["reply_target"] = newConn["reply_target"]?.ToString() ?? "self",
                ["mic_mode"] = "jarvis"
            });
        }
        if (patch.ContainsKey("connection") && (
            newConn["host"]?.ToString() != oldConn["host"]?.ToString() ||
            newConn["port"]?.ToString() != oldConn["port"]?.ToString() ||
            newConn["ws_path"]?.ToString() != oldConn["ws_path"]?.ToString() ||
            newConn["token"]?.ToString() != oldConn["token"]?.ToString()))
        {
            Connect();
        }
        return Snapshot();
    }

    public void Connect()
    {
        var token = (Config.Get()["connection"]?["token"]?.ToString() ?? "").Trim();
        if (string.IsNullOrEmpty(token))
        {
            SetConn("error", "Укажите токен узла в настройках");
            return;
        }
        _wantConnect = true;
        SignalReconnect();
    }

    public void Disconnect()
    {
        _wantConnect = false;
        lock (_stateLock) _manualMic = false;
        SignalReconnect();
    }

    private void SignalReconnect()
    {
        try { _reconnectSignal.Release(); } catch (SemaphoreFullException) { }
    }

    public void SendJson(JsonObject obj) => _cmdTx.Writer.TryWrite(obj.ToJsonString());

    private bool IsBusyByOtherLocked() =>
        _busy && !_inOwnDialog && (string.IsNullOrEmpty(_busyById) || _busyById != _nodeId);

    public void Trigger(string source)
    {
        var cfg = Config.Get();
        var route = cfg["connection"]?["reply_target"]?.ToString() ?? "self";
        bool shouldCancel = false;
        int reqSeq = 0;
        lock (_stateLock)
        {
            if (!_connected)
            {
                _errorText = "Сначала подключитесь к колонке";
                Log("warn", "Активация невозможна: нет подключения");
                return;
            }
            if ((_inOwnDialog || _pendingTrigger || _dialogState is "listening" or "thinking" or "speaking") && source != "wakeword")
            {
                shouldCancel = true;
            }
            else
            {
                _pendingTrigger = true;
                _pendingTriggerSource = source;
                _pendingTriggerRoute = route;
                reqSeq = ++_pendingTriggerSeq;
                _errorText = "";
            }
        }
        if (shouldCancel)
        {
            Cancel();
            return;
        }
        // Pre-flight check via audio-bridge v0.4.8+ get_mic_status (server also locks atomically on trigger).
        SendJson(new JsonObject { ["type"] = "get_mic_status" });
        _ = Task.Run(async () =>
        {
            await Task.Delay(1500);
            string? src = null, rt = null;
            lock (_stateLock)
            {
                if (_pendingTrigger && _pendingTriggerSeq == reqSeq)
                {
                    _pendingTrigger = false;
                    src = _pendingTriggerSource;
                    rt = _pendingTriggerRoute;
                }
            }
            if (src is not null && rt is not null)
                SendActualTrigger(src, rt);
        });
    }

    private void SendActualTrigger(string source, string route)
    {
        bool musicPlaying;
        lock (_stateLock)
        {
            if (!_connected) return;
            _inOwnDialog = true;
            _dialogState = "listening";
            _micStreaming = true;
            _busy = true;
            _busyById = _nodeId;
            _busyByName = _nodeName;
            _errorText = "";
            musicPlaying = _musicPlaying;
        }
        if (Config.Get()["audio"]?["local_chime"]?.GetValue<bool>() != false) Audio.PlayChime("wake");
        Audio.SetFlags(true, true, musicPlaying);
        Audio.SetDucking(true);
        SendJson(new JsonObject { ["type"] = "trigger", ["reply_target"] = route });
        var label = source switch
        {
            "wakeword" => "WakeWord «Джарвис»",
            "hotkey" => "Горячая клавиша",
            "button" => "Кнопка UI",
            "widget" => "Виджет",
            _ => source
        };
        Log("info", $"Активация Джарвиса ({label} → {route})");
    }

    public void Cancel()
    {
        bool wasActive;
        bool wasPending;
        lock (_stateLock)
        {
            wasActive = _inOwnDialog || _dialogState is "listening" or "thinking" or "speaking";
            wasPending = _pendingTrigger;
            _pendingTrigger = false;
            _inOwnDialog = false;
            _dialogState = "";
            _micStreaming = _manualMic;
        }
        if (wasActive)
            SendJson(new JsonObject { ["type"] = "cancel" });
        if ((wasActive || wasPending) && Config.Get()["audio"]?["local_chime"]?.GetValue<bool>() != false) Audio.PlayChime("cancel");
        Audio.SetFlags(_manualMic, false, _musicPlaying);
        Audio.SetDucking(false);
        Audio.ResetWakeAfterDialog();
        Log("info", "Диалог остановлен");
    }

    public void ToggleManualMic(bool? enabled = null)
    {
        lock (_stateLock)
        {
            _manualMic = enabled ?? !_manualMic;
            _micStreaming = _manualMic || _dialogState is "listening" or "thinking" or "speaking";
            Audio.SetFlags(_micStreaming, _dialogState is "listening" or "thinking" or "speaking", _musicPlaying);
            Log("info", _manualMic ? "Прямой микрофон включён" : "Прямой микрофон выключен");
        }
    }

    public bool ToggleMicMute(bool? muted = null)
    {
        bool cur = Config.Get()["audio"]?["mic_muted"]?.GetValue<bool>() ?? false;
        bool target = muted ?? !cur;
        ApplyConfigPatch(new JsonObject { ["audio"] = new JsonObject { ["mic_muted"] = target } });
        if (target)
        {
            lock (_stateLock)
            {
                _manualMic = false;
                _micStreaming = false;
            }
            Audio.SetFlags(false, false, _musicPlaying);
            Audio.ResetWakeAfterDialog();
            Log("info", "Микрофон полностью выключен (VAD и WakeWord остановлены)");
        }
        else
        {
            Log("info", "Микрофон включён (VAD и WakeWord активны)");
        }
        return target;
    }

    public int AdjustVolume(int delta)
    {
        var audio = Config.Get()["audio"]!;
        int cur = JsonUtil.AsInt(audio["volume"], 85);
        int nxt = Math.Clamp(cur + delta, 0, 150);
        bool muted = (delta > 0 && nxt > 0) ? false : (audio["muted"]?.GetValue<bool>() == true);
        ApplyConfigPatch(new JsonObject { ["audio"] = new JsonObject { ["volume"] = nxt, ["muted"] = muted } });
        return nxt;
    }

    public bool ToggleMute()
    {
        bool muted = !(Config.Get()["audio"]?["muted"]?.GetValue<bool>() == true);
        ApplyConfigPatch(new JsonObject { ["audio"] = new JsonObject { ["muted"] = muted } });
        return muted;
    }

    public bool ToggleWakeWord()
    {
        bool enabled = !(Config.Get()["wakeword"]?["enabled"]?.GetValue<bool>() ?? true);
        ApplyConfigPatch(new JsonObject { ["wakeword"] = new JsonObject { ["enabled"] = enabled } });
        Log("info", enabled ? "WakeWord «Джарвис» включён" : "WakeWord «Джарвис» выключен");
        return enabled;
    }

    public void Media(string action)
    {
        if (action is not ("play_pause" or "next" or "prev")) return;
        lock (_stateLock)
        {
            if (!_connected) { Log("warn", $"Музыка ({action}): нет подключения"); return; }
        }
        SendJson(new JsonObject { ["type"] = "media", ["action"] = action });
        var label = action switch { "play_pause" => "Play / Pause", "next" => "Следующий трек", "prev" => "Предыдущий трек", _ => action };
        Log("info", $"Музыка: {label}");
    }

    public void RefreshOutputs()
    {
        lock (_stateLock) { if (!_connected) return; }
        SendJson(new JsonObject { ["type"] = "get_outputs" });
    }

    private void ScheduleOutputsRefresh(int delayMs)
    {
        if (Interlocked.Exchange(ref _refreshScheduled, 1) == 1)
        {
            Interlocked.Exchange(ref _refreshPendingAgain, 1);
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                do
                {
                    Interlocked.Exchange(ref _refreshPendingAgain, 0);
                    long elapsed = Environment.TickCount64 - Interlocked.Read(ref _lastOutputsRefreshTicks);
                    int wait = (int)Math.Max(delayMs, 150 - elapsed);
                    if (wait > 0) await Task.Delay(wait, _cts.Token);
                    Interlocked.Exchange(ref _lastOutputsRefreshTicks, Environment.TickCount64);
                    RefreshOutputs();
                    delayMs = 150;
                } while (Interlocked.Exchange(ref _refreshPendingAgain, 0) == 1 && !_cts.IsCancellationRequested);
            }
            catch { }
            finally { Interlocked.Exchange(ref _refreshScheduled, 0); }
        });
    }

    private static void ApplyOrderInPlace(JsonObject target, List<string> order)
    {
        var ordArr = new JsonArray();
        foreach (var id in order) ordArr.Add(id);
        target["output_order"] = ordArr;

        if (target["outputs"] is not JsonArray arr) return;
        var items = new List<JsonObject>();
        foreach (var node in arr)
            if (node is JsonObject obj) items.Add((JsonObject)obj.DeepClone());

        int Rank(JsonObject obj)
        {
            var id = obj["id"]?.ToString() ?? "";
            int idx = order.IndexOf(id);
            return idx >= 0 ? idx : int.MaxValue;
        }

        // Preserve physical-before-virtual grouping like hub.rs:929-933
        var phys = items.Where(x => x["group"]?.ToString() != "virtual").OrderBy(Rank).ToList();
        var virt = items.Where(x => x["group"]?.ToString() == "virtual").OrderBy(Rank).ToList();
        var sorted = new JsonArray();
        foreach (var x in phys) sorted.Add(x);
        foreach (var x in virt) sorted.Add(x);
        target["outputs"] = sorted;
    }

    private static bool OrderMatches(JsonArray? arr, List<string> want)
    {
        if (arr is null || arr.Count != want.Count) return false;
        for (int i = 0; i < want.Count; i++)
            if ((arr[i]?.ToString() ?? "") != want[i]) return false;
        return true;
    }

    private void MergeOutputsEvent(JsonObject evt)
    {
        bool needRefresh = false;
        lock (_stateLock)
        {
            var incomingArr = evt["outputs"] as JsonArray;
            bool hasHouse = evt["has_house"]?.GetValue<bool>() == true;
            bool canStereo = evt["can_stereo"]?.GetValue<bool>() == true;
            int incomingHouseCount = 0;
            string? incomingModel = null;
            if (incomingArr is not null)
            {
                foreach (var item in incomingArr)
                {
                    if (item is not JsonObject obj) continue;
                    var kind = obj["kind"]?.ToString();
                    if (kind == "house") incomingHouseCount++;
                    else if (kind == "station") incomingModel = obj["model"]?.ToString();
                }
            }

            int prevHouseCount = 0;
            string? prevModel = null;
            if (_outputs is JsonObject prev && prev["outputs"] is JsonArray prevArr)
            {
                foreach (var item in prevArr)
                {
                    if (item is not JsonObject obj) continue;
                    var kind = obj["kind"]?.ToString();
                    if (kind == "house") prevHouseCount++;
                    else if (kind == "station") prevModel = obj["model"]?.ToString();
                }
            }

            bool orderMentionsHouse = false;
            if (evt["output_order"] is JsonArray ord)
            {
                foreach (var x in ord)
                {
                    if ((x?.ToString() ?? "").StartsWith("house:", StringComparison.Ordinal))
                    {
                        orderMentionsHouse = true;
                        break;
                    }
                }
            }

            // Speaker's outputs.set RPC returns a partial snapshot (no peers, model=null,
            // local_active reset to true) while keeping can_stereo=true / house:* in output_order.
            bool isPartialHouseDrop = hasHouse && incomingHouseCount == 0 &&
                (canStereo || (prevHouseCount > 0 && orderMentionsHouse) ||
                 (!string.IsNullOrEmpty(prevModel) && string.IsNullOrEmpty(incomingModel)));

            if (isPartialHouseDrop)
            {
                needRefresh = true;
                if (_outputs is JsonObject prevFull && prevFull["outputs"] is JsonArray)
                {
                    var merged = (JsonObject)prevFull.DeepClone();
                    if (incomingArr is not null && merged["outputs"] is JsonArray mergedArr)
                    {
                        for (int i = mergedArr.Count - 1; i >= 0; i--)
                        {
                            if (mergedArr[i]?["group"]?.ToString() == "virtual")
                                mergedArr.RemoveAt(i);
                        }
                        foreach (var item in incomingArr)
                        {
                            if (item is JsonObject obj && obj["group"]?.ToString() == "virtual")
                                mergedArr.Add(obj.DeepClone());
                        }
                        var actIds = new JsonArray();
                        var actNames = new List<string>();
                        foreach (var item in mergedArr)
                        {
                            if (item is not JsonObject obj) continue;
                            if (obj["active"]?.GetValue<bool>() == true)
                            {
                                actIds.Add(obj["id"]?.ToString() ?? "");
                                actNames.Add(obj["label"]?.ToString() ?? obj["id"]?.ToString() ?? "");
                            }
                        }
                        merged["active_ids"] = actIds;
                        if (actNames.Count == 1) merged["active_label"] = actNames[0];
                        else if (actNames.Count == 2) merged["active_label"] = $"{actNames[0]} + {actNames[1]}";
                        else if (actNames.Count > 2) merged["active_label"] = $"{actNames[0]} + ещё {actNames.Count - 1}";
                    }
                    if (evt["output_order"] is JsonArray newOrd && newOrd.Count > 0)
                        merged["output_order"] = newOrd.DeepClone();
                    _outputs = merged;
                }
                else
                {
                    _outputs = evt.DeepClone();
                }
            }
            else
            {
                _outputs = evt.DeepClone();
            }

            if (_pendingOrder is not null && _outputs is JsonObject curOut)
            {
                if (Environment.TickCount64 >= _pendingOrderUntil || OrderMatches(evt["output_order"] as JsonArray, _pendingOrder))
                {
                    _pendingOrder = null;
                }
                else
                {
                    ApplyOrderInPlace(curOut, _pendingOrder);
                }
            }
        }

        if (needRefresh)
            ScheduleOutputsRefresh(120);
    }

    public void SetOutput(JsonObject payload)
    {
        lock (_stateLock)
        {
            if (!_connected) return;
            if (payload["order"] is JsonArray reqOrd && reqOrd.Count > 0)
            {
                var ordList = new List<string>();
                foreach (var x in reqOrd)
                {
                    var s = x?.ToString();
                    if (!string.IsNullOrEmpty(s)) ordList.Add(s);
                }
                if (ordList.Count > 0)
                {
                    _pendingOrder = ordList;
                    _pendingOrderUntil = Environment.TickCount64 + 1800;
                    if (_outputs is JsonObject cur) ApplyOrderInPlace(cur, ordList);
                }
            }
        }
        var obj = new JsonObject { ["type"] = "set_output" };
        foreach (var kv in payload) obj[kv.Key] = kv.Value?.DeepClone();
        SendJson(obj);
        // Do not immediately re-query outputs after reorder (prevents fighting in-flight speaker state).
        // Speaker pushes its own `outputs` event; only refresh on a partial drop or delayed settle.
        bool isOrderOnly = payload.Count == 1 && payload.ContainsKey("order");
        ScheduleOutputsRefresh(isOrderOnly ? 1200 : 450);
    }

    public async Task<JsonObject> CheckHealthAsync(string? host, int? port)
    {
        var conn = Config.Get()["connection"]!;
        var h = (string.IsNullOrWhiteSpace(host) ? conn["host"]?.ToString() : host)?.Trim() ?? "";
        int p = port ?? JsonUtil.AsInt(conn["port"], 8095);
        if (string.IsNullOrEmpty(h))
            return new JsonObject { ["ok"] = false, ["error"] = "Укажите IP или адрес колонки" };
        using var hc = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        string lastErr = "";
        foreach (var path in new[] { "/health", "/healthz" })
        {
            try
            {
                var resp = await hc.GetAsync($"http://{h}:{p}{path}");
                if (resp.IsSuccessStatusCode)
                {
                    var txt = await resp.Content.ReadAsStringAsync();
                    var node = JsonNode.Parse(txt) ?? new JsonObject();
                    return new JsonObject { ["ok"] = true, ["endpoint"] = path, ["health"] = node };
                }
                lastErr = $"HTTP {(int)resp.StatusCode} от {h}:{p}{path}";
            }
            catch (Exception ex)
            {
                lastErr = $"Нет связи с {h}:{p}: {ex.Message}";
            }
        }
        return new JsonObject { ["ok"] = false, ["error"] = lastErr };
    }

    private void SetConn(string status, string msg)
    {
        lock (_stateLock)
        {
            _connStatus = status;
            _connMessage = msg;
            _connected = status == "ok";
            if (!_connected)
            {
                _dialogState = "";
                _micStreaming = _manualMic;
                _musicPlaying = false;
                _allowMediaIn = false;
                _mediaInActive = false;
                _mediaInNodeId = "";
                _mediaInByName = "";
                _rxStreamLabel = "";
                _clockSynced = false;
            }
            Audio.SetFlags(_micStreaming, _dialogState is "listening" or "thinking" or "speaking", _musicPlaying);
        }
    }

    private async Task WsLoopAsync(CancellationToken ct)
    {
        int backoffMs = 1500;
        while (!ct.IsCancellationRequested)
        {
            var conn = Config.Get()["connection"]!;
            var host = (conn["host"]?.ToString() ?? "").Trim();
            var port = JsonUtil.AsInt(conn["port"], 8095);
            var wsPath = conn["ws_path"]?.ToString() ?? "/ws";
            var token = (conn["token"]?.ToString() ?? "").Trim();
            var route = conn["reply_target"]?.ToString() ?? "self";

            if (!_wantConnect || string.IsNullOrEmpty(host) || string.IsNullOrEmpty(token))
            {
                SetConn(_wantConnect && string.IsNullOrEmpty(token) ? "error" : "disconnected",
                        _wantConnect && string.IsNullOrEmpty(token) ? "Укажите токен узла" : "Отключено");
                try { await _reconnectSignal.WaitAsync(ct); } catch { break; }
                continue;
            }

            var url = $"ws://{host}:{port}{wsPath}";
            SetConn("connecting", $"Подключение к {host}:{port}...");
            using var ws = new ClientWebSocket();
            ws.Options.SetRequestHeader("Authorization", $"Bearer {token}");
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);

            try
            {
                using var openCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                openCts.CancelAfter(TimeSpan.FromSeconds(6));
                await ws.ConnectAsync(new Uri(url), openCts.Token);
                backoffMs = 1500;
                SetConn("ok", "Подключено");
                Log("info", $"Подключено к {url}");
                await RunSessionAsync(ws, route, ct);
            }
            catch (WebSocketException ex) when (ex.Message.Contains("401"))
            {
                SetConn("error", "Колонка отклонила токен (401)");
                Log("err", "Колонка отклонила токен (401)");
                _wantConnect = false;
                continue;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                SetConn("error", $"Нет связи: {ex.Message}");
                Log("warn", $"Разрыв WS: {ex.Message}. Повтор через {backoffMs / 1000.0:F1} с");
            }

            try
            {
                await _reconnectSignal.WaitAsync(backoffMs, ct);
                backoffMs = 1500;
            }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task RunSessionAsync(ClientWebSocket ws, string route, CancellationToken ct)
    {
        using var sessCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var sendLock = new SemaphoreSlim(1, 1);
        var tok = sessCts.Token;

        async Task SafeSendAsync(byte[] payload, WebSocketMessageType msgType)
        {
            await sendLock.WaitAsync(tok);
            try
            {
                if (ws.State == WebSocketState.Open)
                    await ws.SendAsync(payload, msgType, true, tok);
            }
            finally
            {
                sendLock.Release();
            }
        }

        SendJson(new JsonObject { ["type"] = "config", ["reply_target"] = route, ["mic_mode"] = "jarvis" });
        SendJson(new JsonObject { ["type"] = "get_outputs" });

        var recvTask = Task.Run(async () =>
        {
            var buf = new byte[128 * 1024];
            var ms = new MemoryStream();
            while (ws.State == WebSocketState.Open && !tok.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult r;
                do
                {
                    r = await ws.ReceiveAsync(buf, tok);
                    if (r.MessageType == WebSocketMessageType.Close) return;
                    ms.Write(buf, 0, r.Count);
                } while (!r.EndOfMessage);

                if (r.MessageType == WebSocketMessageType.Binary)
                {
                    var frame = Protocol.UnpackFrame(ms.ToArray());
                    if (frame is not null)
                    {
                        Interlocked.Increment(ref _recvFrames);
                        var f = frame.Value;
                        switch (f.Kind)
                        {
                            case Protocol.KindVoice: Audio.PushVoice(f.Rate, f.Channels, f.Pcm); break;
                            case Protocol.KindCue: Audio.PushCue(f.Rate, f.Channels, f.Pcm); break;
                            case Protocol.KindMusic:
                                if (!PcStream.IsRunning) Audio.PushMusic(f.Rate, f.Channels, f.Pcm);
                                break;
                        }
                    }
                }
                else if (r.MessageType == WebSocketMessageType.Text)
                {
                    var text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    try
                    {
                        if (JsonNode.Parse(text) is JsonObject evt) HandleEvent(evt);
                    }
                    catch { }
                }
            }
        }, tok);

        var cmdTask = Task.Run(async () =>
        {
            await foreach (var json in _cmdTx.Reader.ReadAllAsync(tok))
            {
                if (ws.State != WebSocketState.Open) break;
                var bytes = Encoding.UTF8.GetBytes(json);
                await SafeSendAsync(bytes, WebSocketMessageType.Text);
            }
        }, tok);

        var micTask = Task.Run(async () =>
        {
            await foreach (var pcm in _micTx.Reader.ReadAllAsync(tok))
            {
                if (ws.State != WebSocketState.Open) break;
                bool stream;
                lock (_stateLock) stream = _micStreaming && _inOwnDialog || _manualMic;
                if (!stream) continue;
                var rt = Config.Get()["connection"]?["reply_target"]?.ToString() ?? "self";
                var frame = Protocol.PackFrame(Protocol.KindMic, Protocol.RouteFlag(rt), 1, 16000, _micSeq++, pcm);
                if (frame is not null)
                {
                    Interlocked.Increment(ref _sentFrames);
                    await SafeSendAsync(frame, WebSocketMessageType.Binary);
                }
            }
        }, tok);

        var mediaTask = Task.Run(async () =>
        {
            await foreach (var pcm in _mediaTx.Reader.ReadAllAsync(tok))
            {
                if (ws.State != WebSocketState.Open) break;
                if (!PcStream.IsRunning) continue;
                var frame = Protocol.PackFrame(Protocol.KindMediaIn, 0, 2, PcAudioStreamer.OutRate, _mediaSeq++, pcm);
                if (frame is not null)
                    await SafeSendAsync(frame, WebSocketMessageType.Binary);
            }
        }, tok);

        var syncTask = Task.Run(async () =>
        {
            while (ws.State == WebSocketState.Open && !tok.IsCancellationRequested)
            {
                await Task.Delay(_clockSynced ? 5000 : 1000, tok);
                long seq;
                double c0 = _sw.Elapsed.TotalMilliseconds * 1000.0;
                lock (_stateLock)
                {
                    seq = ++_probeSeq;
                    _probes[seq] = c0;
                    if (_probes.Count > 16) _probes.Clear();
                }
                SendJson(new JsonObject { ["type"] = "clock_sync", ["seq"] = seq, ["c0"] = (long)c0 });
            }
        }, tok);

        var watchTask = Task.Run(async () =>
        {
            await _reconnectSignal.WaitAsync(tok);
            SignalReconnect(); // re-signal for outer loop if needed
        }, tok);

        var done = await Task.WhenAny(recvTask, cmdTask, micTask, mediaTask, syncTask, watchTask);
        if (done.IsFaulted && done.Exception is not null)
            Log("warn", $"WS поток завершился с ошибкой: {done.Exception.GetBaseException().Message}");
        sessCts.Cancel();
        if (PcStream.IsRunning)
        {
            PcStream.Stop();
            while (_mediaTx.Reader.TryRead(out _)) { }
            Log("warn", "Трансляция звука ПК остановлена (потеряна связь с колонкой)");
        }
        lock (_stateLock)
        {
            _pendingTrigger = false;
            _inOwnDialog = false;
            _dialogState = "";
            _micStreaming = _manualMic;
            _busy = false;
            _busyById = "";
            _busyByName = "";
        }
        Audio.SetFlags(_manualMic, false, _musicPlaying);
        Audio.SetDucking(false);
        try { if (ws.State == WebSocketState.Open) await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); } catch { }
    }

    private void HandleEvent(JsonObject evt)
    {
        var type = evt["type"]?.ToString() ?? "";
        switch (type)
        {
            case "hello":
                var id = evt["node_id"]?.ToString() ?? "";
                var name = evt["name"]?.ToString() ?? "";
                bool hBusy = evt["busy"]?.GetValue<bool>() ?? (evt["in_dialog"]?.GetValue<bool>() ?? false);
                var hActiveId = evt["active_dialog_node"]?.ToString() ?? "";
                bool hAllowMedia = evt["allow_media_in"]?.GetValue<bool>() == true;
                var hMedia = evt["media_in"] as JsonObject;
                lock (_stateLock)
                {
                    _nodeId = id;
                    if (!string.IsNullOrEmpty(name)) _nodeName = name;
                    _musicPlaying = evt["music_playing"]?.GetValue<bool>() == true;
                    _busy = hBusy;
                    _busyById = hActiveId;
                    _busyByName = "";
                    _allowMediaIn = hAllowMedia || hMedia?["allowed"]?.GetValue<bool>() == true;
                    _mediaInActive = hMedia?["active"]?.GetValue<bool>() == true;
                    _mediaInNodeId = hMedia?["node_id"]?.ToString() ?? "";
                    _mediaInByName = hMedia?["by_name"]?.ToString() ?? "";
                }
                if (evt["outputs"] is JsonObject o) MergeOutputsEvent(o);
                if (!string.IsNullOrEmpty(name))
                    Config.Update(new JsonObject { ["connection"] = new JsonObject { ["node_name"] = name } });
                Log("info", $"Узел «{name}» ({id}) готов" + (hBusy ? " (канал сейчас занят)" : ""));
                break;
            case "mic_status":
                bool avail = evt["available"]?.GetValue<bool>() ?? true;
                bool mBusy = evt["busy"]?.GetValue<bool>() ?? !avail;
                var mActiveId = evt["active_node_id"]?.ToString() ?? "";
                var mByName = evt["by_name"]?.ToString() ?? "";
                string? fireSrc = null, fireRt = null;
                bool denied = false;
                lock (_stateLock)
                {
                    _busy = mBusy;
                    _busyById = mActiveId;
                    _busyByName = mByName;
                    if (_pendingTrigger)
                    {
                        _pendingTrigger = false;
                        if (avail)
                        {
                            fireSrc = _pendingTriggerSource;
                            fireRt = _pendingTriggerRoute;
                        }
                        else
                        {
                            denied = true;
                            var busyLabel = string.IsNullOrEmpty(mByName) ? "другое устройство" : mByName;
                            _errorText = $"Микрофон занят: {busyLabel}";
                        }
                    }
                }
                if (fireSrc is not null && fireRt is not null)
                    SendActualTrigger(fireSrc, fireRt);
                else if (denied)
                {
                    Audio.ResetWakeAfterDialog();
                    var busyLabel = string.IsNullOrEmpty(mByName) ? "другое устройство" : mByName;
                    Log("warn", $"Активация отклонена — микрофон сейчас занят («{busyLabel}»)");
                }
                break;
            case "busy":
                var bById = evt["by_node_id"]?.ToString() ?? "";
                var bByName = evt["by_name"]?.ToString() ?? "";
                var bMsg = evt["message"]?.ToString() ?? (string.IsNullOrEmpty(bByName) ? "Микрофон сейчас занят." : $"Микрофон сейчас занят («{bByName}»).");
                bool resetBusy = false;
                lock (_stateLock)
                {
                    _pendingTrigger = false;
                    _busy = true;
                    _busyById = bById;
                    _busyByName = bByName;
                    _errorText = bMsg;
                    if (_inOwnDialog && bById != _nodeId)
                    {
                        _inOwnDialog = false;
                        _dialogState = "";
                        _micStreaming = _manualMic;
                        Audio.SetFlags(_micStreaming, false, _musicPlaying);
                        Audio.SetDucking(false);
                        resetBusy = true;
                    }
                }
                if (resetBusy) Audio.ResetWakeAfterDialog();
                Log("warn", bMsg);
                break;
            case "outputs":
                MergeOutputsEvent(evt);
                break;
            case "clock_sync":
                var seq = evt["seq"]?.GetValue<long>() ?? 0;
                lock (_stateLock)
                {
                    if (_probes.Remove(seq, out var c0))
                    {
                        _clockRttMs = Math.Max(0, _sw.Elapsed.TotalMilliseconds * 1000.0 - c0) / 1000.0;
                        _clockSynced = true;
                    }
                }
                break;
            case "music":
                lock (_stateLock) _musicPlaying = evt["playing"]?.GetValue<bool>() == true;
                Log("info", _musicPlaying ? "Музыка: играет" : "Музыка: пауза");
                break;
            case "media_in":
                bool miAllowed = evt["allowed"]?.GetValue<bool>() == true;
                bool miActive = evt["active"]?.GetValue<bool>() == true;
                var miNode = evt["node_id"]?.ToString() ?? "";
                var miName = evt["by_name"]?.ToString() ?? "";
                lock (_stateLock)
                {
                    _allowMediaIn = miAllowed;
                    _mediaInActive = miActive;
                    _mediaInNodeId = miNode;
                    _mediaInByName = miName;
                }
                if (!miAllowed && PcStream.IsRunning)
                    StopPcStream(sendWs: false);
                break;
            case "media_in_control":
                var miAction = evt["action"]?.ToString() ?? "";
                if (miAction is "stop" or "pause" && PcStream.IsRunning)
                {
                    StopPcStream(sendWs: false);
                    Log("info", "Трансляция звука ПК остановлена с колонки");
                }
                break;
            case "stream_start":
                var sname = evt["stream"]?.ToString() ?? "";
                var label = sname switch { "voice" => "Голос", "music" => "Музыка", "cue" => "Сигнал", _ => sname };
                var khz = (int)Math.Round(JsonUtil.AsDouble(evt["rate"], 0) / 1000.0);
                var ch = JsonUtil.AsInt(evt["channels"], 1);
                lock (_stateLock) { _rxStreamLabel = label; _rxFormat = $"{khz} кГц / {ch} кан."; }
                if (sname == "voice") Audio.SetDucking(true);
                break;
            case "stream_stop":
                var sn = evt["stream"]?.ToString() ?? "";
                Audio.ClearStream(sn);
                lock (_stateLock) { _rxStreamLabel = ""; Audio.SetDucking(_dialogState is "listening" or "thinking" or "speaking"); }
                break;
            case "state":
                var dlg = evt["dialog"]?.ToString() ?? "";
                bool sBusy = evt["busy"]?.GetValue<bool>() ?? (dlg != "ended" && !string.IsNullOrEmpty(dlg));
                var sActiveId = evt["active_node_id"]?.ToString() ?? "";
                var sByName = evt["by_name"]?.ToString() ?? "";
                bool resetWake = false;
                lock (_stateLock)
                {
                    if (dlg == "ended")
                    {
                        _pendingTrigger = false;
                        _inOwnDialog = false;
                        _dialogState = "";
                        _busy = false;
                        _busyById = "";
                        _busyByName = "";
                        _errorText = "";
                        _micStreaming = _manualMic;
                        Audio.SetFlags(_micStreaming, false, _musicPlaying);
                        Audio.SetDucking(false);
                        resetWake = true;
                    }
                    else if (dlg is "listening" or "thinking" or "speaking")
                    {
                        _busy = sBusy;
                        _busyById = sActiveId;
                        _busyByName = sByName;
                        bool mine = (!string.IsNullOrEmpty(_nodeId) && sActiveId == _nodeId)
                            || (string.IsNullOrEmpty(sActiveId) && _inOwnDialog);
                        if (mine)
                        {
                            _dialogState = dlg;
                            _micStreaming = true;
                            Audio.SetFlags(true, true, _musicPlaying);
                            Audio.SetDucking(true);
                        }
                        else
                        {
                            _inOwnDialog = false;
                            _dialogState = "";
                            _micStreaming = _manualMic;
                            Audio.SetFlags(_micStreaming, false, _musicPlaying);
                            Audio.SetDucking(false);
                        }
                    }
                }
                if (resetWake) Audio.ResetWakeAfterDialog();
                break;
            case "error":
                var msg = evt["message"]?.ToString() ?? "Ошибка команды";
                lock (_stateLock) _errorText = msg;
                Log("err", msg);
                break;
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        SignalReconnect();
        try { _wsTask?.Wait(1000); } catch { }
        PcStream.Dispose();
        Audio.Dispose();
        _cts.Dispose();
    }
}
