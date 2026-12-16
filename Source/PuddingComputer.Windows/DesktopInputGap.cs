using System.Runtime.InteropServices;

namespace PuddingComputer.Windows;

/// <summary>Wait up to three seconds for half a second of desktop quiet. Windows ticks wrap at 32 bits.</summary>
public static class DesktopInputGap
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput { public uint Size, Tick; }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInput input);

    public static uint? LastTick()
    {
        var input = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        return GetLastInputInfo(ref input) ? input.Tick : null;
    }

    public static bool Wait(CancellationToken ct) => Wait(() => Environment.TickCount64, LastTick,
        ms => { if (ct.WaitHandle.WaitOne(ms)) ct.ThrowIfCancellationRequested(); }, ct);

    internal static bool Wait(Func<long> clock, Func<uint?> sample, Action<int> delay, CancellationToken ct)
    {
        long deadline = clock() + 3000;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (sample() is not { } tick) return false;
            long now = clock();
            long idle = unchecked((uint)now - tick);
            if (idle >= 500 && now - idle + 500 <= deadline) return true;
            if (now >= deadline) return false;
            delay((int)Math.Min(deadline - now, 500 - idle));
        }
    }
}
