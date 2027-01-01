using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using NAudio.CoreAudioApi;
using NAudio.MediaFoundation;
using NAudio.Wave;

namespace YajarvisHub;

/// <summary>
/// Нативный захват системного звука Windows (WASAPI Loopback) или входа (WASAPI Capture)
/// с передискретизацией в стерео 48 кГц s16le (чанки 20 мс = 3840 байт) для передачи
/// по существующему WebSocket `audio-bridge` (`KIND_MEDIA_IN = 0x11`).
/// </summary>
public sealed class PcAudioStreamer : IDisposable
{
    public const int OutRate = 48000;
    public const int OutChannels = 2;
    public const int FrameSamples = 960; // 20 мс @ 48 кГц
    public const int FrameBytes = FrameSamples * OutChannels * 2; // 3840 байт

    private static readonly byte[] SilenceFrame = new byte[FrameBytes];

    private readonly Action<byte[]> _onPcm48k;
    private readonly Action<string, string> _log;
    private readonly object _lock = new();

    private bool _running;
    private string _deviceId = "loopback:default";
    private string _deviceName = "Системный звук (по умолчанию)";
    private string _error = "";
    private DateTime _startedAt = DateTime.MinValue;
    private long _lastDataTicks;
    private long _framesSent;
    private long _bytesSent;
    private float _txLevel;

    private IWaveIn? _capture;
    private MMDevice? _mmDevice;
    private CancellationTokenSource? _keepaliveCts;

    // Состояние конвертера / ресэмплера (используется строго под _lock)
    private int _srcRate = OutRate;
    private int _srcChannels = OutChannels;
    private int _srcBits = 32;
    private bool _srcIsFloat = true;
    private readonly List<float> _inL = new(4096);
    private readonly List<float> _inR = new(4096);
    private double _srcPos;
    private float _lastL;
    private float _lastR;
    private bool _havePrev;
    private readonly byte[] _outBuf = new byte[FrameBytes];
    private int _outPos;

    public PcAudioStreamer(Action<byte[]> onPcm48k, Action<string, string> log)
    {
        _onPcm48k = onPcm48k;
        _log = log;
    }

    public bool IsRunning
    {
        get { lock (_lock) return _running; }
    }

    public string DeviceName
    {
        get { lock (_lock) return _deviceName; }
    }

    public float TxLevel
    {
        get { lock (_lock) return _txLevel; }
    }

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

    public static JsonArray ListDevices()
    {
        var arr = new JsonArray
        {
            new JsonObject
            {
                ["id"] = "loopback:default",
                ["name"] = "Системный звук (по умолчанию)",
                ["kind"] = "loopback",
                ["default"] = true
            }
        };
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (dev)
                {
                    arr.Add(new JsonObject
                    {
                        ["id"] = $"loopback:{dev.ID}",
                        ["name"] = $"Вывод: {dev.FriendlyName}",
                        ["kind"] = "loopback",
                        ["default"] = false
                    });
                }
            }
            foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using (dev)
                {
                    arr.Add(new JsonObject
                    {
                        ["id"] = $"capture:{dev.ID}",
                        ["name"] = $"Вход: {dev.FriendlyName}",
                        ["kind"] = "capture",
                        ["default"] = false
                    });
                }
            }
        }
        catch { }
        return arr;
    }

    public JsonObject Status()
    {
        lock (_lock)
        {
            return new JsonObject
            {
                ["running"] = _running,
                ["device"] = _deviceId,
                ["device_name"] = _deviceName,
                ["format"] = "48 кГц · стерео PCM",
                ["frames_sent"] = _framesSent,
                ["bytes_sent"] = _bytesSent,
                ["uptime_s"] = _running ? (int)(DateTime.UtcNow - _startedAt).TotalSeconds : 0,
                ["level"] = Math.Round(_running ? _txLevel : 0f, 3),
                ["error"] = _error
            };
        }
    }

    public JsonObject Start(string? deviceId)
    {
        Stop();

        var want = string.IsNullOrWhiteSpace(deviceId) ? "loopback:default" : deviceId.Trim();
        MMDevice? mm = null;
        IWaveIn? cap = null;
        string friendly = "Системный звук (по умолчанию)";

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            if (want == "loopback:default")
            {
                mm = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                friendly = $"Системный звук ({mm.FriendlyName})";
                cap = new WasapiLoopbackCapture(mm);
            }
            else if (want.StartsWith("loopback:", StringComparison.OrdinalIgnoreCase))
            {
                var id = want["loopback:".Length..];
                mm = enumerator.GetDevice(id);
                friendly = mm.FriendlyName;
                cap = new WasapiLoopbackCapture(mm);
            }
            else if (want.StartsWith("capture:", StringComparison.OrdinalIgnoreCase))
            {
                var id = want["capture:".Length..];
                mm = enumerator.GetDevice(id);
                friendly = mm.FriendlyName;
                cap = new WasapiCapture(mm);
            }
            else
            {
                mm = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                friendly = $"Системный звук ({mm.FriendlyName})";
                want = "loopback:default";
                cap = new WasapiLoopbackCapture(mm);
            }

            var wf = cap.WaveFormat;
            bool isFloat = IsFloatFormat(wf);
            int bits = wf.BitsPerSample;
            if ((!isFloat && bits is not (16 or 24 or 32)) || (isFloat && bits != 32))
            {
                throw new NotSupportedException($"Неподдерживаемый формат WASAPI: {wf.Encoding}, {bits} бит, {wf.SampleRate} Гц");
            }

            var cts = new CancellationTokenSource();
            lock (_lock)
            {
                _mmDevice = mm;
                _capture = cap;
                _keepaliveCts = cts;
                _deviceId = want;
                _deviceName = friendly;
                _srcRate = wf.SampleRate;
                _srcChannels = Math.Max(1, wf.Channels);
                _srcBits = bits;
                _srcIsFloat = isFloat;
                _inL.Clear();
                _inR.Clear();
                _srcPos = 0;
                _lastL = 0;
                _lastR = 0;
                _havePrev = false;
                _outPos = 0;
                _framesSent = 0;
                _bytesSent = 0;
                _txLevel = 0;
                _error = "";
                _startedAt = DateTime.UtcNow;
                _lastDataTicks = Environment.TickCount64;
                _running = true;
            }

            cap.DataAvailable += OnDataAvailable;
            cap.RecordingStopped += OnRecordingStopped;
            cap.StartRecording();
            _ = Task.Run(() => KeepaliveLoopAsync(cts.Token));
            _log("info", $"Захват звука ПК запущен: {friendly} ({wf.SampleRate} Гц/{wf.Channels} кан. → 48 кГц стерео PCM)");
            return new JsonObject { ["ok"] = true, ["status"] = Status() };
        }
        catch (Exception ex)
        {
            try { cap?.Dispose(); } catch { }
            try { mm?.Dispose(); } catch { }
            var msg = $"Не удалось запустить захват звука: {ex.Message}";
            lock (_lock)
            {
                _running = false;
                _error = msg;
                _capture = null;
                _mmDevice = null;
            }
            _log("err", msg);
            return new JsonObject { ["ok"] = false, ["error"] = msg };
        }
    }

    private static readonly Guid SubTypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid SubTypePcm = new("00000001-0000-0010-8000-00aa00389b71");

    private static bool IsFloatFormat(WaveFormat wf)
    {
        if (wf.Encoding == WaveFormatEncoding.IeeeFloat) return true;
        if (wf is WaveFormatExtensible ext)
        {
            if (ext.SubFormat == SubTypeIeeeFloat) return true;
            if (ext.SubFormat == SubTypePcm) return false;
        }
        return false;
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is not null)
        {
            var msg = $"Захват звука остановлен: {e.Exception.Message}";
            lock (_lock)
            {
                if (_capture == sender)
                {
                    _error = msg;
                    _running = false;
                }
            }
            _log("warn", msg);
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0) return;

        List<byte[]>? ready = null;
        lock (_lock)
        {
            if (!_running || _capture != sender) return;
            _lastDataTicks = Environment.TickCount64;

            int bytesPerSample = _srcBits / 8;
            int blockAlign = _srcChannels * bytesPerSample;
            if (blockAlign <= 0) return;
            int frames = e.BytesRecorded / blockAlign;
            if (frames <= 0) return;

            var buf = e.Buffer;
            _inL.Clear();
            _inR.Clear();
            for (int i = 0; i < frames; i++)
            {
                int off = i * blockAlign;
                float l = ReadSample(buf, off, _srcBits, _srcIsFloat);
                float r = _srcChannels >= 2 ? ReadSample(buf, off + bytesPerSample, _srcBits, _srcIsFloat) : l;
                _inL.Add(l);
                _inR.Add(r);
            }

            if (_srcRate == OutRate)
            {
                for (int i = 0; i < frames; i++)
                {
                    WriteStereoSample(_inL[i], _inR[i], ref ready);
                }
                _srcPos = 0;
                _havePrev = false;
            }
            else
            {
                double step = _srcRate / (double)OutRate;
                double cursor = _srcPos;
                while ((int)cursor < frames)
                {
                    int i0 = (int)cursor;
                    float frac = (float)(cursor - i0);
                    float l, r;
                    if (i0 == 0 && _havePrev)
                    {
                        l = _lastL + (_inL[0] - _lastL) * frac;
                        r = _lastR + (_inR[0] - _lastR) * frac;
                    }
                    else if (i0 + 1 < frames)
                    {
                        l = _inL[i0] + (_inL[i0 + 1] - _inL[i0]) * frac;
                        r = _inR[i0] + (_inR[i0 + 1] - _inR[i0]) * frac;
                    }
                    else
                    {
                        l = _inL[i0];
                        r = _inR[i0];
                    }
                    WriteStereoSample(l, r, ref ready);
                    cursor += step;
                }
                _srcPos = cursor - frames;
                _lastL = _inL[frames - 1];
                _lastR = _inR[frames - 1];
                _havePrev = true;
            }
        }

        if (ready is not null)
        {
            foreach (var chunk in ready)
                _onPcm48k(chunk);
        }
    }

    private void WriteStereoSample(float l, float r, ref List<byte[]>? ready)
    {
        short sl = (short)Math.Clamp((int)MathF.Round(l * 32767f), short.MinValue, short.MaxValue);
        short sr = (short)Math.Clamp((int)MathF.Round(r * 32767f), short.MinValue, short.MaxValue);
        _outBuf[_outPos++] = (byte)(sl & 0xFF);
        _outBuf[_outPos++] = (byte)((sl >> 8) & 0xFF);
        _outBuf[_outPos++] = (byte)(sr & 0xFF);
        _outBuf[_outPos++] = (byte)((sr >> 8) & 0xFF);
        if (_outPos >= FrameBytes)
        {
            var chunk = new byte[FrameBytes];
            Buffer.BlockCopy(_outBuf, 0, chunk, 0, FrameBytes);
            _outPos = 0;

            double sq = 0;
            for (int i = 0; i < FrameBytes; i += 2)
            {
                short s = (short)(chunk[i] | (chunk[i + 1] << 8));
                double n = s / 32768.0;
                sq += n * n;
            }
            _txLevel = Math.Clamp((float)Math.Sqrt(sq / (FrameSamples * 2)) * 2.8f, 0f, 1f);
            _framesSent++;
            _bytesSent += FrameBytes;
            (ready ??= new List<byte[]>(4)).Add(chunk);
        }
    }

    private static float ReadSample(byte[] buf, int off, int bits, bool isFloat)
    {
        if (isFloat && bits == 32)
            return Math.Clamp(BitConverter.ToSingle(buf, off), -1f, 1f);
        if (bits == 16)
            return BitConverter.ToInt16(buf, off) / 32768f;
        if (bits == 24)
        {
            int v = buf[off] | (buf[off + 1] << 8) | ((sbyte)buf[off + 2] << 16);
            return v / 8388608f;
        }
        if (bits == 32)
            return BitConverter.ToInt32(buf, off) / 2147483648f;
        return 0f;
    }

    private async Task KeepaliveLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                bool emitSilence = false;
                lock (_lock)
                {
                    if (!_running) break;
                    // WASAPI Loopback перестаёт слать данные на паузе: отправляем тихий 20-мс кадр,
                    // чтобы ALSA / мультирум на колонке не обрывался.
                    if (Environment.TickCount64 - _lastDataTicks > 80)
                    {
                        _txLevel *= 0.6f;
                        _framesSent++;
                        _bytesSent += FrameBytes;
                        emitSilence = true;
                    }
                }
                if (emitSilence)
                    _onPcm48k(SilenceFrame);
            }
        }
        catch (OperationCanceledException) { }
    }

    public JsonObject Stop()
    {
        IWaveIn? cap;
        MMDevice? mm;
        CancellationTokenSource? cts;
        lock (_lock)
        {
            _running = false;
            _txLevel = 0;
            cap = _capture; _capture = null;
            mm = _mmDevice; _mmDevice = null;
            cts = _keepaliveCts; _keepaliveCts = null;
        }
        try { cts?.Cancel(); } catch { }
        if (cap is not null)
        {
            try
            {
                cap.DataAvailable -= OnDataAvailable;
                cap.RecordingStopped -= OnRecordingStopped;
                cap.StopRecording();
            }
            catch { }
            try { cap.Dispose(); } catch { }
        }
        try { mm?.Dispose(); } catch { }
        try { cts?.Dispose(); } catch { }
        return new JsonObject { ["ok"] = true, ["status"] = Status() };
    }

    public void Dispose() => Stop();
}
