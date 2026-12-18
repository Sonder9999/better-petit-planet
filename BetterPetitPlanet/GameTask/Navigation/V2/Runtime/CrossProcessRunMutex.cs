using System;
using System.Threading;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

internal sealed class CrossProcessRunMutex : IDisposable
{
    private readonly ManualResetEventSlim _releaseSignal;
    private readonly Thread _holderThread;
    private int _disposed;

    private CrossProcessRunMutex(Thread holder, ManualResetEventSlim releaseSignal)
    {
        _holderThread = holder;
        _releaseSignal = releaseSignal;
    }

    public static CrossProcessRunMutex? TryAcquire(string name)
    {
        var acquired = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        bool ok = false;
        var thread = new Thread(() =>
        {
            using var mutex = new Mutex(false, name);
            try
            {
                try { ok = mutex.WaitOne(0); }
                catch (AbandonedMutexException) { ok = true; }
                acquired.Set();
                if (ok)
                {
                    release.Wait();
                    mutex.ReleaseMutex();
                }
            }
            catch { acquired.Set(); }
        }) { IsBackground = true, Name = "NavV2-CrossProcessMutex" };
        thread.Start();
        acquired.Wait();
        acquired.Dispose();
        if (!ok) { release.Dispose(); return null; }
        return new CrossProcessRunMutex(thread, release);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _releaseSignal.Set();
        _holderThread.Join(TimeSpan.FromSeconds(1));
        _releaseSignal.Dispose();
    }
}
