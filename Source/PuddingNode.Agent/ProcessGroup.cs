using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

namespace PuddingNode.Agent;

/// <summary>Only the trusted launcher runs before containment. Never race a target's first fork.</summary>
internal sealed class ProcessGroup : IDisposable
{
    private static readonly HashSet<string> AllowedEnvironment = new(StringComparer.OrdinalIgnoreCase)
    {
        "SystemRoot", "WINDIR", "SystemDrive", "PATH", "PATHEXT", "COMSPEC", "USERPROFILE",
        "LOCALAPPDATA", "APPDATA", "TEMP", "TMP", "TMPDIR", "PROGRAMFILES", "PROGRAMFILES(X86)",
        "PROGRAMW6432", "HOME", "LANG", "USER", "USERNAME", "HOMEDRIVE", "HOMEPATH", "DOTNET_ROOT"
    };
    private readonly Process _launcher;
    private readonly LinuxScope? _scope;
    private readonly SafeFileHandle? _job;
    private readonly Lock _gate = new();
    private bool _stopped;
    public int Id => _launcher.Id;
    public Stream Input => _launcher.StandardInput.BaseStream;
    public Stream Output => _launcher.StandardOutput.BaseStream;
    public Stream Error => _launcher.StandardError.BaseStream;

    // Invoked in a fresh copy of this executable. Standard handles pass through unchanged.
    internal static int Launch(string[] args)
    {
        using var stop = new CancellationTokenSource();
        using var termination = OperatingSystem.IsLinux() ? PosixSignalRegistration.Create(PosixSignal.SIGTERM,
            context => { context.Cancel = true; stop.Cancel(); }) : null;
        if (OperatingSystem.IsLinux() && (Native.setpgid(0, 0) != 0 ||
            Native.prctl(36, 1, 0, 0, 0) != 0)) return 125; // PR_SET_CHILD_SUBREAPER per operation
        if (Console.OpenStandardInput().ReadByte() != 1) return 125;
        var info = new ProcessStartInfo(args[0]) { UseShellExecute = false };
        if (OperatingSystem.IsWindows() && args is [_, "/d", "/s", "/c", var command])
            info.Arguments = "/d /s /c \"" + command + "\"";
        else
            foreach (var arg in args.Skip(1)) info.ArgumentList.Add(arg);
        if (stop.IsCancellationRequested) return 125;
        using var target = Process.Start(info)!;
        using var cancel = stop.Token.Register(() =>
        {
            try { target.Kill(); }
            catch (InvalidOperationException) { }
        });
        target.WaitForExit();
        if (OperatingSystem.IsLinux()) LinuxScope.ReapAdopted();
        return target.ExitCode;
    }

    public ProcessGroup(string cwd, string executable, IEnumerable<string> arguments, NodeEgressGuard guard,
        IReadOnlyDictionary<string, string>? environment = null, NodeGitCommand? gitCommand = null)
    {
        var isEntry = Assembly.GetEntryAssembly() == typeof(ProcessGroup).Assembly;
        var host = isEntry ? Environment.ProcessPath! :
            Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "pudding-noded.exe" : "pudding-noded");
        var info = new ProcessStartInfo(host)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = cwd,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(ProcessGroup).Assembly.Location);
        info.ArgumentList.Add("--child");
        info.ArgumentList.Add(executable);
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        foreach (var key in info.Environment.Keys.ToArray())
            if (!AllowedEnvironment.Contains(key)) info.Environment.Remove(key);
        if (environment != null)
        {
            foreach (var (key, value) in environment)
            {
                if (key is not ("LANG" or "LC_ALL" or "TZ" or "NO_COLOR" or "TERM") ||
                    value == null || value.Length > 128 || value.Any(char.IsControl)) throw new InvalidDataException();
                info.Environment[key] = value;
            }
        }
        guard.Apply(info);
        gitCommand?.ApplyEnvironment(info);
        if (OperatingSystem.IsLinux() && Native.prctl(36, 1, 0, 0, 0) != 0) // PR_SET_CHILD_SUBREAPER
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        _launcher = Process.Start(info)!;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                _job = Native.CreateJobObjectW(0, null);
                var limits = new Native.ExtendedLimits { Basic = new() { Flags = 0x2000 | 0x8, ActiveProcesses = 128 } };
                if (_job.IsInvalid ||
                    !Native.SetInformationJobObject(_job, 9, ref limits, Marshal.SizeOf<Native.ExtendedLimits>()) ||
                    !Native.AssignProcessToJobObject(_job, _launcher.SafeHandle))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            else if (OperatingSystem.IsLinux()) _scope = LinuxScope.TryAttach(Id);
            else throw new PlatformNotSupportedException();
            Input.WriteByte(1);
            Input.Flush();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public async Task<int> WaitAsync(CancellationToken ct)
    {
        try
        {
            await _launcher.WaitForExitAsync(ct);
            return _launcher.ExitCode;
        }
        finally { Stop(); } // including descendants that retained the output pipes
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_stopped) return;
            _stopped = true;
            KillAndReap();
        }
    }

    private void KillAndReap()
    {
        _job?.Dispose(); // KILL_ON_JOB_CLOSE
        if (OperatingSystem.IsLinux())
        {
            // Give the per-launcher subreaper time to reap detached descendants too.
            if (!_launcher.HasExited)
            {
                Native.kill(Id, 15);
                _launcher.WaitForExit(1500);
            }
            _scope?.Dispose();
            if (!_launcher.HasExited) Native.kill(-Id, 9);
        }
        if (!_launcher.HasExited)
        {
            try { _launcher.Kill(); }
            catch (InvalidOperationException) { }
        }
        _launcher.WaitForExit();
        if (OperatingSystem.IsLinux())
        {
            Native.kill(-Id, 9); // also covers a cancellation during setpgid
            while (Native.waitpid(-Id, out _, 0) > 0 || Marshal.GetLastPInvokeError() == 4) { }
        }
    }

    public void Dispose()
    {
        Stop();
        _launcher.Dispose();
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct BasicLimits
        {
            public long ProcessTime, JobTime;
            public uint Flags;
            public nuint MinWorkingSet, MaxWorkingSet;
            public uint ActiveProcesses;
            public nuint Affinity;
            public uint Priority, Scheduling;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct ExtendedLimits
        {
            public BasicLimits Basic;
            public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
            public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        internal static extern SafeFileHandle CreateJobObjectW(nint attributes, string? name);
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool SetInformationJobObject(SafeFileHandle job, int type, ref ExtendedLimits limits, int size);
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
        [DllImport("libc", SetLastError = true)]
        internal static extern int setpgid(int pid, int pgid);
        [DllImport("libc", SetLastError = true)]
        internal static extern int kill(int pid, int signal);
        [DllImport("libc", SetLastError = true)]
        internal static extern int prctl(int option, nint arg2, nint arg3, nint arg4, nint arg5);
        [DllImport("libc", SetLastError = true)]
        internal static extern int waitpid(int pid, out int status, int options);
    }
}
