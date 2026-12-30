using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;

namespace PuddingNode.Agent;

internal sealed class HardLinkException : UnauthorizedAccessException;

/// <summary>
/// Keep every Windows ancestor open without delete sharing. Linux walks one component
/// per openat and performs all subsequent I/O relative to the pinned directory.
/// The instance data directory is the trusted anchor.
/// </summary>
internal sealed class SlotDirectory : IDisposable
{
    private readonly List<SafeFileHandle> _pins = [];
    private ulong? _device, _mount;
    private int Fd => _pins.Count == 0 ? -100 : _pins[^1].DangerousGetHandle().ToInt32(); // AT_FDCWD
    public string PathName { get; private set; }

    public SlotDirectory(string anchor, string directory, bool create = false)
    {
        PathName = anchor;
        try
        {
            if (OperatingSystem.IsLinux()) _pins.Add(OpenLinux(anchor, directory: true));
            else if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();

            foreach (var part in Path.GetRelativePath(anchor, directory).Split(Path.DirectorySeparatorChar))
            {
                if (part == ".") continue;
                CheckName(part);
                if (OperatingSystem.IsLinux())
                {
                    if (create && mkdirat(Fd, part, 0x1c0) != 0 && Marshal.GetLastPInvokeError() != 17)
                        throw new UnauthorizedAccessException();
                    _pins.Add(OpenLinux(part, directory: true));
                    PathName = $"/proc/self/fd/{Fd}";
                }
                else
                {
                    PathName = Path.Combine(PathName, part);
                    if (create) Directory.CreateDirectory(PathName);
                    _pins.Add(OpenWindows(PathName, directory: true));
                }
            }
        }
        catch { Dispose(); throw; }
    }

    private static void CheckName(string name)
    {
        if (name is "" or "." or ".." || name.IndexOfAny(['/', '\\', ':', '\0']) >= 0)
            throw new UnauthorizedAccessException();
    }

    public FileStream Read(string name)
    {
        CheckName(name);
        var handle = OperatingSystem.IsLinux() ? OpenLinux(name) : OpenWindows(Path.Combine(PathName, name));
        return new FileStream(handle, FileAccess.Read);
    }

    private void CheckTarget(string name)
    {
        try { using var file = Read(name); }
        catch (FileNotFoundException) { }
    }

    public async Task ReplaceAsync(string name, byte[] data, CancellationToken ct)
    {
        CheckTarget(name);
        string temp = $".{Guid.NewGuid():N}.tmp";
        bool linux = OperatingSystem.IsLinux();
        string path = Path.Combine(PathName, temp);
        using var handle = linux ? OpenLinux(temp, create: true) : OpenWindows(path, create: true);
        bool committed = false;
        try
        {
            await RandomAccess.WriteAsync(handle, data, 0, ct);
            ct.ThrowIfCancellationRequested();
            CheckTarget(name);
            if (linux)
            {
                // The temporary name must still refer to our single-link regular file.
                using var current = OpenLinux(temp);
                if (InspectLinux(handle, false).Inode != InspectLinux(current, false).Inode ||
                    renameat(Fd, temp, Fd, name) != 0) throw new UnauthorizedAccessException();
            }
            else
            {
                // FILE_RENAME_INFO, by the open source handle, no close/reopen window.
                var destination = Encoding.Unicode.GetBytes(Path.Combine(PathName, name));
                int offset = 2 * IntPtr.Size;
                byte[] info = new byte[offset + 4 + destination.Length];
                info[0] = 1; // ReplaceIfExists
                BitConverter.TryWriteBytes(info.AsSpan(offset), destination.Length);
                destination.CopyTo(info, offset + 4);
                if (!SetFileInformationByHandle(handle, 3, info, info.Length))
                    throw new IOException("File rename failed.", Marshal.GetLastPInvokeError());
            }
            committed = true;
        }
        finally
        {
            if (!committed)
            {
                if (linux) unlinkat(Fd, temp, 0);
                else SetFileInformationByHandle(handle, 4, [1, 0, 0, 0], 4); // FileDispositionInfo
            }
        }
    }

    private SafeFileHandle OpenLinux(string name, bool directory = false, bool create = false)
    {
        const int NoFollow = 0x20000, CloseOnExec = 0x80000, NonBlock = 0x800, DirectoryOnly = 0x10000;
        const int WriteNew = 1 | 0x40 | 0x80; // O_WRONLY | O_CREAT | O_EXCL
        int fd = openat(Fd, name, NoFollow | CloseOnExec | NonBlock |
            (directory ? DirectoryOnly : create ? WriteNew : 0), 0x180);
        if (fd < 0)
        {
            if (!create && Marshal.GetLastPInvokeError() == 2) throw new FileNotFoundException();
            throw new UnauthorizedAccessException();
        }
        var handle = new SafeFileHandle(fd, true);
        try { InspectLinux(handle, directory); return handle; }
        catch { handle.Dispose(); throw; }
    }

    private Statx InspectLinux(SafeFileHandle handle, bool directory)
    {
        // AT_EMPTY_PATH inspects this descriptor, never the name checked earlier.
        if (statx(handle, "", 0x1000, 0x17ff, out var stat) != 0 ||
            (stat.Mask & 0x105) != 0x105 || (stat.Mode & 0xf000) != (directory ? 0x4000 : 0x8000) ||
            (_device ??= stat.Device) != stat.Device || (_mount ??= stat.Mount) != stat.Mount)
            throw new UnauthorizedAccessException();
        if (!directory && stat.Links != 1) throw new HardLinkException();
        return stat;
    }

    private static SafeFileHandle OpenWindows(string path, bool directory = false, bool create = false)
    {
        const uint OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
        var handle = CreateFileW(path, create ? 0x40010000u : 0x80000000u,
            directory ? 3u : create ? 0u : 1u, 0, create ? 1u : 3u, OpenReparsePoint | (directory ? BackupSemantics : 0), 0);
        try
        {
            if (handle.IsInvalid && !create && Marshal.GetLastPInvokeError() == 2) throw new FileNotFoundException();
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
                (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) !=
                (directory ? FileAttributes.Directory : 0))
                throw new UnauthorizedAccessException();
            if (!directory && info.Links != 1) throw new HardLinkException();
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    public void Dispose()
    {
        foreach (var handle in _pins) handle.Dispose();
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Statx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(136)] public ulong Device;
        [FieldOffset(144)] public ulong Mount;
    }

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct FileInformation
    {
        [FieldOffset(0)] public FileAttributes Attributes;
        [FieldOffset(40)] public uint Links;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int openat(int dir, string name, int flags, int mode);
    [DllImport("libc", SetLastError = true)]
    private static extern int mkdirat(int dir, string name, int mode);
    [DllImport("libc", SetLastError = true)]
    private static extern int renameat(int dir, string name, int newDir, string newName);
    [DllImport("libc", SetLastError = true)]
    private static extern int unlinkat(int dir, string name, int flags);
    [DllImport("libc", SetLastError = true)]
    private static extern int statx(SafeFileHandle fd, string name, int flags, int mask, out Statx stat);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int type, byte[] data, int size);
}
