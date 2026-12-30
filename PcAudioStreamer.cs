using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace YajarvisHub;

/// <summary>
/// Live HTTP MP3 streamer PC -> Speaker (exact port of Python `app/pc_stream.py`).
/// Captures audio via `ffmpeg -f dshow` and serves `GET /pc.mp3` on `0.0.0.0:8776`
/// using TcpListener (works without Administrator URLACL permissions!).
/// </summary>
public sealed class PcAudioStreamer : IDisposable
{
    public int Port { get; }
    private readonly object _lock = new();
    private bool _running;
    private string _device = "";
    private string _bitrate = "192k";
    private string _error = "";
    private DateTime _startedAt = DateTime.MinValue;
    private long _bytesSent;
    private Process? _proc;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private readonly List<System.Threading.Channels.Channel<byte[]>> _clients = new();
    private readonly Queue<byte[]> _recent = new();
    private const int MaxRecent = 12;

    public PcAudioStreamer(int port = 8776) => Port = port;

    public static string DetectLanIp()
    {
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Connect("192.168.1.1", 80);
            if (s.LocalEndPoint is IPEndPoint ep)
            {
                var ip = ep.Address.ToString();
                if (!string.IsNullOrEmpty(ip) && !ip.StartsWith("127.")) return ip;
            }
        }
        catch { }
        try
        {
            foreach (var ip in Dns.GetHostAddresses(Dns.GetHostName()))
            {
                if (ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))
                    return ip.ToString();
            }
        }
        catch { }
        return "127.0.0.1";
    }

    public static string? FindFfmpeg()
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "ffmpeg.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }

    public static List<string> ListDshowAudioDevices()
    {
        var devices = new List<string>();
        var ffmpeg = FindFfmpeg();
        if (ffmpeg is null) return devices;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                Arguments = "-hide_banner -f dshow -list_devices true -i dummy",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p is null) return devices;
            var err = p.StandardError.ReadToEnd();
            var outTxt = p.StandardOutput.ReadToEnd();
            p.WaitForExit(6000);
            var combined = string.IsNullOrEmpty(err) ? outTxt : err;
            foreach (var line in combined.Split('\n'))
            {
                if (!line.Contains("(audio)", StringComparison.OrdinalIgnoreCase)) continue;
                var m = Regex.Match(line, "\"([^\"]+)\"");
                if (m.Success)
                {
                    var name = m.Groups[1].Value.Trim();
                    if (!string.IsNullOrEmpty(name) && !devices.Contains(name))
                        devices.Add(name);
                }
            }
        }
        catch { }
        return devices;
    }

    public string StreamUrl => $"http://{DetectLanIp()}:{Port}/pc.mp3";

    public JsonObject Status()
    {
        lock (_lock)
        {
            return new JsonObject
            {
                ["running"] = _running,
                ["url"] = StreamUrl,
                ["port"] = Port,
                ["device"] = _device,
                ["bitrate"] = _bitrate,
                ["clients"] = _clients.Count,
                ["bytes_sent"] = _bytesSent,
                ["uptime_s"] = _running ? (int)(DateTime.UtcNow - _startedAt).TotalSeconds : 0,
                ["ffmpeg_ok"] = FindFfmpeg() is not null,
                ["error"] = _error
            };
        }
    }

    public JsonObject Start(string? device, string? bitrate)
    {
        var ffmpeg = FindFfmpeg();
        if (ffmpeg is null)
        {
            lock (_lock) _error = "ffmpeg не найден в PATH";
            return new JsonObject { ["ok"] = false, ["error"] = "ffmpeg не найден в PATH" };
        }

        var dev = (device ?? "").Trim();
        if (string.IsNullOrEmpty(dev))
        {
            var devs = ListDshowAudioDevices();
            var pref = devs.FirstOrDefault(d =>
                d.Contains("cable", StringComparison.OrdinalIgnoreCase) ||
                d.Contains("personal mix", StringComparison.OrdinalIgnoreCase));
            dev = pref ?? devs.FirstOrDefault() ?? "";
        }
        if (string.IsNullOrEmpty(dev))
        {
            lock (_lock) _error = "Не найдено ни одного аудиоустройства захвата";
            return new JsonObject { ["ok"] = false, ["error"] = "Не найдено ни одного аудиоустройства захвата" };
        }

        Stop();

        var br = bitrate is "128k" or "192k" or "256k" or "320k" ? bitrate : "192k";
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            Arguments = $"-hide_banner -loglevel warning -fflags +nobuffer -f dshow -audio_buffer_size 40 -i \"audio={dev}\" -vn -ac 2 -ar 44100 -c:a libmp3lame -b:a {br} -flush_packets 1 -f mp3 pipe:1",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        Process proc;
        try
        {
            proc = Process.Start(psi) ?? throw new InvalidOperationException("Process.Start returned null");
        }
        catch (Exception ex)
        {
            var msg = $"Не удалось запустить ffmpeg: {ex.Message}";
            lock (_lock) _error = msg;
            return new JsonObject { ["ok"] = false, ["error"] = msg };
        }

        TcpListener listener;
        try
        {
            listener = new TcpListener(IPAddress.Any, Port);
            listener.Start();
        }
        catch (Exception ex)
        {
            try { proc.Kill(true); } catch { }
            var msg = $"Порт {Port} занят: {ex.Message}";
            lock (_lock) _error = msg;
            return new JsonObject { ["ok"] = false, ["error"] = msg };
        }

        var cts = new CancellationTokenSource();
        lock (_lock)
        {
            _proc = proc;
            _listener = listener;
            _cts = cts;
            _running = true;
            _device = dev;
            _bitrate = br;
            _error = "";
            _startedAt = DateTime.UtcNow;
            _bytesSent = 0;
            _recent.Clear();
        }

        _ = Task.Run(() => AcceptLoopAsync(listener, br, cts.Token));
        _ = Task.Run(() => PumpStdoutAsync(proc, cts.Token));
        return new JsonObject { ["ok"] = true, ["status"] = Status() };
    }

    private async Task AcceptLoopAsync(TcpListener listener, string bitrate, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleClientAsync(client, bitrate, ct));
            }
            catch { break; }
        }
    }

    private async Task HandleClientAsync(TcpClient client, string bitrate, CancellationToken ct)
    {
        using var _ = client;
        client.NoDelay = true;
        var ns = client.GetStream();
        try
        {
            var hdrBuf = new byte[4096];
            int n = await ns.ReadAsync(hdrBuf, ct);
            if (n <= 0) return;
            var reqText = Encoding.ASCII.GetString(hdrBuf, 0, n);
            var firstLine = reqText.Split('\n')[0].Trim();
            var parts = firstLine.Split(' ');
            if (parts.Length < 2) return;
            var method = parts[0].ToUpperInvariant();
            var path = parts[1].Split('?')[0];

            if (path == "/health")
            {
                var body = Encoding.UTF8.GetBytes("{\"ok\":true}");
                var resp = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                await ns.WriteAsync(Encoding.ASCII.GetBytes(resp), ct);
                if (method != "HEAD") await ns.WriteAsync(body, ct);
                return;
            }
            if (path != "/pc.mp3")
            {
                await ns.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), ct);
                return;
            }

            var hdr = $"HTTP/1.1 200 OK\r\nContent-Type: audio/mpeg\r\nCache-Control: no-store, no-cache\r\nicy-name: YaJarvis PC Audio\r\nicy-br: {bitrate.TrimEnd('k')}\r\nConnection: close\r\n\r\n";
            await ns.WriteAsync(Encoding.ASCII.GetBytes(hdr), ct);
            if (method == "HEAD") return;

            var ch = System.Threading.Channels.Channel.CreateBounded<byte[]>(
                new System.Threading.Channels.BoundedChannelOptions(64)
                {
                    FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest
                });

            List<byte[]> burst;
            lock (_lock)
            {
                burst = _recent.ToList();
                _clients.Add(ch);
            }
            try
            {
                foreach (var b in burst)
                    await ns.WriteAsync(b, ct);
                await ns.FlushAsync(ct);

                await foreach (var chunk in ch.Reader.ReadAllAsync(ct))
                {
                    if (chunk.Length == 0) break;
                    await ns.WriteAsync(chunk, ct);
                }
            }
            finally
            {
                lock (_lock) _clients.Remove(ch);
            }
        }
        catch { }
    }

    private async Task PumpStdoutAsync(Process proc, CancellationToken ct)
    {
        var buf = new byte[4096];
        try
        {
            var stream = proc.StandardOutput.BaseStream;
            while (!ct.IsCancellationRequested)
            {
                int n = await stream.ReadAsync(buf, ct);
                if (n <= 0)
                {
                    if (proc.HasExited)
                    {
                        var errTxt = "";
                        try { errTxt = (await proc.StandardError.ReadToEndAsync()).Trim(); } catch { }
                        if (errTxt.Length > 240) errTxt = errTxt[^240..];
                        lock (_lock)
                        {
                            if (_running) _error = string.IsNullOrEmpty(errTxt) ? "Поток ffmpeg завершился" : errTxt;
                        }
                    }
                    break;
                }
                var chunk = new byte[n];
                Buffer.BlockCopy(buf, 0, chunk, 0, n);
                List<System.Threading.Channels.Channel<byte[]>> clients;
                lock (_lock)
                {
                    _bytesSent += n;
                    _recent.Enqueue(chunk);
                    while (_recent.Count > MaxRecent) _recent.Dequeue();
                    clients = _clients.ToList();
                }
                foreach (var ch in clients) ch.Writer.TryWrite(chunk);
            }
        }
        catch { }
        finally
        {
            List<System.Threading.Channels.Channel<byte[]>> clients;
            lock (_lock)
            {
                if (_proc == proc) _running = false;
                clients = _clients.ToList();
                _clients.Clear();
            }
            foreach (var ch in clients) ch.Writer.TryComplete();
        }
    }

    public JsonObject Stop()
    {
        Process? proc;
        TcpListener? listener;
        CancellationTokenSource? cts;
        List<System.Threading.Channels.Channel<byte[]>> clients;
        lock (_lock)
        {
            _running = false;
            proc = _proc; _proc = null;
            listener = _listener; _listener = null;
            cts = _cts; _cts = null;
            clients = _clients.ToList();
            _clients.Clear();
            _recent.Clear();
        }
        try { cts?.Cancel(); } catch { }
        foreach (var ch in clients) ch.Writer.TryComplete();
        try { listener?.Stop(); } catch { }
        if (proc is not null)
        {
            try { if (!proc.HasExited) proc.Kill(true); proc.WaitForExit(1500); } catch { }
            try { proc.Dispose(); } catch { }
        }
        cts?.Dispose();
        return new JsonObject { ["ok"] = true, ["status"] = Status() };
    }

    public void Dispose() => Stop();
}
