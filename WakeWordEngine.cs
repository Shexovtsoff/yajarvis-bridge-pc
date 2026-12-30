using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace YajarvisHub;

/// <summary>
/// Pure C# port of YaJarvis WakeWord detectors:
///   - `oww`: openWakeWord feature extractor (`oww.bin`, OWW1/OWW2) + classifier (`wake_oww.bin`, OWWH/OWH2)
///   - `kws`: Lightweight causal dilated ConvNet (`wake.bin`, JKWS1)
/// Zero external DLLs or Python required.
/// </summary>
public interface IWakeDetector
{
    string Name { get; }
    float LastProb { get; }
    float LastWakeProb { get; }
    float[] Thresholds { get; }
    void SetTuning(int sensitivity, float minProb = 0f, bool noiseReduction = false);
    void Reset();
    bool Feed(ReadOnlySpan<short> pcm16k);
}

internal static class Radix2Fft
{
    public static void RfftPower(float[] frame, int nFft, double[] re, double[] im, double[] powerOut)
    {
        for (int i = 0; i < nFft; i++)
        {
            re[i] = i < frame.Length ? frame[i] : 0.0;
            im[i] = 0.0;
        }
        int j = 0;
        for (int i = 1; i < nFft; i++)
        {
            int bit = nFft >> 1;
            while ((j & bit) != 0) { j ^= bit; bit >>= 1; }
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
        for (int len = 2; len <= nFft; len <<= 1)
        {
            double ang = -2.0 * Math.PI / len;
            double wlenRe = Math.Cos(ang);
            double wlenIm = Math.Sin(ang);
            int half = len >> 1;
            for (int i = 0; i < nFft; i += len)
            {
                double curRe = 1.0, curIm = 0.0;
                for (int k = 0; k < half; k++)
                {
                    int u = i + k, v = u + half;
                    double tRe = re[v] * curRe - im[v] * curIm;
                    double tIm = re[v] * curIm + im[v] * curRe;
                    re[v] = re[u] - tRe;
                    im[v] = im[u] - tIm;
                    re[u] += tRe;
                    im[u] += tIm;
                    double nextRe = curRe * wlenRe - curIm * wlenIm;
                    curIm = curRe * wlenIm + curIm * wlenRe;
                    curRe = nextRe;
                }
            }
        }
        int bins = nFft / 2 + 1;
        for (int i = 0; i < bins; i++)
            powerOut[i] = re[i] * re[i] + im[i] * im[i];
    }
}

internal sealed class BinReader
{
    private readonly byte[] _data;
    private int _off;
    public BinReader(byte[] data, int start = 0) { _data = data; _off = start; }
    public int Rest => _data.Length - _off;

    public uint U32()
    {
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(_off, 4));
        _off += 4;
        return v;
    }

    public float[] F32s(int count)
    {
        var arr = new float[count];
        for (int i = 0; i < count; i++)
        {
            arr[i] = BinaryPrimitives.ReadSingleLittleEndian(_data.AsSpan(_off, 4));
            _off += 4;
        }
        return arr;
    }

    public float[] I16sScaled(int rows, int cols)
    {
        var scales = F32s(rows);
        var arr = new float[rows * cols];
        for (int r = 0; r < rows; r++)
        {
            float s = scales[r];
            int rowBase = r * cols;
            for (int c = 0; c < cols; c++)
            {
                short q = BinaryPrimitives.ReadInt16LittleEndian(_data.AsSpan(_off, 2));
                _off += 2;
                arr[rowBase + c] = q * s;
            }
        }
        return arr;
    }
}

public sealed class OwwWakeDetector : IWakeDetector
{
    private const int Step = 1280;
    private const int Ctx = 480;
    private const int NFft = 512;
    private const int Hop = 160;
    private const int Mels = 32;
    private const int Bins = NFft / 2 + 1;
    private const int Drop = 4;

    public string Name => "oww";
    public float LastProb { get; private set; }
    public float LastWakeProb { get; private set; }
    public float[] Thresholds { get; }

    private readonly float _floor;
    private readonly float[] _window;
    private readonly float[] _melMat; // [Bins * Mels]
    private readonly Conv2D[] _convs;
    private readonly Pool2D?[] _pools;

    // Head
    private readonly int _seq, _emb, _h;
    private readonly float[] _w1, _b1, _w2, _b2, _w3;
    private readonly float _b3;

    // Streaming state
    private float[] _buf = new float[Ctx];
    private int _bufLen = Ctx;
    private int _dropped;
    private readonly Queue<float[]> _ring = new();
    private float[] _lastEmb = Array.Empty<float>();
    private int _cooldown;
    private int _pending;
    private float _peak;
    private int _sens;
    private float _minProb;

    // FFT scratch
    private readonly float[] _frameScratch = new float[NFft];
    private readonly double[] _re = new double[NFft];
    private readonly double[] _im = new double[NFft];
    private readonly double[] _power = new double[Bins];

    public OwwWakeDetector(string featPath, string headPath, int sensitivity = 5, float minProb = 0f)
    {
        var headBytes = File.ReadAllBytes(headPath);
        var hMagic = Encoding.ASCII.GetString(headBytes, 0, 4);
        if (hMagic is not ("OWWH" or "OWH2")) throw new InvalidDataException($"Invalid OWW head magic: {hMagic}");
        bool hCompact = hMagic == "OWH2";
        var hr = new BinReader(headBytes, 4);
        _seq = (int)hr.U32();
        _emb = (int)hr.U32();
        _h = (int)hr.U32();
        Thresholds = hr.F32s(10);
        int inp = _seq * _emb;
        _w1 = hCompact ? hr.I16sScaled(_h, inp) : hr.F32s(_h * inp);
        _b1 = hr.F32s(_h);
        _w2 = hCompact ? hr.I16sScaled(_h, _h) : hr.F32s(_h * _h);
        _b2 = hr.F32s(_h);
        _w3 = hr.F32s(_h);
        _b3 = hr.F32s(1)[0];

        var featBytes = File.ReadAllBytes(featPath);
        var fMagic = Encoding.ASCII.GetString(featBytes, 0, 4);
        if (fMagic is not ("OWW1" or "OWW2")) throw new InvalidDataException($"Invalid OWW feat magic: {fMagic}");
        bool fCompact = fMagic == "OWW2";
        var fr = new BinReader(featBytes, 4);
        _floor = fr.F32s(1)[0];
        _window = fr.F32s(NFft);
        _melMat = fr.F32s(Bins * Mels);
        int nConvs = (int)fr.U32();
        int width = Mels;
        _convs = new Conv2D[nConvs];
        _pools = new Pool2D?[nConvs];
        for (int i = 0; i < nConvs; i++)
        {
            int co = (int)fr.U32(), ci = (int)fr.U32(), kh = (int)fr.U32(), kw = (int)fr.U32();
            var raw = fCompact ? fr.I16sScaled(co, ci * kh * kw) : fr.F32s(co * ci * kh * kw);
            var b = fr.F32s(co);
            // transpose [co, ci, kh, kw] -> [kh, kw, ci, co]
            var w = new float[kh * kw * ci * co];
            int span = kw * ci;
            for (int o = 0; o < co; o++)
            for (int c = 0; c < ci; c++)
            for (int dh = 0; dh < kh; dh++)
            for (int dw = 0; dw < kw; dw++)
                w[((dh * span) + dw * ci + c) * co + o] = raw[((o * ci + c) * kh + dh) * kw + dw];

            _convs[i] = new Conv2D(co, ci, kh, kw, width, w, b, i != nConvs - 1);
            var poolCfg = (i + 1) switch { 3 or 11 or 19 => (2, 2), 7 or 15 => (1, 2), _ => (0, 0) };
            if (poolCfg.Item1 > 0)
            {
                _pools[i] = new Pool2D(poolCfg.Item1, poolCfg.Item2, width, co);
                width /= poolCfg.Item2;
            }
        }
        SetTuning(sensitivity, minProb);
    }

    public void SetTuning(int sensitivity, float minProb = 0f, bool noiseReduction = false)
    {
        _sens = Math.Clamp(sensitivity, 1, 10);
        _minProb = Math.Clamp(minProb, 0f, 0.99f);
    }

    public void Reset()
    {
        Array.Clear(_buf, 0, _buf.Length);
        _bufLen = Ctx;
        _dropped = 0;
        _ring.Clear();
        _lastEmb = Array.Empty<float>();
        foreach (var c in _convs) c.Reset();
        foreach (var p in _pools) p?.Reset();
        _cooldown = 20; // ~1.6 s after dialog/cancel
        _pending = 0;
        _peak = 0f;
        LastProb = 0f;
        LastWakeProb = 0f;
    }

    public bool Feed(ReadOnlySpan<short> pcm16k)
    {
        if (pcm16k.IsEmpty) return false;
        if (_buf.Length < _bufLen + pcm16k.Length)
            Array.Resize(ref _buf, Math.Max(_buf.Length * 2, _bufLen + pcm16k.Length));
        for (int i = 0; i < pcm16k.Length; i++)
            _buf[_bufLen + i] = pcm16k[i];
        _bufLen += pcm16k.Length;

        bool hit = false;
        int need = Ctx + Step;
        while (_bufLen >= need)
        {
            int nFrames = (need - NFft) / Hop + 1;
            var mels = new float[nFrames][];
            double top = double.NegativeInfinity;
            for (int t = 0; t < nFrames; t++)
            {
                int start = t * Hop;
                for (int k = 0; k < NFft; k++)
                    _frameScratch[k] = _buf[start + k] * _window[k];
                Radix2Fft.RfftPower(_frameScratch, NFft, _re, _im, _power);
                var row = new float[Mels];
                for (int m = 0; m < Mels; m++)
                {
                    double acc = 0.0;
                    for (int b = 0; b < Bins; b++)
                        acc += _power[b] * _melMat[b * Mels + m];
                    double db = 10.0 * Math.Log10(Math.Max(acc, _floor));
                    row[m] = (float)db;
                    if (db > top) top = db;
                }
                mels[t] = row;
            }
            float minDb = (float)(top - 80.0);
            for (int t = 0; t < nFrames; t++)
            {
                var row = mels[t];
                for (int m = 0; m < Mels; m++)
                    row[m] = (Math.Max(row[m], minDb) / 10.0f) + 2.0f;
            }

            // shift buffer left by Step
            Buffer.BlockCopy(_buf, Step * 4, _buf, 0, (_bufLen - Step) * 4);
            _bufLen -= Step;

            for (int t = 0; t < nFrames; t++)
            {
                if (_dropped < Drop) { _dropped++; continue; }
                if (PushMel(mels[t]))
                {
                    _ring.Enqueue(_lastEmb);
                    while (_ring.Count > _seq) _ring.Dequeue();
                    if (_ring.Count >= _seq && EvalHead())
                        hit = true;
                }
            }
        }
        return hit;
    }

    private bool PushMel(float[] row)
    {
        _convs[0].PushRow(row);
        for (int i = 0; i < _convs.Length; i++)
        {
            var c = _convs[i];
            if (!c.Ready) return false;
            var outRow = c.Forward();
            var next = _pools[i] is { } p ? p.Forward(outRow) : outRow;
            if (next is null) return false;
            if (i + 1 < _convs.Length) _convs[i + 1].PushRow(next);
            else _lastEmb = (float[])next.Clone();
        }
        return true;
    }

    private bool EvalHead()
    {
        var x = new float[_seq * _emb];
        int off = 0;
        foreach (var e in _ring)
        {
            Array.Copy(e, 0, x, off, _emb);
            off += _emb;
        }
        var h1 = new float[_h];
        for (int i = 0; i < _h; i++)
        {
            float acc = _b1[i];
            int wBase = i * x.Length;
            for (int j = 0; j < x.Length; j++) acc += _w1[wBase + j] * x[j];
            h1[i] = acc > 0f ? acc : 0f;
        }
        var h2 = new float[_h];
        for (int i = 0; i < _h; i++)
        {
            float acc = _b2[i];
            int wBase = i * _h;
            for (int j = 0; j < _h; j++) acc += _w2[wBase + j] * h1[j];
            h2[i] = acc > 0f ? acc : 0f;
        }
        float logit = _b3;
        for (int i = 0; i < _h; i++) logit += h2[i] * _w3[i];
        logit = Math.Clamp(logit, -60f, 60f);
        float p = 1f / (1f + MathF.Exp(-logit));
        LastProb = p;

        if (_cooldown > 0) { _cooldown--; return false; }
        if (_pending > 0)
        {
            _peak = Math.Max(_peak, p);
            if (--_pending == 0)
            {
                LastWakeProb = _peak;
                _cooldown = 21;
                return true;
            }
            return false;
        }
        float thr = Math.Max(Thresholds[_sens - 1], _minProb);
        if (p >= thr)
        {
            _pending = 1;
            _peak = p;
        }
        return false;
    }

    private sealed class Conv2D
    {
        private readonly int _co, _ci, _kh, _kw, _win, _rowLen;
        private readonly float[] _w, _b, _rows, _out;
        private readonly bool _act;
        private int _filled, _head;
        public bool Ready => _filled >= _kh;

        public Conv2D(int co, int ci, int kh, int kw, int win, float[] w, float[] b, bool act)
        {
            _co = co; _ci = ci; _kh = kh; _kw = kw; _win = win; _w = w; _b = b; _act = act;
            _rowLen = win * ci;
            _rows = new float[kh * _rowLen];
            _out = new float[win * co];
        }

        public void Reset()
        {
            Array.Clear(_rows, 0, _rows.Length);
            _filled = 0;
            _head = 0;
        }

        public void PushRow(float[] row)
        {
            int slot;
            if (_filled < _kh) slot = _filled++;
            else { slot = _head; _head = (_head + 1) % _kh; }
            Array.Copy(row, 0, _rows, slot * _rowLen, _rowLen);
        }

        public float[] Forward()
        {
            int pad = _kw / 2;
            int span = _kw * _ci;
            for (int x = 0; x < _win; x++)
                Array.Copy(_b, 0, _out, x * _co, _co);

            for (int dh = 0; dh < _kh; dh++)
            {
                int rowIdx = (_head + dh) % _kh;
                int rowOff = rowIdx * _rowLen;
                int wDhOff = dh * span * _co;
                for (int x = 0; x < _win; x++)
                {
                    int outBase = x * _co;
                    for (int dw = 0; dw < _kw; dw++)
                    {
                        int ix = x + dw - pad;
                        if (ix < 0 || ix >= _win) continue;
                        int xOff = rowOff + ix * _ci;
                        int wDwOff = wDhOff + dw * _ci * _co;
                        for (int c = 0; c < _ci; c++)
                        {
                            float xv = _rows[xOff + c];
                            if (xv == 0f) continue;
                            int wOff = wDwOff + c * _co;
                            for (int o = 0; o < _co; o++)
                                _out[outBase + o] += xv * _w[wOff + o];
                        }
                    }
                }
            }
            if (_act)
            {
                for (int i = 0; i < _out.Length; i++)
                    if (_out[i] < 0f) _out[i] = Math.Max(_out[i] * 0.2f, -0.4f);
            }
            return _out;
        }
    }

    private sealed class Pool2D
    {
        private readonly int _ph, _pw, _win, _c;
        private float[]? _pending;
        public Pool2D(int ph, int pw, int win, int c) { _ph = ph; _pw = pw; _win = win; _c = c; }
        public void Reset() => _pending = null;
        public float[]? Forward(float[] row)
        {
            if (_ph == 2 && _pending is null) { _pending = (float[])row.Clone(); return null; }
            int wout = _win / _pw;
            var cur = new float[wout * _c];
            for (int x = 0; x < wout; x++)
            for (int c = 0; c < _c; c++)
            {
                float mx = float.NegativeInfinity;
                for (int dx = 0; dx < _pw; dx++)
                {
                    int idx = (x * _pw + dx) * _c + c;
                    if (row[idx] > mx) mx = row[idx];
                    if (_pending is not null && _pending[idx] > mx) mx = _pending[idx];
                }
                cur[x * _c + c] = mx;
            }
            _pending = null;
            return cur;
        }
    }
}

public sealed class KwsWakeDetector : IWakeDetector
{
    public string Name => "kws";
    public float LastProb { get; private set; }
    public float LastWakeProb { get; private set; }
    public float[] Thresholds { get; }

    private readonly int _win, _hop, _nFft, _nMels, _bins;
    private readonly float[] _mean, _std, _window, _melBank;
    private readonly KwsConv _proj, _head;
    private readonly KwsConv[] _blocks;
    private readonly float[] _frameScratch;
    private readonly double[] _re, _im, _power;
    private readonly List<float> _buf = new(4096);
    private readonly float[] _smooth = new float[3];
    private int _si, _cooldown, _sens;
    private float _minProb;
    private bool _nr;
    private readonly float[] _noiseFloor;
    private int _noiseFrames;

    public KwsWakeDetector(string modelPath, int sensitivity = 5, float minProb = 0f, bool noiseReduction = false)
    {
        var data = File.ReadAllBytes(modelPath);
        if (data.Length < 9 || Encoding.ASCII.GetString(data, 0, 5) != "JKWS1")
            throw new InvalidDataException("Invalid KWS magic (expected JKWS1)");
        int hdrLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(5, 4));
        using var doc = JsonDocument.Parse(data.AsMemory(9, hdrLen));
        var h = doc.RootElement;
        int sr = h.GetProperty("sample_rate").GetInt32();
        _win = h.GetProperty("win").GetInt32();
        _hop = h.GetProperty("hop").GetInt32();
        _nFft = h.GetProperty("n_fft").GetInt32();
        _nMels = h.GetProperty("n_mels").GetInt32();
        int ch = h.GetProperty("channels").GetInt32();
        int kernel = h.GetProperty("kernel").GetInt32();
        var dils = h.GetProperty("dilations").EnumerateArray().Select(e => e.GetInt32()).ToArray();
        Thresholds = h.GetProperty("thresholds").EnumerateArray().Select(e => (float)e.GetDouble()).ToArray();
        double fmin = h.GetProperty("fmin").GetDouble();
        double fmax = h.GetProperty("fmax").GetDouble();

        var raw = data.AsSpan(9 + hdrLen);
        var floats = new float[raw.Length / 4];
        for (int i = 0; i < floats.Length; i++)
            floats[i] = BinaryPrimitives.ReadSingleLittleEndian(raw.Slice(i * 4, 4));

        int off = 0;
        float[] Take(int n) { var a = new float[n]; Array.Copy(floats, off, a, 0, n); off += n; return a; }

        _mean = Take(_nMels);
        _std = Take(_nMels);
        KwsConv Mk(int cin, int cout, int k, int dil)
        {
            var rw = Take(cout * cin * k);
            var b = Take(cout);
            var w = new float[k * cin * cout];
            for (int o = 0; o < cout; o++)
            for (int c = 0; c < cin; c++)
            for (int t = 0; t < k; t++)
                w[(t * cin + c) * cout + o] = rw[(o * cin + c) * k + t];
            return new KwsConv(cin, cout, k, dil, w, b);
        }
        _proj = Mk(_nMels, ch, 1, 1);
        _blocks = dils.Select(d => Mk(ch, ch, kernel, d)).ToArray();
        _head = Mk(ch, 1, 1, 1);

        _bins = _nFft / 2 + 1;
        _window = new float[_win];
        for (int i = 0; i < _win; i++)
            _window[i] = (float)(0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / _win));
        _melBank = BuildHtkMelBank(sr, _nFft, _nMels, fmin, fmax);
        _frameScratch = new float[_nFft];
        _re = new double[_nFft];
        _im = new double[_nFft];
        _power = new double[_bins];
        _noiseFloor = new float[_nMels];
        SetTuning(sensitivity, minProb, noiseReduction);
    }

    public void SetTuning(int sensitivity, float minProb = 0f, bool noiseReduction = false)
    {
        _sens = Math.Clamp(sensitivity, 1, 10);
        _minProb = Math.Clamp(minProb, 0f, 0.99f);
        if (_nr != noiseReduction)
        {
            _nr = noiseReduction;
            if (!_nr) { Array.Clear(_noiseFloor); _noiseFrames = 0; }
        }
    }

    public void Reset()
    {
        _proj.Reset();
        foreach (var b in _blocks) b.Reset();
        _head.Reset();
        Array.Clear(_smooth);
        _si = 0;
        _buf.Clear();
        _cooldown = 120; // ~1.2 s after dialog/cancel
        LastProb = 0f;
        LastWakeProb = 0f;
    }

    public bool Feed(ReadOnlySpan<short> pcm16k)
    {
        for (int i = 0; i < pcm16k.Length; i++) _buf.Add(pcm16k[i] / 32768f);
        bool hit = false;
        int off = 0;
        while (_buf.Count - off >= _win)
        {
            for (int i = 0; i < _win; i++) _frameScratch[i] = _buf[off + i] * _window[i];
            Array.Clear(_frameScratch, _win, _nFft - _win);
            Radix2Fft.RfftPower(_frameScratch, _nFft, _re, _im, _power);
            var feat = new float[_nMels];
            for (int m = 0; m < _nMels; m++)
            {
                double acc = 0.0;
                int mBase = m * _bins;
                for (int b = 0; b < _bins; b++) acc += _melBank[mBase + b] * _power[b];
                float mv = (float)acc;
                if (_nr)
                {
                    if (_noiseFrames < 30) _noiseFloor[m] += (mv - _noiseFloor[m]) / (_noiseFrames + 1);
                    else
                    {
                        float rate = mv < _noiseFloor[m] ? 0.04f : 0.005f;
                        float capped = Math.Min(mv, _noiseFloor[m] * 4f + 1e-6f);
                        _noiseFloor[m] += (capped - _noiseFloor[m]) * rate;
                    }
                    mv = Math.Max(mv - _noiseFloor[m] * 3f, 0f);
                }
                feat[m] = ((float)Math.Log(mv + 1e-6) - _mean[m]) / _std[m];
            }
            if (_nr) _noiseFrames++;

            var a = _proj.Step(feat);
            for (int i = 0; i < a.Length; i++) if (a[i] < 0f) a[i] = 0f;
            foreach (var blk in _blocks)
            {
                var r = blk.Step(a);
                for (int i = 0; i < a.Length; i++) a[i] += r[i] > 0f ? r[i] : 0f;
            }
            float logit = Math.Clamp(_head.Step(a)[0], -60f, 60f);
            float p = 1f / (1f + MathF.Exp(-logit));
            _smooth[_si++ % 3] = p;
            float avg = (_smooth[0] + _smooth[1] + _smooth[2]) / 3f;
            LastProb = avg;
            off += _hop;

            if (_cooldown > 0) { _cooldown--; continue; }
            float thr = Math.Max(Thresholds[_sens - 1], _minProb);
            if (avg >= thr)
            {
                _cooldown = 150;
                LastWakeProb = avg;
                hit = true;
            }
        }
        if (off > 0) _buf.RemoveRange(0, off);
        return hit;
    }

    private static float HzToMel(double f) => (float)(2595.0 * Math.Log10(1.0 + f / 700.0));
    private static double MelToHz(double m) => 700.0 * (Math.Pow(10.0, m / 2595.0) - 1.0);

    private static float[] BuildHtkMelBank(int sr, int nFft, int nMels, double fmin, double fmax)
    {
        int bins = nFft / 2 + 1;
        double mMin = HzToMel(fmin), mMax = HzToMel(fmax);
        var pts = new double[nMels + 2];
        for (int i = 0; i < pts.Length; i++)
            pts[i] = MelToHz(mMin + (mMax - mMin) * i / (nMels + 1));
        var bank = new float[nMels * bins];
        for (int m = 0; m < nMels; m++)
        {
            double l = pts[m], c = pts[m + 1], r = pts[m + 2];
            for (int b = 0; b < bins; b++)
            {
                double f = b * (double)sr / nFft;
                if (f > l && f < c) bank[m * bins + b] = (float)((f - l) / (c - l));
                else if (f >= c && f < r) bank[m * bins + b] = (float)((r - f) / (r - c));
            }
        }
        return bank;
    }

    private sealed class KwsConv
    {
        private readonly int _cin, _cout, _k, _dil, _span;
        private readonly float[] _w, _b, _hist, _out;
        private int _pos;

        public KwsConv(int cin, int cout, int k, int dil, float[] w, float[] b)
        {
            _cin = cin; _cout = cout; _k = k; _dil = dil; _w = w; _b = b;
            _span = (k - 1) * dil + 1;
            _hist = new float[_span * cin];
            _out = new float[cout];
        }

        public void Reset() { Array.Clear(_hist); _pos = 0; }

        public float[] Step(float[] x)
        {
            Array.Copy(x, 0, _hist, _pos * _cin, _cin);
            Array.Copy(_b, 0, _out, 0, _cout);
            for (int t = 0; t < _k; t++)
            {
                int idx = (_pos + _span - (_k - 1 - t) * _dil) % _span;
                int xBase = idx * _cin;
                int wBase = t * _cin * _cout;
                for (int c = 0; c < _cin; c++)
                {
                    float xv = _hist[xBase + c];
                    if (xv == 0f) continue;
                    int wo = wBase + c * _cout;
                    for (int o = 0; o < _cout; o++)
                        _out[o] += xv * _w[wo + o];
                }
            }
            _pos = (_pos + 1) % _span;
            return _out;
        }
    }
}
