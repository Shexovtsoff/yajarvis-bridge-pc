using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace YajarvisHub;

/// <summary>
/// Fast LAN discovery for physical YaJarvis speakers (:8080),
/// using the exact same recognition checks as `yajarvis-android` (`SpeakerApi.kt`).
/// Caches discovered speakers in `%APPDATA%\YajarvisHub\speakers.json`.
/// </summary>
public sealed class SpeakerDiscovery
{
    public sealed record FoundSpeaker(
        string Ip,
        int Port,
        string Name,
        string Version,
        string Model,
        bool Online,
        DateTime LastSeenUtc);

    private readonly object _lock = new();
    private readonly Dictionary<string, FoundSpeaker> _items = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _cachePath;
    private readonly HttpClient _http;
    private int _scanning;

    public bool IsScanning => Volatile.Read(ref _scanning) == 1;
    public event Action? Changed;

    public SpeakerDiscovery()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var dir = Path.Combine(appData, "YajarvisHub");
        Directory.CreateDirectory(dir);
        _cachePath = Path.Combine(dir, "speakers.json");
        var legacyCache = Path.Combine(appData, "YaJarvisBridgePC", "speakers.json");
        if (!File.Exists(_cachePath) && File.Exists(legacyCache))
        {
            try { File.Copy(legacyCache, _cachePath, overwrite: false); } catch { }
        }

        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(420),
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromSeconds(15),
            MaxConnectionsPerServer = 2
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(950) };

        LoadCache();
    }

    private void LoadCache()
    {
        try
        {
            if (!File.Exists(_cachePath)) return;
            var arr = JsonNode.Parse(File.ReadAllText(_cachePath)) as JsonArray;
            if (arr is null) return;
            lock (_lock)
            {
                foreach (var n in arr)
                {
                    if (n is not JsonObject o) continue;
                    var ip = (o["ip"]?.ToString() ?? "").Trim();
                    if (string.IsNullOrEmpty(ip)) continue;
                    int port = JsonUtil.AsInt(o["port"], 8080);
                    var name = (o["name"]?.ToString() ?? "").Trim();
                    var ver = (o["version"]?.ToString() ?? "").Trim();
                    var model = (o["model"]?.ToString() ?? "").Trim();
                    _items[Key(ip, port)] = new FoundSpeaker(ip, port, name, ver, model, false, DateTime.MinValue);
                }
            }
        }
        catch { }
    }

    private void SaveCache()
    {
        try
        {
            JsonArray arr;
            lock (_lock)
            {
                arr = new JsonArray();
                foreach (var s in _items.Values.OrderBy(x => x.Ip, StringComparer.Ordinal))
                {
                    arr.Add(new JsonObject
                    {
                        ["ip"] = s.Ip,
                        ["port"] = s.Port,
                        ["name"] = s.Name,
                        ["version"] = s.Version,
                        ["model"] = s.Model
                    });
                }
            }
            File.WriteAllText(_cachePath, arr.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private static string Key(string ip, int port) => $"{ip}:{port}";

    public void EnsureKnownSpeaker(string? ip, int port, string? name = null, string? model = null)
    {
        var cleanIp = (ip ?? "").Trim();
        if (string.IsNullOrEmpty(cleanIp)) return;
        bool changed = false;
        lock (_lock)
        {
            var k = Key(cleanIp, port);
            if (_items.TryGetValue(k, out var existing))
            {
                var nextName = !string.IsNullOrWhiteSpace(name) ? name.Trim() : existing.Name;
                var nextModel = !string.IsNullOrWhiteSpace(model) ? model.Trim() : existing.Model;
                if (nextName != existing.Name || nextModel != existing.Model)
                {
                    _items[k] = existing with { Name = nextName, Model = nextModel };
                    changed = true;
                }
            }
            else
            {
                _items[k] = new FoundSpeaker(cleanIp, port, (name ?? "").Trim(), "", (model ?? "").Trim(), false, DateTime.MinValue);
                changed = true;
            }
        }
        if (changed)
        {
            SaveCache();
            Changed?.Invoke();
        }
    }

    public JsonObject SnapshotJson(string? currentHost, int currentPort)
    {
        var curIp = (currentHost ?? "").Trim();
        List<FoundSpeaker> list;
        lock (_lock)
        {
            list = _items.Values
                .OrderByDescending(x => string.Equals(x.Ip, curIp, StringComparison.OrdinalIgnoreCase) && x.Port == currentPort)
                .ThenByDescending(x => x.Online)
                .ThenBy(x => string.IsNullOrEmpty(x.Name) ? 1 : 0)
                .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Ip, StringComparer.Ordinal)
                .ToList();
        }
        var arr = new JsonArray();
        foreach (var s in list)
        {
            arr.Add(new JsonObject
            {
                ["ip"] = s.Ip,
                ["port"] = s.Port,
                ["name"] = s.Name,
                ["label"] = string.IsNullOrWhiteSpace(s.Name) ? s.Ip : s.Name,
                ["version"] = s.Version,
                ["model"] = s.Model,
                ["online"] = s.Online,
                ["is_current"] = string.Equals(s.Ip, curIp, StringComparison.OrdinalIgnoreCase) && s.Port == currentPort,
                ["url"] = $"http://{s.Ip}:{s.Port}/"
            });
        }
        return new JsonObject
        {
            ["ok"] = true,
            ["scanning"] = IsScanning,
            ["speakers"] = arr
        };
    }

    public List<FoundSpeaker> GetList(string? currentHost, int currentPort)
    {
        var curIp = (currentHost ?? "").Trim();
        lock (_lock)
        {
            return _items.Values
                .OrderByDescending(x => string.Equals(x.Ip, curIp, StringComparison.OrdinalIgnoreCase) && x.Port == currentPort)
                .ThenByDescending(x => x.Online)
                .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Ip, StringComparer.Ordinal)
                .ToList();
        }
    }

    public void StartScanInBackground(string? currentHost, int currentPort = 8080, string? currentName = null)
    {
        if (!string.IsNullOrWhiteSpace(currentHost))
            EnsureKnownSpeaker(currentHost, currentPort, currentName);
        if (Interlocked.Exchange(ref _scanning, 1) == 1) return;
        Changed?.Invoke();
        _ = Task.Run(async () =>
        {
            try { await RunScanAsync(currentHost, currentPort); }
            finally
            {
                Interlocked.Exchange(ref _scanning, 0);
                Changed?.Invoke();
            }
        });
    }

    private async Task RunScanAsync(string? currentHost, int port)
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(currentHost)) candidates.Add(currentHost.Trim());
        lock (_lock)
        {
            foreach (var s in _items.Values) candidates.Add(s.Ip);
        }

        // Collect all active private IPv4 /24 prefixes (skip loopback/virtual link-local)
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var ipProps = ni.GetIPProperties();
            foreach (var ua in ipProps.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var b = ua.Address.GetAddressBytes();
                if (b[0] == 127 || (b[0] == 169 && b[1] == 254)) continue;
                // Only scan common private LAN subnets (/24)
                bool isPrivate = b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
                if (!isPrivate) continue;
                string prefix = $"{b[0]}.{b[1]}.{b[2]}.";
                for (int host = 1; host <= 254; host++)
                    candidates.Add(prefix + host);
            }
        }

        var sem = new SemaphoreSlim(48);
        var discoveredNow = new System.Collections.Concurrent.ConcurrentDictionary<string, FoundSpeaker>(StringComparer.OrdinalIgnoreCase);

        var tasks = candidates.Select(async ip =>
        {
            await sem.WaitAsync();
            try
            {
                var found = await ProbeSpeakerAsync(ip, port);
                if (found is not null)
                    discoveredNow[Key(ip, port)] = found;
            }
            finally { sem.Release(); }
        });
        await Task.WhenAll(tasks);

        lock (_lock)
        {
            // Mark previously known items offline first unless rediscovered
            foreach (var k in _items.Keys.ToList())
            {
                if (!discoveredNow.ContainsKey(k))
                    _items[k] = _items[k] with { Online = false };
            }
            foreach (var kv in discoveredNow)
            {
                if (_items.TryGetValue(kv.Key, out var prev))
                {
                    var name = !string.IsNullOrWhiteSpace(kv.Value.Name) ? kv.Value.Name : prev.Name;
                    var ver = !string.IsNullOrWhiteSpace(kv.Value.Version) ? kv.Value.Version : prev.Version;
                    var mdl = !string.IsNullOrWhiteSpace(kv.Value.Model) ? kv.Value.Model : prev.Model;
                    _items[kv.Key] = kv.Value with { Name = name, Version = ver, Model = mdl };
                }
                else
                {
                    _items[kv.Key] = kv.Value;
                }
            }
        }
        SaveCache();
    }

    private async Task<FoundSpeaker?> ProbeSpeakerAsync(string ip, int port)
    {
        try
        {
            // Fast TCP connect check first (220 ms) to skip dead IPs rapidly
            using var tcp = new TcpClient();
            using var tcpCts = new CancellationTokenSource(220);
            await tcp.ConnectAsync(ip, port, tcpCts.Token);
        }
        catch { return null; }

        try
        {
            using var resp = await _http.GetAsync($"http://{ip}:{port}/api/speaker/house");
            int code = (int)resp.StatusCode;
            var body = await resp.Content.ReadAsStringAsync();
            if (body.Length > 1024) body = body[..1024];

            bool isJarvis =
                (code == 401 && body.Contains("Нужно войти", StringComparison.OrdinalIgnoreCase)) ||
                (code == 428 && body.Contains("setup", StringComparison.OrdinalIgnoreCase)) ||
                (code == 200 && body.Contains("\"name\"", StringComparison.Ordinal) && body.Contains("\"linked\"", StringComparison.Ordinal));
            if (!isJarvis) return null;

            string name = "";
            if (code == 200)
            {
                try
                {
                    if (JsonNode.Parse(body) is JsonObject o)
                        name = (o["name"]?.ToString() ?? "").Trim();
                }
                catch { }
            }

            string version = "";
            try
            {
                using var hResp = await _http.GetAsync($"http://{ip}:{port}/healthz");
                if (hResp.IsSuccessStatusCode)
                {
                    var hBody = await hResp.Content.ReadAsStringAsync();
                    if (JsonNode.Parse(hBody) is JsonObject ho)
                        version = (ho["version"]?.ToString() ?? "").Trim();
                }
            }
            catch { }

            return new FoundSpeaker(ip, port, name, version, "", true, DateTime.UtcNow);
        }
        catch { return null; }
    }
}
