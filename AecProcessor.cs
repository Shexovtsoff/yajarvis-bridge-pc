using SoundFlow.Extensions.WebRtc.Apm;

namespace YajarvisHub;

/// <summary>
/// Full native WebRTC Audio Processing Module (AEC3 + NS + AGC + HPF) via `webrtc-apm.dll`
/// (`SoundFlow.Extensions.WebRtc.Apm`), with clean NLMS fallback if the native library is unavailable.
/// Operates at 16 kHz mono in exact 10 ms (160-sample) frames.
/// </summary>
public sealed class AecProcessor : IDisposable
{
    private const int Frame10Ms = 160; // 10 ms @ 16 kHz
    private const int SampleRate = 16000;

    // Fallback NLMS constants
    private const int Taps = 256;
    private const float Mu = 0.25f;
    private const float Eps = 1e-4f;

    private readonly object _lock = new();
    private AudioProcessingModule? _apm;
    private StreamConfig? _streamCfg;
    private readonly float[][] _revIn = { new float[Frame10Ms] };
    private readonly float[][] _capIn = { new float[Frame10Ms] };
    private readonly float[][] _capOut = { new float[Frame10Ms] };
    private readonly List<float> _farBuf = new(1024);

    // Fallback NLMS state
    private readonly float[] _w = new float[Taps];
    private readonly float[] _xHist = new float[Taps];
    private int _xPos;
    private readonly Queue<float> _farQ = new();
    private int _delaySamples = 800;
    private float _noiseRms = 0.004f;
    private float _agcGain = 2.0f;

    public bool IsWebRtc { get; private set; }
    public string EngineName => IsWebRtc ? "webrtc-apm" : "nlms";
    public string? LoadError { get; private set; }
    public bool AecEnabled { get; private set; } = true;
    public bool NsEnabled { get; private set; } = true;
    public bool AgcEnabled { get; private set; } = true;
    public int StreamDelayMs { get; private set; } = 50;

    public AecProcessor()
    {
        try
        {
            _streamCfg = new StreamConfig(SampleRate, 1);
            _apm = new AudioProcessingModule();
            ApplyApmConfigLocked();
            _apm.Initialize();
            _apm.SetStreamDelayMs(StreamDelayMs);
            IsWebRtc = true;
        }
        catch (Exception ex)
        {
            LoadError = ex.Message;
            IsWebRtc = false;
            try { _apm?.Dispose(); } catch { }
            try { _streamCfg?.Dispose(); } catch { }
            _apm = null;
            _streamCfg = null;
        }
    }

    private void ApplyApmConfigLocked()
    {
        if (_apm is null) return;
        using var cfg = new ApmConfig();
        cfg.SetEchoCanceller(AecEnabled, mobileMode: false);
        cfg.SetNoiseSuppression(NsEnabled, NoiseSuppressionLevel.High);
        cfg.SetGainController1(AgcEnabled, GainControlMode.AdaptiveDigital, targetLevelDbfs: 3, compressionGainDb: 9, enableLimiter: true);
        cfg.SetHighPassFilter(AecEnabled || NsEnabled);
        cfg.SetPipeline(SampleRate, multiChannelRender: false, multiChannelCapture: false, DownmixMethod.AverageChannels);
        _apm.ApplyConfig(cfg);
    }

    public void Configure(bool aec, bool ns, bool agc, int delayMs)
    {
        lock (_lock)
        {
            bool changed = aec != AecEnabled || ns != NsEnabled || agc != AgcEnabled;
            AecEnabled = aec;
            NsEnabled = ns;
            AgcEnabled = agc;
            StreamDelayMs = Math.Clamp(delayMs, 0, 300);
            _delaySamples = StreamDelayMs * 16;

            if (IsWebRtc && _apm is not null)
            {
                try
                {
                    if (changed) ApplyApmConfigLocked();
                    _apm.SetStreamDelayMs(StreamDelayMs);
                }
                catch { }
            }
        }
    }

    public void FeedFarEnd(ReadOnlySpan<float> mono16k)
    {
        lock (_lock)
        {
            if (IsWebRtc && _apm is not null && _streamCfg is not null)
            {
                for (int i = 0; i < mono16k.Length; i++) _farBuf.Add(mono16k[i]);
                int off = 0;
                while (_farBuf.Count - off >= Frame10Ms)
                {
                    for (int i = 0; i < Frame10Ms; i++) _revIn[0][i] = _farBuf[off + i];
                    try { _apm.AnalyzeReverseStream(_revIn, _streamCfg); } catch { }
                    off += Frame10Ms;
                }
                if (off > 0) _farBuf.RemoveRange(0, off);
                if (_farBuf.Count > 3200) _farBuf.RemoveRange(0, _farBuf.Count - 1600);
                return;
            }

            for (int i = 0; i < mono16k.Length; i++) _farQ.Enqueue(mono16k[i]);
            int maxLen = _delaySamples + 4000;
            while (_farQ.Count > maxLen) _farQ.Dequeue();
        }
    }

    public void ProcessFrame(short[] frame)
    {
        lock (_lock)
        {
            if (!AecEnabled && !NsEnabled && !AgcEnabled) return;

            if (IsWebRtc && _apm is not null && _streamCfg is not null)
            {
                int off = 0;
                while (frame.Length - off >= Frame10Ms)
                {
                    for (int i = 0; i < Frame10Ms; i++) _capIn[0][i] = frame[off + i] / 32768f;
                    try
                    {
                        _apm.SetStreamDelayMs(StreamDelayMs);
                        var err = _apm.ProcessStream(_capIn, _streamCfg, _streamCfg, _capOut);
                        if (err == ApmError.NoError)
                        {
                            for (int i = 0; i < Frame10Ms; i++)
                                frame[off + i] = (short)Math.Clamp(_capOut[0][i] * 32767f, -32768f, 32767f);
                        }
                    }
                    catch { }
                    off += Frame10Ms;
                }
                return;
            }

            // Fallback pure-C# NLMS + stationary NS + AGC
            double inPow = 0.0;
            var tmp = new float[frame.Length];
            for (int i = 0; i < frame.Length; i++)
            {
                float d = frame[i] / 32768f;
                float r = _farQ.Count > _delaySamples ? _farQ.Dequeue() : 0f;
                if (AecEnabled)
                {
                    _xHist[_xPos] = r;
                    float y = 0f, norm = Eps;
                    for (int k = 0; k < Taps; k++)
                    {
                        float xk = _xHist[(_xPos - k + Taps) % Taps];
                        y += _w[k] * xk;
                        norm += xk * xk;
                    }
                    float err = d - y;
                    if (Math.Abs(r) > 0.002f || norm > 0.001f)
                    {
                        float step = Mu * err / norm;
                        for (int k = 0; k < Taps; k++)
                        {
                            int idx = (_xPos - k + Taps) % Taps;
                            _w[k] += step * _xHist[idx];
                        }
                    }
                    _xPos = (_xPos + 1) % Taps;
                    d = err;
                }
                tmp[i] = d;
                inPow += d * d;
            }
            float rms = (float)Math.Sqrt(inPow / Math.Max(1, frame.Length));
            float nsGain = 1.0f;
            if (NsEnabled)
            {
                if (rms < _noiseRms) _noiseRms = _noiseRms * 0.85f + rms * 0.15f;
                else _noiseRms = _noiseRms * 0.996f + Math.Min(rms, _noiseRms * 3f + 0.001f) * 0.004f;
                if (rms < _noiseRms * 2.2f)
                    nsGain = Math.Clamp(rms / Math.Max(1e-5f, _noiseRms * 2.2f), 0.18f, 1.0f);
            }
            if (AgcEnabled && rms > 0.006f && rms > _noiseRms * 2.5f)
            {
                float want = Math.Clamp(0.16f / rms, 0.7f, 6.0f);
                _agcGain += (want - _agcGain) * (want < _agcGain ? 0.2f : 0.015f);
            }
            float totalGain = nsGain * (AgcEnabled ? _agcGain : 1.0f);
            for (int i = 0; i < frame.Length; i++)
            {
                float s = tmp[i] * totalGain;
                if (s > 0.85f) s = 0.85f + 0.15f * MathF.Tanh((s - 0.85f) / 0.15f);
                else if (s < -0.85f) s = -0.85f - 0.15f * MathF.Tanh((-s - 0.85f) / 0.15f);
                frame[i] = (short)Math.Clamp(s * 32767f, -32768f, 32767f);
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            try { _apm?.Dispose(); } catch { }
            try { _streamCfg?.Dispose(); } catch { }
            _apm = null;
            _streamCfg = null;
        }
    }
}
