using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PuddingComputer.Worker;

/// <summary>Check the effective process tokens. A child's image can have a lower integrity label than its parent.</summary>
internal static class WindowAccess
{
    private const uint QueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenIntegrityLevel = 25;
    private const int MediumIntegrity = 0x2000;

    internal static string? Check(int targetPid)
        => Reason(Integrity(Environment.ProcessId), Integrity(targetPid));

    internal static string? Reason(int? worker, int? target)
    {
        if (worker is null) return "worker_integrity_unavailable";
        if (worker < MediumIntegrity && (target == null || worker < target)) return "worker_integrity_too_low";
        if (target is null) return "target_integrity_unavailable";
        return worker < target ? "target_integrity_higher" : null;
    }

    internal static int? Integrity(int pid)
    {
        using var process = OpenProcess(QueryLimitedInformation, false, pid);
        if (process.IsInvalid || !OpenProcessToken(process, TokenQuery, out var token)) return null;
        using (token)
        {
            // TOKEN_MANDATORY_LABEL contains a SID pointer into this buffer, kept stable until the RID is read.
            using var buffer = new SafeHGlobal(256);
            if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, 256, out _)) return null;
            var sid = Marshal.ReadIntPtr(buffer.DangerousGetHandle());
            if (sid == 0 || !IsValidSid(sid)) return null;
            var count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
            return count == 0 ? null : Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)count - 1));
        }
    }

    private sealed class SafeHGlobal : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal SafeHGlobal(int size) : base(true) => SetHandle(Marshal.AllocHGlobal(size));
        protected override bool ReleaseHandle() { Marshal.FreeHGlobal(handle); return true; }
    }

    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll")] private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int type,
        SafeHGlobal data, int length, out int used);
    [DllImport("advapi32.dll")] private static extern bool IsValidSid(nint sid);
    [DllImport("advapi32.dll")] private static extern nint GetSidSubAuthorityCount(nint sid);
    [DllImport("advapi32.dll")] private static extern nint GetSidSubAuthority(nint sid, uint index);
}
