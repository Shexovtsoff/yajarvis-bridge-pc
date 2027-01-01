using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace YajarvisHub;

public sealed class ConfigStore
{
    private readonly object _lock = new();
    private readonly string _path;
    private JsonObject _data;

    public ConfigStore(string? customPath = null)
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var newPath = Path.Combine(appData, "YajarvisHub", "config.json");
        var legacyPath = Path.Combine(appData, "YaJarvisBridgePC", "config.json");
        if (customPath is null && !File.Exists(newPath) && File.Exists(legacyPath))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(newPath)!);
                File.Copy(legacyPath, newPath, overwrite: false);
            }
            catch { }
        }
        _path = customPath ?? newPath;
        _data = Load();
    }

    public string FilePath => _path;

    public static JsonObject DefaultConfig() => new()
    {
        ["connection"] = new JsonObject
        {
            ["host"] = "",
            ["port"] = 8095,
            ["ws_path"] = "/ws",
            ["token"] = "",
            ["node_name"] = "",
            ["reply_target"] = "self",
            ["auto_connect"] = true,
            ["panel_port"] = 8080,
            ["panel_password"] = ""
        },
        ["audio"] = new JsonObject
        {
            ["input_device"] = null,
            ["output_device"] = null,
            ["volume"] = 85,
            ["muted"] = false,
            ["mic_muted"] = false,
            ["duck_level"] = 0.22,
            ["mic_gain"] = 1.0,
            ["local_chime"] = true,
            ["aec_enabled"] = true,
            ["ns_enabled"] = true,
            ["agc_enabled"] = true,
            ["aec_delay_ms"] = 50
        },
        ["vad"] = new JsonObject
        {
            ["enabled"] = true,
            ["engine"] = "silero",
            ["threshold"] = 0.5,
            ["hangover_ms"] = 1400,
            ["pre_roll_ms"] = 960,
            ["rms_threshold"] = 0.015
        },
        ["wakeword"] = new JsonObject
        {
            ["enabled"] = true,
            ["engine"] = "oww",
            ["sensitivity"] = 5,
            ["min_prob"] = 0.0,
            ["pause_during_music"] = false,
            ["music_sensitivity_offset"] = -2,
            ["noise_reduction"] = false
        },
        ["hotkeys"] = new JsonObject
        {
            ["trigger"] = "Ctrl+Alt+Space",
            ["toggle_wakeword"] = "Ctrl+Alt+W",
            ["play_pause"] = "Ctrl+Alt+P",
            ["next_track"] = "Ctrl+Alt+Right",
            ["prev_track"] = "Ctrl+Alt+Left",
            ["toggle_panel"] = "Ctrl+Alt+J"
        },
        ["ui"] = new JsonObject
        {
            ["show_widget"] = true,
            ["widget_x"] = null,
            ["widget_y"] = null,
            ["widget_opacity"] = 0.96,
            ["widget_always_on_top"] = true,
            ["widget_expanded"] = false,
            ["widget_wide"] = false,
            ["zoom_percent"] = 100,
            ["panel_host"] = "127.0.0.1",
            ["panel_port"] = 8775,
            ["panel_x"] = null,
            ["panel_y"] = null,
            ["panel_width"] = 1000,
            ["panel_height"] = 840,
            ["panel_maximized"] = false,
            ["open_panel_on_start"] = true,
            ["theme"] = "jarvis",
            ["speaker_skin"] = "classic",
            ["show_speaker_icons"] = true
        },
        ["pc_stream"] = new JsonObject
        {
            ["device"] = "loopback:default"
        }
    };

    private JsonObject Load()
    {
        var merged = DefaultConfig();
        if (!File.Exists(_path)) return merged;
        try
        {
            var raw = File.ReadAllText(_path);
            var parsed = JsonNode.Parse(raw) as JsonObject;
            if (parsed is not null) DeepMerge(merged, parsed);
        }
        catch { }
        Normalize(merged);
        return merged;
    }

    private static void DeepMerge(JsonObject target, JsonObject patch)
    {
        foreach (var kv in patch)
        {
            if (kv.Value is JsonObject pObj && target[kv.Key] is JsonObject tObj)
            {
                DeepMerge(tObj, pObj);
            }
            else
            {
                target[kv.Key] = kv.Value?.DeepClone();
            }
        }
    }

    private static void ClampInt(JsonObject obj, string key, int min, int max, int defVal)
    {
        int val = defVal;
        if (obj[key] is JsonValue jv)
        {
            if (jv.TryGetValue<int>(out var i)) val = i;
            else if (jv.TryGetValue<double>(out var d)) val = (int)Math.Round(d);
            else if (jv.TryGetValue<string>(out var s) && int.TryParse(s, out var ps)) val = ps;
        }
        obj[key] = Math.Clamp(val, min, max);
    }

    private static void ClampDouble(JsonObject obj, string key, double min, double max, double defVal)
    {
        double val = defVal;
        if (obj[key] is JsonValue jv)
        {
            if (jv.TryGetValue<double>(out var d)) val = d;
            else if (jv.TryGetValue<int>(out var i)) val = i;
            else if (jv.TryGetValue<string>(out var s) && double.TryParse(s, out var ps)) val = ps;
        }
        obj[key] = Math.Clamp(val, min, max);
    }

    private static void Normalize(JsonObject d)
    {
        if (d["audio"] is JsonObject audio)
        {
            ClampInt(audio, "volume", 0, 150, 85);
            ClampDouble(audio, "duck_level", 0.0, 1.0, 0.22);
            ClampDouble(audio, "mic_gain", 0.1, 4.0, 1.0);
            ClampInt(audio, "aec_delay_ms", 0, 300, 50);
        }
        if (d["vad"] is JsonObject vad)
        {
            ClampDouble(vad, "threshold", 0.05, 0.95, 0.5);
            ClampInt(vad, "hangover_ms", 200, 5000, 1400);
            ClampInt(vad, "pre_roll_ms", 160, 2000, 960);
            ClampDouble(vad, "rms_threshold", 0.001, 0.5, 0.015);
        }
        if (d["wakeword"] is JsonObject ww)
        {
            ClampInt(ww, "sensitivity", 1, 10, 5);
            ClampDouble(ww, "min_prob", 0.0, 0.99, 0.0);
            ClampInt(ww, "music_sensitivity_offset", -6, 2, -2);
        }
        if (d["connection"] is JsonObject conn)
        {
            ClampInt(conn, "port", 1, 65535, 8095);
            ClampInt(conn, "panel_port", 1, 65535, 8080);
            var ws = (conn["ws_path"]?.ToString() ?? "/ws").Trim();
            if (string.IsNullOrEmpty(ws)) ws = "/ws";
            conn["ws_path"] = ws.StartsWith('/') ? ws : "/" + ws;
            var rt = conn["reply_target"]?.ToString() ?? "self";
            if (rt is not ("self" or "station" or "both" or "all")) conn["reply_target"] = "self";
        }
        if (d["ui"] is JsonObject ui)
        {
            ClampDouble(ui, "widget_opacity", 0.45, 1.0, 0.96);
            ClampInt(ui, "zoom_percent", 100, 150, 100);
            ClampInt(ui, "panel_port", 1, 65535, 8775);
            ClampInt(ui, "panel_width", 740, 4096, 1000);
            ClampInt(ui, "panel_height", 560, 4096, 840);
            var h = (ui["panel_host"]?.ToString() ?? "127.0.0.1").Trim();
            ui["panel_host"] = string.IsNullOrEmpty(h) ? "127.0.0.1" : h;
            var th = ui["theme"]?.ToString() ?? "jarvis";
            if (th is not ("bridge" or "jarvis" or "emerald")) ui["theme"] = "jarvis";
            var sk = ui["speaker_skin"]?.ToString() ?? "classic";
            if (sk is not ("classic" or "brain_jar")) ui["speaker_skin"] = "classic";
        }
    }

    public JsonObject Get()
    {
        lock (_lock)
        {
            return (JsonObject)_data.DeepClone();
        }
    }

    public JsonObject PublicView()
    {
        var copy = Get();
        if (copy["connection"] is JsonObject conn)
        {
            var tok = conn["token"]?.ToString() ?? "";
            conn.Remove("token");
            conn["has_token"] = !string.IsNullOrEmpty(tok);
            conn["token_hint"] = tok.Length >= 4 ? tok[^4..] : "";

            var pw = conn["panel_password"]?.ToString() ?? "";
            conn.Remove("panel_password");
            conn["has_panel_password"] = !string.IsNullOrEmpty(pw);
        }
        return copy;
    }

    public JsonObject Update(JsonObject patch)
    {
        lock (_lock)
        {
            var clean = (JsonObject)patch.DeepClone();
            if (clean["connection"] is JsonObject conn)
            {
                if (conn.ContainsKey("token"))
                {
                    bool clear = conn["clear_token"]?.GetValue<bool>() == true;
                    conn.Remove("clear_token");
                    var tok = (conn["token"]?.ToString() ?? "").Trim();
                    if (clear) conn["token"] = "";
                    else if (string.IsNullOrEmpty(tok)) conn.Remove("token");
                    else conn["token"] = tok;
                }
                if (conn.ContainsKey("panel_password"))
                {
                    bool clear = conn["clear_panel_password"]?.GetValue<bool>() == true;
                    conn.Remove("clear_panel_password");
                    var pw = conn["panel_password"]?.ToString() ?? "";
                    if (clear) conn["panel_password"] = "";
                    else if (string.IsNullOrEmpty(pw)) conn.Remove("panel_password");
                }
            }
            DeepMerge(_data, clean);
            Normalize(_data);
            try
            {
                var dir = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var tmp = _path + ".tmp";
                var json = _data.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(tmp, json);
                File.Move(tmp, _path, true);
            }
            catch { }
            return (JsonObject)_data.DeepClone();
        }
    }
}
