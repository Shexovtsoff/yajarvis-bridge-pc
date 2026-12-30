using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace YajarvisHub;

/// <summary>
/// Streaming Silero VAD v5/v6 ONNX detector (exact 1:1 port of Python `app/vad.py`).
/// Expects 16 kHz mono signed 16-bit PCM:
///   - window: 512 samples (32 ms)
///   - prepended context: 64 samples (total input [1, 576])
///   - state: float32 [2, 1, 128]
///   - sr: int64 scalar 16000
/// </summary>
public sealed class SileroVad : IDisposable
{
    public const int SampleRate = 16000;
    public const int Window = 512;
    public const int Context = 64;
    private const int StateSize = 2 * 1 * 128;

    private readonly InferenceSession _session;
    private readonly float[] _state = new float[StateSize];
    private readonly float[] _context = new float[Context];
    private readonly List<float> _buf = new(2048);
    private readonly DenseTensor<long> _srTensor = new(new long[] { SampleRate }, ReadOnlySpan<int>.Empty);
    private readonly float[] _inpBuf = new float[Context + Window];

    public string Name => "silero";
    public float Threshold { get; set; }
    public float LastProb { get; private set; }

    public SileroVad(string modelPath, float threshold = 0.5f)
    {
        if (!File.Exists(modelPath))
            throw new FileNotFoundError(modelPath);

        var opts = new SessionOptions
        {
            IntraOpNumThreads = 1,
            InterOpNumThreads = 1,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
        };
        _session = new InferenceSession(modelPath, opts);
        Threshold = Math.Clamp(threshold, 0.05f, 0.95f);
    }

    public void Reset()
    {
        Array.Clear(_state);
        Array.Clear(_context);
        _buf.Clear();
        LastProb = 0f;
    }

    public (bool Speech, float Prob) Process(ReadOnlySpan<short> pcm16k)
    {
        if (pcm16k.IsEmpty) return (false, LastProb);
        for (int i = 0; i < pcm16k.Length; i++)
            _buf.Add(pcm16k[i] / 32768f);

        float maxP = LastProb;
        bool sawWindow = false;
        int off = 0;
        while (_buf.Count - off >= Window)
        {
            Array.Copy(_context, 0, _inpBuf, 0, Context);
            for (int i = 0; i < Window; i++)
                _inpBuf[Context + i] = _buf[off + i];

            var inpTensor = new DenseTensor<float>(_inpBuf, new[] { 1, Context + Window });
            var stateTensor = new DenseTensor<float>(_state, new[] { 2, 1, 128 });
            var inputs = new List<NamedOnnxValue>(3)
            {
                NamedOnnxValue.CreateFromTensor("input", inpTensor),
                NamedOnnxValue.CreateFromTensor("state", stateTensor),
                NamedOnnxValue.CreateFromTensor("sr", _srTensor)
            };

            using var results = _session.Run(inputs);
            var outArr = results.First().AsEnumerable<float>().ToArray();
            var newState = results.ElementAt(1).AsEnumerable<float>().ToArray();
            Array.Copy(newState, 0, _state, 0, Math.Min(_state.Length, newState.Length));
            Array.Copy(_inpBuf, Window, _context, 0, Context);

            float p = outArr.Length > 0 ? outArr[0] : 0f;
            if (!sawWindow || p > maxP) maxP = p;
            sawWindow = true;
            off += Window;
        }
        if (off > 0) _buf.RemoveRange(0, off);
        LastProb = maxP;
        return (maxP >= Threshold, maxP);
    }

    public void Dispose() => _session.Dispose();
}

file sealed class FileNotFoundError : FileNotFoundException
{
    public FileNotFoundError(string path) : base($"Silero VAD model not found: {path}", path) { }
}
