using System.Runtime.InteropServices;

namespace PuddingComputer.Windows;

/// <summary>The input desktop can still be opened when LockApp covers the user's windows.</summary>
public static class InteractiveDesktop
{
    private const int WtsSessionInfoEx = 25;
    private const int WtsCurrentSession = -1;
    private const uint DesktopSwitchDesktop = 0x0100;
    internal const string Locked = "desktop_locked: Windows 已锁屏，请用户在本机解锁后再继续。不要自动重试。";
    internal const string Unavailable = "desktop_unavailable: 无法确认当前 Windows 桌面可交互，请用户回到已登录的桌面后再继续。不要自动重试。";

    // Read only the header of WTSINFOEXW. Its union is 8-byte aligned because
    // WTSINFOEX_LEVEL1_W contains LARGE_INTEGER fields. No user strings are copied.
    [StructLayout(LayoutKind.Explicit)]
    internal struct SessionHeader
    {
        [FieldOffset(0)] public uint Level;
        [FieldOffset(8)] public uint SessionId;
        [FieldOffset(12)] public int State;
        [FieldOffset(16)] public int Flags;
    }

    internal static string? CheckSession(SessionHeader header) => header switch
    {
        { Level: 1, State: 0, Flags: 1 } => null, // WTSActive, WTS_SESSIONSTATE_UNLOCK
        { Level: 1, Flags: 0 } => Locked,
        _ => Unavailable
    };

    public static string? BlockReason()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10) ||
            !WTSQuerySessionInformationW(0, WtsCurrentSession, WtsSessionInfoEx, out var data, out var size))
            return Unavailable;
        try
        {
            if (data == 0 || size < Marshal.SizeOf<SessionHeader>()) return Unavailable;
            if (CheckSession(Marshal.PtrToStructure<SessionHeader>(data)) is { } reason) return reason;
        }
        finally { if (data != 0) WTSFreeMemory(data); }

        var desktop = OpenInputDesktop(0, false, DesktopSwitchDesktop);
        if (desktop == 0) return Unavailable;
        CloseDesktop(desktop);
        return null;
    }

    internal static void RequireAccess()
    {
        if (BlockReason() is { } reason) throw new InvalidOperationException(reason);
    }

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    private static extern bool WTSQuerySessionInformationW(nint server, int sessionId, int infoClass, out nint buffer, out uint size);
    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(nint buffer);
    [DllImport("user32.dll")] private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(nint desktop);
}
