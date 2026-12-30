using System.Text.Json.Nodes;
using NAudio.Wave;

namespace YajarvisHub;

public sealed class AudioEngine : IDisposable
{
    public const int OutRate = 48000;
    public const int MicRate = 16000;
    public const int MicChunkSamples = 320; // 20 ms

    private readonly ConfigStore _config;
    private readonly Action<byte[]> _onMicPcm;
    private readonly Action<float> _onWake;
    private readonly Action<string, string> _log;

    private readonly object _mixLock = new();
    private readonly Queue<float> _voiceL = new(), _voiceR = new();
    private readonly Queue<float> _cueL = new(), _cueR = new();
    private readonly Queue<float> _musicL = new(), _musicR = new();
    private readonly Queue<float> _chimeL = new(), _chimeR = new();
    private float _renderAcc;
    private int _renderCnt;
    private float _renderPhase;
    private readonly List<float> _renderBatch = new(256);

    private readonly AecProcessor _aec = new();
    private readonly object _wwLock = new();
    private IWakeDetector? _wake;
    private SileroVad? _silero;
    private string _curWwEngine = "";
    private string _curVadEngine = "";
    private readonly Queue<short> _preRoll = new();
    private DateTime _lastWakeAt = DateTime.MinValue;
    private DateTime _wakeSuppressUntil = DateTime.MinValue;
    private DateTime _lastTuneAt = DateTime.MinValue;
    private volatile bool _clearMicBuf;

    private IWavePlayer? _outPlayer;
    private WaveInEvent? _micIn;
    private readonly List<short> _micBuf = new();

    private volatile bool _ducking;
    private float _duckGain = 1.0f;
    private volatile bool _micStreaming;
    private volatile bool _inDialog;
    private volatile bool _musicPlaying;
    private DateTime _lastMusicPush = DateTime.MinValue;
    private DateTime _gateUntil = DateTime.MinValue;

    public float RxLevel { get; private set; }
    public float MicLevel { get; private set; }
    public float VadProb { get; private set; }
    public float WakeProb { get; private set; }
    public float WakeThreshold { get; private set; } = 0.5f;
    public bool SpeechActive { get; private set; }
    public bool GateOpen { get; private set; }
    public bool MusicReceiving => (DateTime.UtcNow - _lastMusicPush).TotalMilliseconds < 600;
    public bool AecAvailable => true;
    public bool AecActive => _aec.AecEnabled;
    public bool NsActive => _aec.NsEnabled;
    public bool AgcActive => _aec.AgcEnabled;
    public string AecEngineName => _aec.EngineName;
    public string VadEngineName { get; private set; } = "rms";
    public string WakeEngineName { get; private set; } = "loading";
    public string? LastWakeEvent { get; private set; }

    private int? _curOutIdx = -99;
    private int? _curInIdx = -99;

    public AudioEngine(ConfigStore config, Action<byte[]> onMicPcm, Action<float> onWake, Action<string, string> log)
    {
        _config = config;
        _onMicPcm = onMicPcm;
        _onWake = onWake;
        _log = log;
    }

    public static JsonObject ListDevices()
    {
        var inputs = new JsonArray();
        var outputs = new JsonArray();
        try
        {
            for (int i = 0; i < WaveInEvent.DeviceCount; i++)
            {
                var caps = WaveInEvent.GetCapabilities(i);
                inputs.Add(new JsonObject
                {
                    ["id"] = i, ["name"] = caps.ProductName, ["hostapi"] = "WinMM/WASAPI",
                    ["sample_rate"] = 48000, ["channels"] = caps.Channels, ["default"] = i == 0
                });
            }
        }
        catch { }
        try
        {
            for (int i = 0; i < WaveOut.DeviceCount; i++)
            {
                var caps = WaveOut.GetCapabilities(i);
                outputs.Add(new JsonObject
                {
                    ["id"] = i, ["name"] = caps.ProductName, ["hostapi"] = "WinMM/WASAPI",
                    ["sample_rate"] = 48000, ["channels"] = caps.Channels, ["default"] = i == 0
                });
            }
        }
        catch { }
        return new JsonObject { ["inputs"] = inputs, ["outputs"] = outputs };
    }

    public void Start()
    {
        if (_aec.IsWebRtc)
            _log("info", "Обработка микрофона: WebRTC APM (AEC, NS, AGC, HPF)");
        else
            _log("warn", $"WebRTC APM недоступен ({_aec.LoadError}), используется NLMS-фолбэк");
        ApplyConfig();
        ApplyDevices(force: true);
    }

    public void ApplyConfig()
    {
        var cfg = _config.Get();
        var a = cfg["audio"]!;
        _aec.Configure(
            a["aec_enabled"]?.GetValue<bool>() != false,
            a["ns_enabled"]?.GetValue<bool>() != false,
            a["agc_enabled"]?.GetValue<bool>() != false,
            JsonUtil.AsInt(a["aec_delay_ms"], 50)
        );

        var vad = cfg["vad"]!;
        string wantVad = vad["engine"]?.ToString() ?? "silero";
        float vadThr = (float)Math.Clamp(JsonUtil.AsDouble(vad["threshold"], 0.5), 0.05, 0.95);
        lock (_wwLock)
        {
            if (_curVadEngine != wantVad)
            {
                _curVadEngine = wantVad;
                Task.Run(() => LoadVadModel(wantVad, vadThr));
            }
            else if (_silero is not null)
            {
                _silero.Threshold = vadThr;
            }
        }

        var ww = cfg["wakeword"]!;
        string wantEngine = ww["engine"]?.ToString() ?? "oww";
        int sens = EffectiveSensitivity(cfg);
        float minProb = (float)JsonUtil.AsDouble(ww["min_prob"], 0.0);
        bool nr = ww["noise_reduction"]?.GetValue<bool>() == true;

        lock (_wwLock)
        {
            if (_curWwEngine != wantEngine)
            {
                _curWwEngine = wantEngine;
                Task.Run(() => LoadWakeModel(wantEngine, sens, minProb, nr));
            }
            else if (_wake is not null)
            {
                _wake.SetTuning(sens, minProb, nr);
                UpdateThreshold(sens, minProb);
            }
        }
    }

    private void LoadVadModel(string engine, float threshold)
    {
        if (engine != "silero")
        {
            lock (_wwLock)
            {
                _silero?.Dispose();
                _silero = null;
                VadEngineName = "rms";
            }
            return;
        }
        var modelsDir = FindModelsDir();
        var modelPath = modelsDir is not null ? Path.Combine(modelsDir, "silero_vad.onnx") : "";
        if (string.IsNullOrEmpty(modelPath) || !File.Exists(modelPath))
        {
            lock (_wwLock)
            {
                _silero?.Dispose();
                _silero = null;
                VadEngineName = "rms";
            }
            _log("warn", "silero_vad.onnx не найден — используется RMS VAD");
            return;
        }
        try
        {
            var vad = new SileroVad(modelPath, threshold);
            lock (_wwLock)
            {
                _silero?.Dispose();
                _silero = vad;
                VadEngineName = "silero";
            }
            _log("info", "Silero VAD (ONNX) загружен нативно в C#");
        }
        catch (Exception ex)
        {
            lock (_wwLock)
            {
                _silero?.Dispose();
                _silero = null;
                VadEngineName = "rms";
            }
            _log("warn", $"Silero VAD недоступен ({ex.Message}) — используется RMS VAD");
        }
    }

    private void LoadWakeModel(string engine, int sens, float minProb, bool nr)
    {
        var modelsDir = FindModelsDir();
        if (modelsDir is null)
        {
            WakeEngineName = "no-models";
            _log("warn", "Папка models/ не найдена — WakeWord отключён");
            return;
        }
        try
        {
            IWakeDetector det = engine == "kws"
                ? new KwsWakeDetector(Path.Combine(modelsDir, "wake.bin"), sens, minProb, nr)
                : new OwwWakeDetector(Path.Combine(modelsDir, "oww.bin"), Path.Combine(modelsDir, "wake_oww.bin"), sens, minProb);
            lock (_wwLock)
            {
                _wake = det;
                WakeEngineName = det.Name;
                UpdateThreshold(sens, minProb);
            }
            _log("info", $"WakeWord «Джарвис» ({det.Name}) загружен нативно в C#");
        }
        catch (Exception ex)
        {
            WakeEngineName = "error";
            _log("err", $"Ошибка загрузки WakeWord ({engine}): {ex.Message}");
        }
    }

    private void UpdateThreshold(int sens, float minProb)
    {
        if (_wake is { Thresholds.Length: >= 10 })
            WakeThreshold = Math.Max(_wake.Thresholds[Math.Clamp(sens, 1, 10) - 1], minProb);
    }

    private int EffectiveSensitivity(JsonObject cfg)
    {
        int baseSens = JsonUtil.AsInt(cfg["wakeword"]?["sensitivity"], 5);
        int off = (_musicPlaying || MusicReceiving)
            ? JsonUtil.AsInt(cfg["wakeword"]?["music_sensitivity_offset"], -2)
            : 0;
        return Math.Clamp(baseSens + off, 1, 10);
    }

    private static string? FindModelsDir()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "models"),
            Path.Combine(Environment.CurrentDirectory, "models"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "models")),
        };
        return candidates.FirstOrDefault(d => Directory.Exists(d) && (File.Exists(Path.Combine(d, "oww.bin")) || File.Exists(Path.Combine(d, "wake.bin"))));
    }

    public void ApplyDevices(bool force = false)
    {
        var audio = _config.Get()["audio"]!;
        int? wantOut = JsonUtil.AsNullableInt(audio["output_device"]);
        int? wantIn = JsonUtil.AsNullableInt(audio["input_device"]);

        if (force || wantOut != _curOutIdx)
        {
            _curOutIdx = wantOut;
            try
            {
                _outPlayer?.Stop();
                _outPlayer?.Dispose();
                var wo = new WaveOutEvent { DeviceNumber = wantOut ?? -1, DesiredLatency = 90 };
                wo.PlaybackStopped += (_, ev) =>
                {
                    if (ev.Exception is not null)
                        _log("err", $"Вывод звука остановлен: {ev.Exception.Message}");
                };
                wo.Init(new MixerPcm16Provider(this));
                wo.Play();
                _outPlayer = wo;
            }
            catch (Exception ex) { _log("warn", $"Ошибка устройства вывода: {ex.Message}"); }
        }

        if (force || wantIn != _curInIdx)
        {
            _curInIdx = wantIn;
            try
            {
                if (_micIn is not null)
                {
                    _micIn.DataAvailable -= OnMicData;
                    _micIn.StopRecording();
                    _micIn.Dispose();
                    _micIn = null;
                }
                if (WaveInEvent.DeviceCount > 0)
                {
                    var wi = new WaveInEvent
                    {
                        DeviceNumber = wantIn ?? 0,
                        WaveFormat = new WaveFormat(MicRate, 16, 1),
                        BufferMilliseconds = 20
                    };
                    wi.DataAvailable += OnMicData;
                    wi.StartRecording();
                    _micIn = wi;
                }
            }
            catch (Exception ex) { _log("warn", $"Ошибка микрофона: {ex.Message}"); }
        }
    }

    public void SetFlags(bool micStreaming, bool inDialog, bool musicPlaying)
    {
        _micStreaming = micStreaming;
        _inDialog = inDialog;
        _ducking = inDialog;
        _musicPlaying = musicPlaying;
    }

    public void SetDucking(bool duck) => _ducking = duck;

    public void ResetWakeAfterDialog()
    {
        lock (_wwLock)
        {
            _wake?.Reset();
            _silero?.Reset();
            _preRoll.Clear();
        }
        _clearMicBuf = true;
        _gateUntil = DateTime.MinValue;
        VadProb = 0f;
        WakeProb = 0f;
        SpeechActive = false;
        GateOpen = false;
        _wakeSuppressUntil = DateTime.UtcNow.AddMilliseconds(900);
        _lastWakeAt = DateTime.UtcNow;
    }

    public void PushVoice(int rate, int channels, byte[] pcm) => PushToQueue(_voiceL, _voiceR, rate, channels, pcm, OutRate * 4);
    public void PushCue(int rate, int channels, byte[] pcm) => PushToQueue(_cueL, _cueR, rate, channels, pcm, OutRate * 2);
    public void PushMusic(int rate, int channels, byte[] pcm)
    {
        PushToQueue(_musicL, _musicR, rate, channels, pcm, OutRate * 3);
        _lastMusicPush = DateTime.UtcNow;
    }

    public void ClearStream(string name)
    {
        lock (_mixLock)
        {
            switch (name)
            {
                case "voice": _voiceL.Clear(); _voiceR.Clear(); break;
                case "cue": _cueL.Clear(); _cueR.Clear(); break;
                case "music": _musicL.Clear(); _musicR.Clear(); break;
            }
        }
    }

    public void PlayChime(string kind)
    {
        var notes = kind switch
        {
            "wake" => new[] { (587.33f, 0.085f), (880.0f, 0.14f) },
            "cancel" => new[] { (523.25f, 0.08f), (392.0f, 0.11f) },
            _ => new[] { (659.25f, 0.07f) }
        };
        lock (_mixLock)
        {
            foreach (var (freq, dur) in notes)
            {
                int n = (int)(OutRate * dur);
                for (int i = 0; i < n; i++)
                {
                    float t = i / (float)OutRate;
                    float env = Math.Min(1f, i / (OutRate * 0.01f)) * Math.Max(0f, 1f - i / (float)n);
                    float s = MathF.Sin(2f * MathF.PI * freq * t) * 0.14f * env;
                    _chimeL.Enqueue(s);
                    _chimeR.Enqueue(s);
                }
            }
        }
    }

    private void PushToQueue(Queue<float> ql, Queue<float> qr, int srcRate, int ch, byte[] pcm, int maxSamples)
    {
        if (pcm.Length == 0 || srcRate <= 0 || ch <= 0) return;
        int frames = pcm.Length / (ch * 2);
        if (frames <= 0) return;
        double ratio = srcRate / (double)OutRate;
        int outFrames = Math.Max(1, (int)Math.Round(frames / ratio));
        lock (_mixLock)
        {
            for (int i = 0; i < outFrames; i++)
            {
                int idx = Math.Min(frames - 1, (int)(i * ratio));
                int off = idx * ch * 2;
                float l = BitConverter.ToInt16(pcm, off) / 32768f;
                float r = ch >= 2 ? BitConverter.ToInt16(pcm, off + 2) / 32768f : l;
                ql.Enqueue(l);
                qr.Enqueue(r);
            }
            while (ql.Count > maxSamples) { ql.Dequeue(); qr.Dequeue(); }
        }
    }

    private int ReadMixed(float[] buffer, int offset, int count)
    {
        var audio = _config.Get()["audio"]!;
        bool muted = audio["muted"]?.GetValue<bool>() == true;
        float vol = muted ? 0f : (float)(JsonUtil.AsDouble(audio["volume"], 85.0) / 100.0);
        float duckTarget = (float)Math.Clamp(JsonUtil.AsDouble(audio["duck_level"], 0.22), 0.0, 1.0);

        float sqSum = 0f;
        int frames = count / 2;
        _renderBatch.Clear();
        lock (_mixLock)
        {
            for (int f = 0; f < frames; f++)
            {
                float vl = _voiceL.Count > 0 ? _voiceL.Dequeue() : 0f;
                float vr = _voiceR.Count > 0 ? _voiceR.Dequeue() : 0f;
                float cl = _cueL.Count > 0 ? _cueL.Dequeue() : 0f;
                float cr = _cueR.Count > 0 ? _cueR.Dequeue() : 0f;
                float ml = _musicL.Count > 0 ? _musicL.Dequeue() : 0f;
                float mr = _musicR.Count > 0 ? _musicR.Dequeue() : 0f;
                float hl = _chimeL.Count > 0 ? _chimeL.Dequeue() : 0f;
                float hr = _chimeR.Count > 0 ? _chimeR.Dequeue() : 0f;

                bool wantDuck = _ducking || _voiceL.Count > 0;
                float tgt = wantDuck ? duckTarget : 1.0f;
                _duckGain += (tgt - _duckGain) * 0.002f;

                float l = Math.Clamp((vl + cl + ml * _duckGain + hl) * vol, -1f, 1f);
                float r = Math.Clamp((vr + cr + mr * _duckGain + hr) * vol, -1f, 1f);
                buffer[offset + f * 2] = l;
                buffer[offset + f * 2 + 1] = r;
                sqSum += (l * l + r * r) * 0.5f;

                // Downsample 48k -> 16k mono far-end reference for AEC
                _renderAcc += (l + r) * 0.5f;
                _renderCnt++;
                _renderPhase += MicRate / (float)OutRate;
                if (_renderPhase >= 1f)
                {
                    _renderPhase -= 1f;
                    _renderBatch.Add(_renderAcc / _renderCnt);
                    _renderAcc = 0f;
                    _renderCnt = 0;
                }
            }
        }
        if (_renderBatch.Count > 0)
            _aec.FeedFarEnd(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_renderBatch));

        RxLevel = frames > 0 ? Math.Clamp(MathF.Sqrt(sqSum / frames) * 3.2f, 0f, 1f) : 0f;
        return count;
    }

    private void OnMicData(object? sender, WaveInEventArgs e)
    {
        if (_clearMicBuf)
        {
            _clearMicBuf = false;
            _micBuf.Clear();
        }
        var cfg = _config.Get();
        var audio = cfg["audio"]!;
        if (audio["mic_muted"]?.GetValue<bool>() == true)
        {
            _micBuf.Clear();
            MicLevel = 0f; VadProb = 0f; WakeProb = 0f; SpeechActive = false; GateOpen = false;
            return;
        }
        float gain = (float)Math.Clamp(JsonUtil.AsDouble(audio["mic_gain"], 1.0), 0.1, 4.0);
        int samples = e.BytesRecorded / 2;
        // Keep raw unclipped PCM in _micBuf so AEC sees clean reference vs mic signal (matches Python).
        for (int i = 0; i < samples; i++)
            _micBuf.Add(BitConverter.ToInt16(e.Buffer, i * 2));

        float rmsThr = (float)Math.Clamp(JsonUtil.AsDouble(cfg["vad"]?["rms_threshold"], 0.015), 0.001, 0.5);
        int hangMs = Math.Clamp(JsonUtil.AsInt(cfg["vad"]?["hangover_ms"], 1400), 200, 5000);
        int preRollSamples = Math.Clamp(JsonUtil.AsInt(cfg["vad"]?["pre_roll_ms"], 960), 160, 2000) * 16;
        bool vadEn = cfg["vad"]?["enabled"]?.GetValue<bool>() != false;
        bool wwEn = cfg["wakeword"]?["enabled"]?.GetValue<bool>() != false;
        bool pauseMusic = cfg["wakeword"]?["pause_during_music"]?.GetValue<bool>() == true;

        var now = DateTime.UtcNow;
        if ((now - _lastTuneAt).TotalMilliseconds > 500)
        {
            _lastTuneAt = now;
            int effSens = EffectiveSensitivity(cfg);
            float minProb = (float)JsonUtil.AsDouble(cfg["wakeword"]?["min_prob"], 0.0);
            bool nr = cfg["wakeword"]?["noise_reduction"]?.GetValue<bool>() == true;
            lock (_wwLock)
            {
                if (_wake is not null)
                {
                    _wake.SetTuning(effSens, minProb, nr);
                    UpdateThreshold(effSens, minProb);
                }
            }
        }

        while (_micBuf.Count >= MicChunkSamples)
        {
            var frame = new short[MicChunkSamples];
            for (int i = 0; i < MicChunkSamples; i++) frame[i] = _micBuf[i];
            _micBuf.RemoveRange(0, MicChunkSamples);

            // Pure-C# AEC + NS + AGC on unclipped PCM first, then apply mic gain (matches Python).
            _aec.ProcessFrame(frame);
            if (Math.Abs(gain - 1.0f) > 0.001f)
            {
                for (int i = 0; i < frame.Length; i++)
                    frame[i] = (short)Math.Clamp(frame[i] * gain, -32768f, 32767f);
            }

            double sumSq = 0;
            for (int i = 0; i < frame.Length; i++)
            {
                double v = frame[i] / 32768.0;
                sumSq += v * v;
            }
            float rms = (float)Math.Sqrt(sumSq / frame.Length);
            MicLevel = Math.Clamp(rms * 6.0f, 0f, 1f);

            if (_micStreaming)
            {
                var bytes = new byte[MicChunkSamples * 2];
                for (int i = 0; i < MicChunkSamples; i++)
                    BitConverter.TryWriteBytes(bytes.AsSpan(i * 2, 2), frame[i]);
                _onMicPcm(bytes);
            }

            // Speech-gated WakeWord detection (matches Python bridge_engine.py)
            bool musicBlock = pauseMusic && (_musicPlaying || MusicReceiving);
            if (!wwEn || _inDialog || musicBlock || DateTime.UtcNow < _wakeSuppressUntil)
            {
                VadProb = 0f;
                SpeechActive = false;
                GateOpen = false;
                WakeProb *= 0.8f;
                continue;
            }

            bool speechNow;
            float vadProbNow;
            if (!vadEn)
            {
                speechNow = true;
                vadProbNow = 1.0f;
            }
            else
            {
                SileroVad? silero;
                lock (_wwLock) silero = _silero;
                if (silero is not null)
                {
                    lock (_wwLock) (speechNow, vadProbNow) = silero.Process(frame);
                }
                else
                {
                    speechNow = rms >= rmsThr;
                    vadProbNow = Math.Clamp(rms / Math.Max(0.005f, rmsThr * 2.0f), 0f, 1f);
                }
            }
            SpeechActive = speechNow;
            VadProb = vadProbNow;
            if (!vadEn || SpeechActive) _gateUntil = DateTime.UtcNow.AddMilliseconds(hangMs);
            GateOpen = !vadEn || DateTime.UtcNow < _gateUntil;

            bool hit = false;
            float wp = 0f;
            lock (_wwLock)
            {
                if (_wake is not null)
                {
                    if (GateOpen)
                    {
                        if (_preRoll.Count > 0)
                        {
                            var pr = _preRoll.ToArray();
                            _preRoll.Clear();
                            hit |= _wake.Feed(pr);
                        }
                        if (!hit) hit |= _wake.Feed(frame);
                        WakeProb = _wake.LastProb;
                        if (hit && (DateTime.UtcNow - _lastWakeAt).TotalMilliseconds > 1600)
                        {
                            _lastWakeAt = DateTime.UtcNow;
                            wp = _wake.LastWakeProb;
                            LastWakeEvent = DateTime.Now.ToString("HH:mm:ss");
                            // Full reset of streaming context, pre-roll & probabilities (fixes phantom re-trigger)
                            _wake.Reset();
                            _silero?.Reset();
                            _preRoll.Clear();
                            _gateUntil = DateTime.MinValue;
                            VadProb = 0f;
                            WakeProb = 0f;
                            SpeechActive = false;
                            GateOpen = false;
                        }
                        else hit = false;
                    }
                    else
                    {
                        foreach (var s in frame) _preRoll.Enqueue(s);
                        while (_preRoll.Count > preRollSamples) _preRoll.Dequeue();
                        WakeProb = _wake.LastProb * 0.72f;
                    }
                }
            }
            if (hit) _onWake(wp);
        }
    }

    public void Dispose()
    {
        try { _micIn?.StopRecording(); _micIn?.Dispose(); } catch { }
        try { _outPlayer?.Stop(); _outPlayer?.Dispose(); } catch { }
        lock (_wwLock) { _silero?.Dispose(); _silero = null; }
        _aec.Dispose();
    }

    private sealed class MixerPcm16Provider : IWaveProvider
    {
        private readonly AudioEngine _engine;
        private float[] _tmp = Array.Empty<float>();
        public WaveFormat WaveFormat { get; } = new WaveFormat(OutRate, 16, 2);
        public MixerPcm16Provider(AudioEngine engine) => _engine = engine;
        public int Read(byte[] buffer, int offset, int count)
        {
            int samples = count / 2;
            if (_tmp.Length < samples) _tmp = new float[samples];
            _engine.ReadMixed(_tmp, 0, samples);
            for (int i = 0; i < samples; i++)
            {
                short s = (short)Math.Clamp(_tmp[i] * 32767f, -32768f, 32767f);
                buffer[offset + i * 2] = (byte)(s & 0xFF);
                buffer[offset + i * 2 + 1] = (byte)((s >> 8) & 0xFF);
            }
            return samples * 2;
        }
    }
}
