using System.Security.Principal;

namespace WinGlance.App.Services;

/// <summary>A per-user owner prevents duplicate collection and writers, including another desktop session.</summary>
internal sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activation;
    private RegisteredWaitHandle? _wait;
    private readonly int _ownerThread = Environment.CurrentManagedThreadId;
    private bool _disposed;
    private volatile bool _stopping;
    private SingleInstance(Mutex mutex, EventWaitHandle activation) { _mutex = mutex; _activation = activation; }
    public static SingleInstance? Acquire()
    {
        string key = @"Global\WinGlance." + WindowsIdentity.GetCurrent().User!.Value;
        if (AppPaths.IsDiagnostic)
            key += ".diagnostic." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(AppPaths.DataDirectory.ToUpperInvariant())))[..16];
        var mutex = new Mutex(true, key + ".owner", out bool created);
        var activation = new EventWaitHandle(false, EventResetMode.AutoReset, key + ".activate");
        bool acquired = created;
        if (!acquired) { try { acquired = mutex.WaitOne(0); } catch (AbandonedMutexException) { acquired = true; } }
        if (acquired) return new SingleInstance(mutex, activation);
        activation.Set(); activation.Dispose(); mutex.Dispose(); return null;
    }
    // show only posts to the UI queue; it must never synchronously wait for that thread.
    public void Listen(Action show) => _wait = ThreadPool.RegisterWaitForSingleObject(_activation, (_, timedOut) => { if (!timedOut && !_stopping) show(); }, null, Timeout.Infinite, false);
    public void Dispose()
    {
        if (_disposed) return;
        if (Environment.CurrentManagedThreadId != _ownerThread)
            throw new InvalidOperationException("SingleInstance must be disposed on the mutex owner thread.");
        _disposed = true; _stopping = true;
        using var done = new ManualResetEvent(false);
        if (_wait is { } wait && wait.Unregister(done)) done.WaitOne();
        _wait = null;
        _activation.Dispose();
        _mutex.ReleaseMutex(); _mutex.Dispose();
    }
}
