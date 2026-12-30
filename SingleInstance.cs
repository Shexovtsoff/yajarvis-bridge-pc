namespace YajarvisHub;

public sealed class SingleInstance : IDisposable
{
    private const string MutexName = @"Local\YajarvisHub.SingleInstance";
    private readonly Mutex _mutex;
    public bool Acquired { get; }

    public SingleInstance()
    {
        _mutex = new Mutex(true, MutexName, out bool createdNew);
        Acquired = createdNew;
    }

    public void Dispose()
    {
        if (Acquired)
        {
            try { _mutex.ReleaseMutex(); } catch { }
        }
        _mutex.Dispose();
    }
}
