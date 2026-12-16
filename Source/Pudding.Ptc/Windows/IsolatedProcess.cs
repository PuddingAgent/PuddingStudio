using Microsoft.Win32.SafeHandles;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Security.AccessControl;
using static Pudding.Ptc.Windows.PtcNative;

namespace Pudding.Ptc.Windows;

/// <summary>One execution, one verified LPAC token, one job. No ambient process handles or credentials.</summary>
[SupportedOSPlatform("windows")]
internal sealed class IsolatedProcess : IPtcWire
{
    private readonly AnonymousPipeServerStream _input = new(PipeDirection.Out, HandleInheritability.Inheritable);
    private readonly AnonymousPipeServerStream _output = new(PipeDirection.In, HandleInheritability.Inheritable);
    private readonly AnonymousPipeServerStream _errors = new(PipeDirection.In, HandleInheritability.Inheritable);
    private readonly SafeFileHandle _job = CreateJobObjectW(0, 0);
    private readonly TcpListener _probe = new(IPAddress.Loopback, 0);
    private readonly string _package;
    private FileStream? _pinnedExe, _pinnedScript;
    private SafeProcessHandle? _process;
    private string? _profile;

    internal int Id { get; private set; }
    internal Limits ReadLimits()
    {
        Check(QueryInformationJobObject(_job, 9, out var limits, Marshal.SizeOf<Limits>(), out _));
        return limits;
    }
    internal string StartupError()
    {
        using var reader = new StreamReader(_errors);
        char[] text = new char[2048];
        int length = reader.ReadBlock(text, 0, text.Length);
        Check(GetExitCodeProcess(_process!, out var code));
        return $"Exit 0x{code:x8}, {new string(text, 0, length)}";
    }

    private IsolatedProcess(string package) => _package = package;

    internal static IsolatedProcess Start(string package, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var worker = new IsolatedProcess(package);
        try
        {
            worker.ConfigureJob();
            for (int slot = 0; slot < PtcPackage.Capacity; slot++)
            {
                var name = PtcPackage.Identity(package, slot);
                int hr = CreateAppContainerProfile(name, name, "PTC Worker", 0, 0, out var sid);
                if (hr == unchecked((int)0x800700b7)) continue; // Occupied. Never reuse or remove another profile.
                Marshal.ThrowExceptionForHR(hr);
                worker._profile = name;
                try { worker.Launch(sid); }
                finally { FreeSid(sid); }
                return worker;
            }
            throw new InvalidOperationException("Worker slots unavailable.");
        }
        catch { worker.Dispose(); throw; }
    }

    private void ConfigureJob()
    {
        Check(!_job.IsInvalid);
        var limits = new Limits
        {
            Basic = new() { Flags = KillOnClose | LimitActiveProcesses | LimitProcessMemory, ActiveProcessLimit = 1 },
            ProcessMemory = 256 * 1024 * 1024
        };
        Check(SetInformationJobObject(_job, 9, ref limits, Marshal.SizeOf<Limits>()));
        var actual = ReadLimits();
        if ((actual.Basic.Flags & limits.Basic.Flags) != limits.Basic.Flags ||
            actual.Basic.ActiveProcessLimit != 1 || actual.ProcessMemory != limits.ProcessMemory)
            throw new InvalidOperationException("Worker job limits were not applied.");
    }

    private unsafe void Launch(nint sid)
    {
        if (Directory.EnumerateFileSystemEntries(_package).Count() != 2 ||
            (File.GetAttributes(_package) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Expected a private worker package.");
        var exe = Path.Combine(_package, "node.exe");
        var script = Path.Combine(_package, "worker.cjs");
        if (((File.GetAttributes(exe) | File.GetAttributes(script)) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Worker files must not be links.");
        _pinnedExe = File.OpenRead(exe);
        _pinnedScript = File.OpenRead(script);
        PtcPackage.Verify(_pinnedExe, _pinnedScript);
        nuint bytes = 0;
        InitializeProcThreadAttributeList(0, 3, 0, ref bytes);
        if (bytes == 0) throw new InvalidOperationException("Missing startup attributes.");
        var attributes = (nint)NativeMemory.Alloc(bytes);
        var initialized = false;
        nint groups = 0, capsArray = 0;
        int groupCount = 0, capCount = 0;
        try
        {
            Check(initialized = InitializeProcThreadAttributeList(attributes, 3, 0, ref bytes));
            // libuv initializes Winsock at startup and needs read access to its registration.
            // No Internet, private-network, COM or device capabilities.
            Check(DeriveCapabilitySidsFromName("registryRead", out groups, out groupCount, out capsArray, out capCount));
            if (capCount != 1) throw new InvalidOperationException("Unexpected registry capability.");
            var registry = new SidAndAttributes { Sid = Marshal.ReadIntPtr(capsArray), Attributes = 4 };
            var caps = new Capabilities { Sid = sid, Entries = (nint)(&registry), Count = 1 };
            int optOut = 1; // PROCESS_CREATION_ALL_APPLICATION_PACKAGES_OPT_OUT
            nint* handles = stackalloc nint[]
            {
                _input.ClientSafePipeHandle.DangerousGetHandle(),
                _output.ClientSafePipeHandle.DangerousGetHandle(),
                _errors.ClientSafePipeHandle.DangerousGetHandle()
            };
            Check(UpdateProcThreadAttribute(attributes, 0, SecurityCapabilities, &caps, (nuint)sizeof(Capabilities), 0, 0));
            Check(UpdateProcThreadAttribute(attributes, 0, PackagePolicy, &optOut, sizeof(int), 0, 0));
            Check(UpdateProcThreadAttribute(attributes, 0, HandleList, handles, (nuint)(3 * sizeof(nint)), 0, 0));
            var startup = new Startup
            {
                Size = sizeof(Startup), Flags = 0x100, Attributes = attributes,
                Input = handles[0], Output = handles[1], Error = handles[2]
            };
            // Local-only canary. A successful connection means the worker must never receive a program.
            _probe.Start(1);
            int port = ((IPEndPoint)_probe.LocalEndpoint).Port;
            var args = $"\"node.exe\" --no-warnings --permission --preserve-symlinks-main --max-old-space-size=64 worker.cjs {port}".ToCharArray();
            var commandLine = new char[args.Length + 1];
            args.CopyTo(commandLine, 0);
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var temp = Path.Combine(local, "Packages", _profile!, "TempState");
            var environment = $"LOCALAPPDATA={local}\0SystemRoot={windows}\0TEMP={temp}\0TMP={temp}\0USERPROFILE={profile}\0windir={windows}\0\0";
            ProcessInfo info;
            fixed (char* command = commandLine)
            fixed (char* env = environment)
                Check(CreateProcessW(exe, command, 0, 0, true,
                    Suspended | NoWindow | ExtendedStartup | UnicodeEnvironment, env, _package, ref startup, out info));

            _process = new SafeProcessHandle(info.Process, true);
            using var thread = new SafeFileHandle(info.Thread, true);
            Id = info.Id;
            _input.DisposeLocalCopyOfClientHandle();
            _output.DisposeLocalCopyOfClientHandle();
            _errors.DisposeLocalCopyOfClientHandle();
            Check(AssignProcessToJobObject(_job, _process));
            Check(OpenProcessToken(_process, 8 | 2, out var token)); // TOKEN_QUERY | TOKEN_DUPLICATE
            using (token)
            {
                Check(GetTokenInformation(token, TokenIsAppContainer, out var value, sizeof(int), out _));
                if (value != 1) throw new InvalidOperationException("Worker has no AppContainer.");
                var identity = new SecurityIdentifier(sid);
                byte* buffer = stackalloc byte[512];
                Check(GetTokenInformation(token, 31, buffer, 512, out _)); // TokenAppContainerSid
                if (!identity.Equals(new SecurityIdentifier(*(nint*)buffer)))
                    throw new InvalidOperationException("Unexpected worker identity.");
                Check(GetTokenInformation(token, 30, buffer, 512, out _)); // TokenCapabilities
                var actual = (Groups*)buffer;
                if (actual->Count != 1 || !new SecurityIdentifier(registry.Sid).Equals(new SecurityIdentifier(actual->First.Sid)))
                    throw new InvalidOperationException("Unexpected worker capabilities.");
                Check(DuplicateToken(token, 1, out var query));
                using (query)
                {
                    // Check the effective access difference. Class 46 can return ERROR_INVALID_PARAMETER.
                    bool CanRead(string packageSid)
                    {
                        var sd = new RawSecurityDescriptor($"O:SYG:SYD:(A;;0x1;;;WD)(A;;0x1;;;{packageSid})");
                        var bytes = new byte[sd.BinaryLength];
                        sd.GetBinaryForm(bytes, 0);
                        uint* map = stackalloc uint[] { 1, 2, 4, 7 };
                        byte* privileges = stackalloc byte[512];
                        uint length = 512;
                        Check(AccessCheck(bytes, query, 1, map, privileges, ref length, out var granted, out var allowed));
                        return allowed && granted == 1;
                    }
                    if (!CanRead(identity.Value) || CanRead("S-1-15-2-1"))
                        throw new InvalidOperationException("Worker access check failed.");
                }
            }
            Check(ResumeThread(thread) == 1);
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(attributes);
            NativeMemory.Free((void*)attributes);
            ReleaseSids(groups, groupCount);
            ReleaseSids(capsArray, capCount);
        }
    }

    private static void ReleaseSids(nint array, int count)
    {
        if (array == 0) return;
        for (var i = 0; i < count; i++) LocalFree(Marshal.ReadIntPtr(array, i * IntPtr.Size));
        LocalFree(array);
    }

    private bool _ready;
    public async Task<System.Text.Json.JsonElement> ReadAsync(CancellationToken ct)
    {
        var frame = await PtcProtocol.ReadAsync(_output, ct).ConfigureAwait(false);
        if (!_ready)
        {
            if (_probe.Pending()) throw new InvalidDataException("Network isolation is unavailable.");
            _probe.Stop();
            _ready = true;
        }
        return frame;
    }
    public Task WriteAsync(object message, CancellationToken ct) => PtcProtocol.WriteAsync(_input, message, ct);
    public void Stop() => _job.Dispose();

    public void Dispose()
    {
        Stop();
        if (_process is not null)
        {
            if (WaitForSingleObject(_process, 0) != 0)
                TerminateProcess(_process, 1); // Also covers a suspended process that could not join the job.
            if (WaitForSingleObject(_process, 3000) != 0)
                throw new InvalidOperationException("Worker cleanup was not confirmed.");
            _process.Dispose();
            _process = null;
        }
        _input.Dispose();
        _output.Dispose();
        _errors.Dispose();
        _pinnedExe?.Dispose();
        _pinnedScript?.Dispose();
        _probe.Stop();
        if (_profile is { } name)
        {
            _profile = null;
            Marshal.ThrowExceptionForHR(DeleteAppContainerProfile(name));
        }
    }
}
