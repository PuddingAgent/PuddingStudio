namespace PuddingComputer.Windows;

/// <summary>Serialize window operations across the interactive session. Dispose on the acquiring thread.</summary>
public sealed class DesktopDispatchLock : IDisposable
{
    private readonly Mutex _mutex = new(false, @"Local\PuddingStudio.Computer.Input");
    private DesktopDispatchLock() { }

    public static DesktopDispatchLock? TryEnter()
    {
        var lease = new DesktopDispatchLock();
        try
        {
            if (lease._mutex.WaitOne(TimeSpan.FromSeconds(2))) return lease;
        }
        catch (AbandonedMutexException) { return lease; }
        lease._mutex.Dispose();
        return null;
    }

    public void Dispose()
    {
        _mutex.ReleaseMutex();
        _mutex.Dispose();
    }
}
