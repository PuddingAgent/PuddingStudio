using Google.Protobuf;
using System.Security.Cryptography;
using System.Text;
using PuddingNode.Protocol.V1;

namespace PuddingNode.Agent;

internal sealed class Workspace
{
    internal const int MaxFile = 1024 * 1024;
    private readonly string _anchor;
    private readonly string _root;

    public Workspace(string dataDir, Lease lease)
    {
        // The slot is reusable across leases. The lease id is only a fencing token.
        var slot = new Lease { WorkspaceId = lease.WorkspaceId, SlotId = lease.SlotId };
        var key = Convert.ToHexString(SHA256.HashData(slot.ToByteArray()));
        _anchor = Path.GetFullPath(dataDir);
        var spaces = Path.Combine(_anchor, "workspaces");
        CheckLink(spaces);
        _root = Path.Combine(spaces, key);
        CheckLink(_root);
        using var root = new SlotDirectory(_anchor, _root, create: true);
    }

    private static void CheckLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException();
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    public string Resolve(string relative)
    {
        if (Path.IsPathRooted(relative) || relative.Contains(':') || relative.Any(char.IsControl))
            throw new UnauthorizedAccessException();
        var path = _root;
        CheckLink(Path.GetDirectoryName(path)!);
        CheckLink(path);
        foreach (var segment in relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".") continue;
            if (OperatingSystem.IsWindows() && IsDevice(segment)) throw new UnauthorizedAccessException();
            if (segment == ".." || segment.EndsWith('.') || segment.EndsWith(' ') ||
                segment.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new UnauthorizedAccessException();
            path = Path.Combine(path, segment);
            CheckLink(path);
        }
        return path;
    }

    private static bool IsDevice(string segment)
    {
        string name = segment.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            name.Length == 4 && (name.StartsWith("COM") || name.StartsWith("LPT")) && "0123456789¹²³".Contains(name[3]);
    }

    // Never let Git discover a repository belonging to the node host above this slot.
    public string Repository(string directory)
    {
        var path = Resolve(directory);
        while (true)
        {
            var git = Path.Combine(path, ".git");
            CheckLink(git);
            if (Directory.Exists(git)) return path;
            if (path == _root || File.Exists(git)) throw new DirectoryNotFoundException();
            path = Path.GetDirectoryName(path)!;
        }
    }

    public async Task<byte[]> ReadAsync(string path, CancellationToken ct, int remaining = MaxFile)
    {
        var target = Resolve(path);
        if (target == _root) throw new UnauthorizedAccessException();
        using var parent = new SlotDirectory(_anchor, Path.GetDirectoryName(target)!);
        await using var file = parent.Read(Path.GetFileName(target));
        var length = file.Length;
        if (length > MaxFile || length > remaining) throw new LimitException();
        var bytes = new byte[length];
        await file.ReadExactlyAsync(bytes, ct);
        return bytes;
    }

    public async Task WriteAsync(string path, byte[] data, CancellationToken ct)
    {
        if (data.Length > MaxFile) throw new LimitException();
        var target = Resolve(path);
        if (target == _root) throw new UnauthorizedAccessException();
        using var parent = new SlotDirectory(_anchor, Path.GetDirectoryName(target)!, create: true);
        await parent.ReplaceAsync(Path.GetFileName(target), data, ct);
    }

    // Search by relative name. Enumeration stays on a pinned directory even when renamed.
    internal IEnumerable<(string Path, bool Directory)> Enumerate(string path, bool recursive, CancellationToken ct)
    {
        var pending = new Stack<string>();
        pending.Push(Resolve(path));
        var entries = 10000;
        var files = 2000;
        while (pending.TryPop(out var directory))
        {
            ct.ThrowIfCancellationRequested();
            using var pinned = new SlotDirectory(_anchor, directory);
            foreach (string entry in Directory.EnumerateFileSystemEntries(pinned.PathName))
            {
                ct.ThrowIfCancellationRequested();
                if (--entries < 0) throw new LimitException();
                var name = Path.GetFileName(entry);
                if (name.Equals(".git", StringComparison.OrdinalIgnoreCase) || name.Contains('\\')) continue;
                var attributes = File.GetAttributes(entry);
                if (attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                bool folder = attributes.HasFlag(FileAttributes.Directory);
                string full = Path.Combine(directory, name);
                if (recursive)
                {
                    if (folder)
                    {
                        if (name is "bin" or "obj" or "node_modules") continue;
                        pending.Push(full);
                    }
                    else if (--files < 0) throw new LimitException();
                }
                yield return (Path.GetRelativePath(_root, full).Replace('\\', '/'), folder);
            }
        }
    }

    public List<string> List(string path, string? pattern, CancellationToken ct)
    {
        if (pattern?.Length > 512) throw new LimitException();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(10));
        var result = new List<string>();
        var bytes = MaxFile;
        foreach (var (relative, _) in Enumerate(path, pattern != null, budget.Token))
        {
            if (pattern != null && !System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(
                    pattern, Path.GetFileName(relative), OperatingSystem.IsWindows())) continue;
            if ((bytes -= Encoding.UTF8.GetByteCount(relative) + 3) < 0) throw new LimitException();
            result.Add(relative);
        }
        result.Sort(StringComparer.Ordinal);
        return result;
    }
}

internal sealed class LimitException : Exception;
