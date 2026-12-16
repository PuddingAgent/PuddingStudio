using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Pudding.Ptc.Windows;

[SupportedOSPlatform("windows")]
internal static unsafe class PtcNative
{
    public const int SecurityCapabilities = 0x20009, PackagePolicy = 0x2000f, HandleList = 0x20002;
    public const int TokenIsAppContainer = 29;
    public const uint Suspended = 4, NoWindow = 0x08000000, ExtendedStartup = 0x80000, UnicodeEnvironment = 0x400;
    public const uint KillOnClose = 0x2000, LimitActiveProcesses = 8, LimitProcessMemory = 0x100;

    [StructLayout(LayoutKind.Sequential)]
    public struct Startup
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, CharsX, CharsY, Fill, Flags;
        public short Show, ReservedSize;
        public nint Reserved2, Input, Output, Error, Attributes;
    }

    public struct ProcessInfo { public nint Process, Thread; public int Id, ThreadId; }
    public struct Capabilities { public nint Sid, Entries; public int Count, Reserved; }
    public struct SidAndAttributes { public nint Sid; public uint Attributes; }
    public struct Groups { public uint Count; public SidAndAttributes First; }
    [DllImport("api-ms-win-security-base-l1-2-0.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    public static extern bool DeriveCapabilitySidsFromName(string name, out nint groups, out int groupCount,
        out nint sids, out int sidCount);
    [DllImport("kernel32.dll")] public static extern nint LocalFree(nint memory);
    public struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint Priority, Scheduling;
    }

    public struct Limits
    {
        public BasicLimits Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcess, PeakJob;
    }

    public static void Check(bool ok)
    {
        if (!ok) throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern int DeriveAppContainerSidFromAppContainerName(string name, out nint sid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern int CreateAppContainerProfile(string name, string display, string description,
        nint capabilities, uint count, out nint sid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern int DeleteAppContainerProfile(string name);
    [DllImport("advapi32.dll")] public static extern nint FreeSid(nint sid);
    [DllImport("advapi32.dll", SetLastError = true)] public static extern bool OpenProcessToken(
        SafeProcessHandle process, int access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)] public static extern bool GetTokenInformation(
        SafeAccessTokenHandle token, int kind, out int value, int size, out int returned);
    [DllImport("advapi32.dll", SetLastError = true)] public static extern bool DuplicateToken(
        SafeAccessTokenHandle token, int level, out SafeAccessTokenHandle duplicate);
    [DllImport("advapi32.dll", SetLastError = true)] public static extern bool AccessCheck(
        byte[] descriptor, SafeAccessTokenHandle token, uint access, uint* mapping, byte* privileges,
        ref uint length, out uint granted, out bool allowed);
    [DllImport("advapi32.dll", SetLastError = true)] public static extern bool GetTokenInformation(
        SafeAccessTokenHandle token, int kind, byte* buffer, int size, out int returned);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern SafeFileHandle CreateJobObjectW(nint attrs, nint name);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool SetInformationJobObject(
        SafeFileHandle job, int kind, ref Limits limits, int size);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool QueryInformationJobObject(
        SafeFileHandle job, int kind, out Limits limits, int size, out int bytes);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool AssignProcessToJobObject(
        SafeFileHandle job, SafeProcessHandle process);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool InitializeProcThreadAttributeList(
        nint list, int count, int flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool UpdateProcThreadAttribute(
        nint list, int flags, nint key, void* value, nuint length, nint previous, nint size);
    [DllImport("kernel32.dll")] public static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    public static extern bool CreateProcessW(string path, char* command, nint processAttrs, nint threadAttrs,
        bool inherit, uint flags, char* environment, string cwd, ref Startup startup, out ProcessInfo info);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern uint ResumeThread(SafeFileHandle thread);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint code);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool TerminateProcess(SafeProcessHandle process, uint code);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern uint WaitForSingleObject(SafeProcessHandle process, uint ms);
}
