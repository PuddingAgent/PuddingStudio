using Microsoft.Win32.SafeHandles;
using Pudding.Ptc;
using PuddingCode.Abstractions;
using PuddingCode.Runtime;
using PuddingCode.Tools;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PuddingRuntime.Services;

/// <summary>One audit journal per turn. Only read-only mode attaches a file view.</summary>
internal sealed class PtcSampleLease : IPtcReadScope, IScopedSearchFiles, IDisposable
{
    private readonly List<IDisposable> _pins = [];
    private readonly Dictionary<string, SafeFileHandle> _approved = new(StringComparer.Ordinal);
    public IReadOnlyList<string> RelativePaths { get; private set; } = [];
    public string ReadText(string relativePath) => Utf8.GetString(ReadFile(_approved[relativePath]));

    private static byte[] ReadFile(SafeFileHandle handle)
    {
        long length = RandomAccess.GetLength(handle);
        if (length is < 1 or > 65536) throw new InvalidDataException();
        byte[] bytes = new byte[length];
        int offset = 0;
        while (offset < bytes.Length)
        {
            int n = RandomAccess.Read(handle, bytes.AsSpan(offset), offset);
            if (n == 0) throw new EndOfStreamException();
            offset += n;
        }
        return bytes;
    }
    private readonly string _runId;
    private readonly FileStream _journal;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    public string Root { get; }
    internal PtcSourceSnapshot? Source { get; private init; }

    internal static PtcSampleLease OpenJournal(string runId, string auditRoot) => new("", runId, auditRoot);

    internal static async Task<PtcSampleLease?> TryOpenSourceAsync(PtcExecutionOptions options, string directory,
        string runId, string auditRoot, Func<string, bool> canRead, IKeyVaultService vault, CancellationToken ct)
    {
        if (options.SampleRoot != "" || options.SampleSha256 is not { Count: 0 } ||
            !Path.IsPathFullyQualified(directory) || !Path.IsPathFullyQualified(options.CodeWorkspaceRoot) ||
            !directory.Equals(Path.TrimEndingDirectorySeparator(options.CodeWorkspaceRoot), StringComparison.OrdinalIgnoreCase))
            return null;

        PtcSourceSnapshot source;
        try
        {
            source = await PtcSourceSnapshot.CaptureAsync(directory, options.CodeDirectories, canRead,
                async (text, token) => text == await vault.StripAsync(text, token), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // Never expose a filesystem exception (including its path) to the caller.
            return null;
        }

        // Audit failures and duplicate runs are independent of the selected directories.
        var lease = new PtcSampleLease(directory, runId, auditRoot) { Source = source };
        try
        {
            lease.Write(new { phase = "opened", runId, sourceFiles = source.Paths.Count });
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    private PtcSampleLease(string root, string runId, string auditRoot)
    {
        Root = root;
        _runId = runId;
        Directory.CreateDirectory(auditRoot);
        string name = Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(runId)));
        // An existing run (including a crash with no final event) cannot be replayed.
        _journal = new FileStream(Path.Combine(auditRoot, name + ".jsonl"), FileMode.CreateNew,
            FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough);
    }

    internal static async Task<PtcSampleLease> OpenAsync(PtcExecutionOptions options, string directory,
        string runId, string auditRoot, IKeyVaultService vault, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(directory) ||
            !Path.IsPathFullyQualified(options.SampleRoot) || directory.StartsWith('\\') ||
            options.SampleSha256 is not { Count: > 0 and <= 64 } files)
            throw new InvalidDataException();
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!root.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.SampleRoot)), StringComparison.OrdinalIgnoreCase)
            || Path.GetPathRoot(root) is not { Length: 3 } drive || drive == root ||
            new DriveInfo(drive).DriveType != DriveType.Fixed)
            throw new InvalidDataException();

        var lease = new PtcSampleLease(root, runId, auditRoot);
        try
        {
            string current = drive;
            foreach (string part in Path.GetRelativePath(drive, root).Split(Path.DirectorySeparatorChar).Append("src"))
            {
                current = Path.Combine(current, part);
                lease.PinDirectory(current);
            }
            if (Directory.EnumerateFileSystemEntries(current).Take(65).Count() != files.Count)
                throw new InvalidDataException();
            foreach (var (path, digest) in files)
            {
                if (!Regex.IsMatch(path, @"\Asrc/[A-Za-z_][A-Za-z0-9_]{0,62}\.cs\z") ||
                    digest?.Length != 64)
                    throw new InvalidDataException();
                string file = Path.Combine(root, path);
                // Open the reparse point itself. Refuse links, alternate names and non-regular files.
                var handle = Pin(file, false);
                lease._pins.Add(handle);
                lease._approved.Add(path, handle);
                var bytes = ReadFile(handle);
                if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(digest, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException();
                var text = Utf8.GetString(bytes);
                if (text.Contains('\0') || text.Contains("{{vault:", StringComparison.OrdinalIgnoreCase) ||
                    text != await vault.StripAsync(text, ct)) throw new InvalidDataException();
            }
            if (Directory.EnumerateFiles(current).Any(p => !lease._approved.ContainsKey("src/" + Path.GetFileName(p))))
                throw new InvalidDataException();
            ct.ThrowIfCancellationRequested();
            lease.RelativePaths = Array.AsReadOnly(lease._approved.Keys.Order(StringComparer.Ordinal).ToArray());
            lease.Write(new { phase = "opened", runId });
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    private void PinDirectory(string path) => _pins.Add(Pin(path, true));

    private static SafeFileHandle Pin(string path, bool directory)
    {
        const uint readAttributes = 0x80, genericRead = 0x80000000, openExisting = 3,
            openReparse = 0x00200000, backupSemantics = 0x02000000;
        var handle = CreateFileW(path, directory ? readAttributes : genericRead,
            directory ? FileShare.ReadWrite : FileShare.Read, 0, openExisting, openReparse | backupSemantics, 0);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
            (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            info.Attributes.HasFlag(FileAttributes.Directory) != directory || (!directory && info.Links != 1))
        {
            handle.Dispose();
            throw new InvalidDataException();
        }
        return handle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PtcFileInformation
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint Volume, LengthHigh, LengthLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out PtcFileInformation info);

    public bool Includes(string relativePath, bool directory) =>
        Source?.Contains(relativePath, directory) ?? (directory ? relativePath == "src" : _approved.ContainsKey(relativePath));

    public bool CanRelease(string relativePath, string text) => Includes(relativePath, false) &&
        !text.Contains(Root, StringComparison.OrdinalIgnoreCase);

    public ValueTask RecordAsync(PtcReadEvent item, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (item.RunId != _runId) throw new InvalidDataException();
        Write(item);
        return ValueTask.CompletedTask;
    }

    internal void Write(object item)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { time = DateTimeOffset.UtcNow, item });
        _journal.Write(bytes);
        _journal.WriteByte((byte)'\n');
        _journal.Flush(true);
    }

    public void Dispose()
    {
        try { _journal.Dispose(); }
        finally { foreach (var pin in _pins) pin.Dispose(); }
    }
}
