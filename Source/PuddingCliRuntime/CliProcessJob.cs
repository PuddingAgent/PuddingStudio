using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PuddingCliRuntime;

/// <summary>Only processes in this accepted worker's Windows Job can call its Hub endpoint.</summary>
public sealed class CliTurnClients
{
    private CliProcessJob? active;
    public IDisposable BindWorker(Process worker)
    {
        var job = new CliProcessJob(worker);
        Volatile.Write(ref active, job);
        return job;
    }
    public bool Allows(int clientPid) => Volatile.Read(ref active)?.Contains(clientPid) == true;
}

// The kernel reaps the complete process tree even if Core terminates before its finally blocks run.
internal sealed class CliProcessJob : IDisposable
{
    private readonly SafeFileHandle handle;
    public CliProcessJob(Process child)
    {
        handle = CreateJobObjectW(0, null);
        var limits = new ExtendedLimits { Basic = new() { Flags = 0x2000 } };
        if (!handle.IsInvalid && SetInformationJobObject(handle, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>())
            && AssignProcessToJobObject(handle, child.SafeHandle)) return;
        var code = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw new Win32Exception(code);
    }
    public void Dispose() => handle.Dispose();
    public bool Contains(int pid)
    {
        if (handle.IsClosed || pid <= 0) return false;
        using var client = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        try { return !client.IsInvalid && IsProcessInJob(client, handle, out var member) && member; }
        catch (ObjectDisposedException) { return false; }
    }
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] private static extern bool IsProcessInJob(SafeProcessHandle process, SafeFileHandle job, out bool result);
    [StructLayout(LayoutKind.Sequential)] private struct BasicLimits
    { public long ProcessTime, JobTime; public uint Flags; public nuint MinWorkingSet, MaxWorkingSet; public uint ActiveProcessLimit; public nuint Affinity; public uint Priority, Scheduling; }
    [StructLayout(LayoutKind.Sequential)] private struct IoCounters
    { public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes; }
    [StructLayout(LayoutKind.Sequential)] private struct ExtendedLimits
    { public BasicLimits Basic; public IoCounters Io; public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemory, PeakJobMemory; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateJobObjectW(nint attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedLimits info, uint length);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
