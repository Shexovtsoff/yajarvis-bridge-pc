using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace YajarvisHub;

public sealed class SpeakerApiClient
{
    private readonly ConfigStore _config;
    private CookieContainer _cookies = new();
    private HttpClient _client;
    private bool _loggedIn;
    private string _lastBase = "";
    private string _lastError = "";
    private DateTime _lastLoginAttempt = DateTime.MinValue;

    public SpeakerApiClient(ConfigStore config)
    {
        _config = config;
        _client = BuildClient(_cookies);
    }

    private static HttpClient BuildClient(CookieContainer jar) => new(new HttpClientHandler
    {
        CookieContainer = jar,
        UseCookies = true
    })
    {
        Timeout = TimeSpan.FromSeconds(12)
    };

    private (string baseUrl, int port) GetBase()
    {
        var conn = _config.Get()["connection"]!;
        var host = (conn["host"]?.ToString() ?? "").Trim();
        var port = conn["panel_port"]?.GetValue<int>() ?? 8080;
        return (string.IsNullOrEmpty(host) ? "" : $"http://{host}:{port}", port);
    }

    public JsonObject Status()
    {
        var (b, port) = GetBase();
        var hasPw = !string.IsNullOrEmpty(_config.Get()["connection"]?["panel_password"]?.ToString());
        return new JsonObject
        {
            ["base_url"] = b,
            ["panel_port"] = port,
            ["authenticated"] = _loggedIn,
            ["has_password"] = hasPw,
            ["error"] = _lastError
        };
    }

    public void Logout()
    {
        _cookies = new CookieContainer();
        _client = BuildClient(_cookies);
        _loggedIn = false;
        _lastError = "";
        _config.Update(new JsonObject
        {
            ["connection"] = new JsonObject { ["panel_password"] = "", ["clear_panel_password"] = true }
        });
    }

    public async Task<(JsonObject body, int status)> LoginAsync(string? password, string? host, int? panelPort)
    {
        var patch = new JsonObject();
        if (!string.IsNullOrWhiteSpace(host)) patch["host"] = host.Trim();
        if (panelPort is not null) patch["panel_port"] = panelPort.Value;
        if (!string.IsNullOrEmpty(password)) patch["panel_password"] = password;
        if (patch.Count > 0) _config.Update(new JsonObject { ["connection"] = patch });

        var (baseUrl, _) = GetBase();
        if (string.IsNullOrEmpty(baseUrl))
            return (new JsonObject { ["ok"] = false, ["error"] = "Не указан IP колонки" }, 502);

        var pw = _config.Get()["connection"]?["panel_password"]?.ToString() ?? "";
        _lastLoginAttempt = DateTime.UtcNow;
        _lastBase = baseUrl;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/login");
            req.Headers.Add("X-Jarvis", "1");
            req.Content = new StringContent(new JsonObject { ["password"] = pw }.ToJsonString(), Encoding.UTF8, "application/json");
            using var resp = await _client.SendAsync(req);
            if (resp.StatusCode == HttpStatusCode.OK)
            {
                _loggedIn = true;
                _lastError = "";
                return (new JsonObject { ["ok"] = true, ["status"] = Status() }, 200);
            }
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                _loggedIn = false;
                _lastError = "Неверный пароль веб-панели колонки";
                return (new JsonObject { ["ok"] = false, ["error"] = _lastError, ["auth_error"] = true }, 401);
            }
            _loggedIn = false;
            _lastError = $"Ошибка входа (HTTP {(int)resp.StatusCode})";
            return (new JsonObject { ["ok"] = false, ["error"] = _lastError }, 502);
        }
        catch (Exception ex)
        {
            _loggedIn = false;
            _lastError = $"Колонка {baseUrl} недоступна: {ex.Message}";
            return (new JsonObject { ["ok"] = false, ["error"] = _lastError }, 502);
        }
    }

    public async Task<JsonObject> RequestAsync(HttpMethod method, string path, JsonObject? jsonBody = null, bool retryAuth = true)
    {
        var (baseUrl, _) = GetBase();
        if (string.IsNullOrEmpty(baseUrl))
            return new JsonObject { ["ok"] = false, ["error"] = "Не указан IP колонки", ["auth_required"] = true };

        if (baseUrl != _lastBase)
        {
            _cookies = new CookieContainer();
            _client = BuildClient(_cookies);
            _loggedIn = false;
            _lastBase = baseUrl;
        }

        if (!_loggedIn && retryAuth && (DateTime.UtcNow - _lastLoginAttempt).TotalSeconds > 2)
        {
            var pw = _config.Get()["connection"]?["panel_password"]?.ToString() ?? "";
            if (!string.IsNullOrEmpty(pw))
            {
                var (lr, code) = await LoginAsync(null, null, null);
                if (code == 401)
                    return new JsonObject { ["ok"] = false, ["error"] = lr["error"]?.ToString(), ["auth_required"] = true };
            }
        }

        try
        {
            using var req = new HttpRequestMessage(method, $"{baseUrl}{path}");
            req.Headers.Add("X-Jarvis", "1");
            if (jsonBody is not null)
                req.Content = new StringContent(jsonBody.ToJsonString(), Encoding.UTF8, "application/json");
            using var resp = await _client.SendAsync(req);
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                _loggedIn = false;
                if (retryAuth && !string.IsNullOrEmpty(_config.Get()["connection"]?["panel_password"]?.ToString()))
                {
                    var (lr, _) = await LoginAsync(null, null, null);
                    if (lr["ok"]?.GetValue<bool>() == true)
                        return await RequestAsync(method, path, jsonBody, false);
                }
                _lastError = "Требуется вход в панель колонки (:8080)";
                return new JsonObject { ["ok"] = false, ["error"] = _lastError, ["auth_required"] = true };
            }
            var text = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
            {
                _lastError = $"HTTP {(int)resp.StatusCode}";
                return new JsonObject { ["ok"] = false, ["error"] = _lastError, ["status_code"] = (int)resp.StatusCode };
            }
            _loggedIn = true;
            _lastError = "";
            JsonNode? data = null;
            try { data = JsonNode.Parse(text); } catch { }
            return new JsonObject { ["ok"] = true, ["data"] = data ?? new JsonObject() };
        }
        catch (Exception ex)
        {
            _lastError = $"Нет связи с {baseUrl}: {ex.Message}";
            return new JsonObject { ["ok"] = false, ["error"] = _lastError };
        }
    }

    public Task<JsonObject> GetMusicAsync() => RequestAsync(HttpMethod.Get, "/api/music");
    public Task<JsonObject> MusicActionAsync(JsonObject body) => RequestAsync(HttpMethod.Post, "/api/music", body);

    public Task<JsonObject> SearchAsync(string q, string source, string type, string sort)
    {
        var qs = $"?q={Uri.EscapeDataString(q.Trim())}&sort={Uri.EscapeDataString(sort)}";
        if (!string.IsNullOrEmpty(source)) qs += $"&source={Uri.EscapeDataString(source)}";
        if (!string.IsNullOrEmpty(type)) qs += $"&type={Uri.EscapeDataString(type)}";
        return RequestAsync(HttpMethod.Get, "/api/music/search" + qs);
    }

    public Task<JsonObject> LibraryAsync(string source, bool refresh)
    {
        if (string.IsNullOrEmpty(source) || source == "youtube")
            return RequestAsync(HttpMethod.Get, $"/api/youtube/library?offset=0&limit=50{(refresh ? "&refresh=1" : "")}");
        return RequestAsync(HttpMethod.Get, $"/api/music/library?source={Uri.EscapeDataString(source)}{(refresh ? "&refresh=1" : "")}");
    }

    public Task<JsonObject> PlaylistItemsAsync(string playlistId, string source, bool refresh)
    {
        var clean = playlistId.Trim();
        if (string.IsNullOrEmpty(source) || source == "youtube")
        {
            if (clean.StartsWith("VL") && clean.Length > 4) clean = clean[2..];
            return RequestAsync(HttpMethod.Get, $"/api/youtube/playlist/{Uri.EscapeDataString(clean)}?offset=0&limit=100{(refresh ? "&refresh=1" : "")}");
        }
        return RequestAsync(HttpMethod.Get, $"/api/music/playlist/{Uri.EscapeDataString(clean)}?source={Uri.EscapeDataString(source)}{(refresh ? "&refresh=1" : "")}");
    }

    public Task<JsonObject> SetLikeAsync(string source, string id, bool liked, string title, string author)
    {
        if (string.IsNullOrEmpty(source) || source == "youtube")
            return RequestAsync(HttpMethod.Post, "/api/youtube/like", new JsonObject
            {
                ["id"] = id, ["liked"] = liked, ["title"] = title, ["author"] = author
            });
        return MusicActionAsync(new JsonObject
        {
            ["action"] = liked ? "like" : "unlike", ["source"] = source,
            ["id"] = id, ["title"] = title, ["author"] = author
        });
    }

    public async Task<JsonObject> GetSpeakerVolumeAsync()
    {
        var res = await RequestAsync(HttpMethod.Get, "/api/journal");
        if (res["ok"]?.GetValue<bool>() != true) return res;
        var d = res["data"];
        var vol = JsonUtil.AsDouble(d?["volume"], -1);
        var pct = JsonUtil.AsDouble(d?["volume_pct"], -1);
        if (pct < 0 && vol >= 0) pct = Math.Round(vol * 10);
        return new JsonObject { ["ok"] = true, ["volume"] = vol, ["percent"] = pct >= 0 ? (int)pct : null };
    }

    public Task<JsonObject> SetSpeakerVolumeAsync(int percent)
    {
        int snapped = (int)Math.Round(Math.Clamp(percent, 0, 100) / 10.0) * 10;
        return RequestAsync(HttpMethod.Post, "/api/speaker/volume", new JsonObject { ["percent"] = snapped });
    }
}
