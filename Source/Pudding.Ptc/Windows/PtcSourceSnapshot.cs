using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Pudding.Ptc;

/// <summary>A per-turn view of explicitly shared source trees. No path is reopened to serve a tool.</summary>
public sealed class PtcSourceSnapshot
{
    private const int MaxFileBytes = 512 * 1024, MaxBytes = 96 * 1024 * 1024, MaxEntries = 65536, MaxFiles = 8192;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".fs", ".vb", ".java", ".kt", ".go", ".rs", ".c", ".cpp", ".cc", ".h", ".hpp",
        ".py", ".rb", ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs", ".vue", ".svelte", ".swift", ".dart",
        ".md", ".markdown", ".txt", ".rst", ".json", ".jsonc", ".yaml", ".yml", ".toml", ".xml",
        ".csv", ".tsv", ".sql", ".html", ".htm", ".css", ".scss", ".less", ".sh", ".ps1", ".psm1",
        ".bat", ".cmd", ".sln", ".csproj", ".props", ".targets", ".ini", ".conf", ".template"
    };
    private static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "dist", "build", "out", "coverage", "target", "vendor", "packages", "node_modules",
        "__pycache__", "venv", "temp", "tmp", "config", "configuration", "data", "databases", "runtime-data",
        "memory", "agents", "logs", "profiles", "private", "keys", "vault", "secrets", "credentials", "artifacts"
    };
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Name = new(@"\A[\p{L}\p{Nd}_-][\p{L}\p{Nd}_. -]{0,119}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Restricted = new(
        @"\A(?:con|prn|aux|nul|com[0-9]|lpt[0-9])(?:\.|\z)|secret|credential|password|passwd|api[-_]?key|private[-_]?key|(?:\A|[._-])(?:env|settings|config|local|min|generated|g)(?:[._-]|\z)", Options);
    private static readonly Regex Sensitive = new(
        @"\{\{vault:|-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----|(?:api[_-]?key|password|passwd|secret|access[_-]?token|connectionstring|authorization|controltoken|private[_-]?key)[""']?\s*[:=]\s*[@$]?[""'\x60]\S|Bearer\s+[a-z0-9._~/+-]{12,}|(?:sk-|gh[pousr]_|github_pat_|AKIA|xox[baprs]-)[a-z0-9_-]{12,}",
        Options, TimeSpan.FromSeconds(1));

    private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);
    private readonly HashSet<string> _directories = new(StringComparer.Ordinal) { "." };
    private PtcSourceSnapshot() { }

    public IReadOnlyList<string> Paths { get; private set; } = [];
    public bool Contains(string path, bool directory) => directory ? _directories.Contains(path) : _files.ContainsKey(path);
    public string ReadText(string path) => _files[path];

    private static bool SafePart(string part) => Name.IsMatch(part) && !part.EndsWith('.') && !part.EndsWith(' ') &&
        !part.Contains("..", StringComparison.Ordinal) && !Excluded.Contains(part) && !Restricted.IsMatch(part);

    // Shared with the editor. Actual filesystem checks still run under pinned handles on each turn.
    public static bool IsAllowedSourceDirectory(string? dir) =>
        dir == "." || (dir is { Length: >= 1 and <= 200 } && dir.Count(c => c == '/') < 20 && dir.Split('/').All(SafePart));

    public static async Task<PtcSourceSnapshot> CaptureAsync(string root, IReadOnlyList<string> directories,
        Func<string, bool> canRead, Func<string, CancellationToken, Task<bool>> canShare, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(root) || root.StartsWith('\\') ||
            Path.GetPathRoot(root) is not { Length: 3 } drive || root == drive || Path.GetFullPath(root) != root ||
            new DriveInfo(drive).DriveType != DriveType.Fixed || directories.Count is < 1 or > 16)
            throw new InvalidDataException();

        var view = new PtcSourceSnapshot();
        int entries = 0, bytes = 0, count = 0;
        var pins = new Stack<SafeFileHandle>();
        try
        {
            string current = drive;
            foreach (var part in Path.GetRelativePath(drive, root).Split(Path.DirectorySeparatorChar))
                pins.Push(Open(current = Path.Combine(current, part), true, ancestor: true));
            var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in directories)
            {
                bool wholeRoot = dir == ".";
                if (!IsAllowedSourceDirectory(dir) || !selected.Add(dir) ||
                    selected.Any(other => other != dir && (wholeRoot || other == "." ||
                        other.StartsWith(dir + "/", StringComparison.OrdinalIgnoreCase) ||
                        dir.StartsWith(other + "/", StringComparison.OrdinalIgnoreCase))))
                    throw new InvalidDataException();
                int before = pins.Count;
                if (!wholeRoot)
                {
                    string prefix = "";
                    foreach (string part in dir.Split('/'))
                    {
                        prefix = prefix.Length == 0 ? part : prefix + "/" + part;
                        if (!canRead(prefix)) throw new UnauthorizedAccessException();
                        pins.Push(Open(Path.Combine(root, prefix), true));
                    }
                }
                await WalkAsync(wholeRoot ? "" : dir).ConfigureAwait(false);
                while (pins.Count > before) pins.Pop().Dispose();
            }
            ct.ThrowIfCancellationRequested();
            if (view._files.Count == 0) throw new InvalidDataException();
            view.Paths = Array.AsReadOnly(view._files.Keys.Order(StringComparer.Ordinal).ToArray());
            return view;
        }
        finally { while (pins.TryPop(out var pin)) pin.Dispose(); }

        async Task WalkAsync(string relative)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var entry in new DirectoryInfo(relative.Length == 0 ? root : Path.Combine(root, relative)).EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if (++entries > MaxEntries) throw new InvalidDataException();
                if (!SafePart(entry.Name) || (entry.Attributes & Forbidden) != 0) continue;
                var path = relative.Length == 0 ? entry.Name : relative + "/" + entry.Name;
                if (path.Length > 240 || path.Count(c => c == '/') > 20 || !canRead(path)) continue;
                if (entry is DirectoryInfo)
                {
                    using var pin = Open(entry.FullName, true);
                    await WalkAsync(path).ConfigureAwait(false);
                    continue;
                }
                if (!Extensions.Contains(entry.Extension)) continue;
                if (++count > MaxFiles) throw new InvalidDataException();
                string? text = Read(entry.FullName);
                if (text is null || text.Contains('\0') || text.Contains(root, StringComparison.OrdinalIgnoreCase) ||
                    Sensitive.IsMatch(text) || !await canShare(text, ct).ConfigureAwait(false)) continue;
                view._files.Add(path, text);
                for (int i = path.IndexOf('/'); i > 0; i = path.IndexOf('/', i + 1))
                    view._directories.Add(path[..i]);
            }
        }

        string? Read(string file)
        {
            using var handle = Open(file, false);
            long length = RandomAccess.GetLength(handle);
            if (length is < 1 or > MaxFileBytes) return null;
            if ((bytes += (int)length) > MaxBytes) throw new InvalidDataException();
            byte[] data = new byte[length];
            int offset = 0;
            while (offset < length)
            {
                ct.ThrowIfCancellationRequested();
                int read = RandomAccess.Read(handle, data.AsSpan(offset), offset);
                if (read == 0) throw new EndOfStreamException();
                offset += read;
            }
            try { return Utf8.GetString(data.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? data.AsSpan(3) : data); }
            catch (DecoderFallbackException) { return null; }
        }
    }

    private const FileAttributes Forbidden = FileAttributes.ReparsePoint | FileAttributes.Device |
        FileAttributes.Hidden | FileAttributes.System | FileAttributes.Offline;

    // Refuse links, alternate names, redirected ancestors and concurrent writers. Read from this exact handle.
    private static SafeFileHandle Open(string path, bool directory, bool ancestor = false)
    {
        const uint attributes = 0x80, read = 0x80000000, existing = 3, openReparse = 0x00200000, backup = 0x02000000;
        var handle = CreateFileW(path, directory ? attributes : read, directory ? FileShare.ReadWrite : FileShare.Read,
            0, existing, openReparse | backup, 0);
        try
        {
            var resolved = new StringBuilder(path.Length + 8);
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
                (info.Attributes & (ancestor ? Forbidden & ~FileAttributes.Hidden : Forbidden)) != 0 ||
                info.Attributes.HasFlag(FileAttributes.Directory) != directory ||
                (!directory && info.Links != 1) ||
                GetFinalPathNameByHandleW(handle, resolved, (uint)resolved.Capacity, 0) == 0 ||
                !resolved.ToString().Equals(@"\\?\" + Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Information
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint Volume, LengthHigh, LengthLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security,
        uint creation, uint flags, nint template);
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out Information info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint size, uint flags);
}
