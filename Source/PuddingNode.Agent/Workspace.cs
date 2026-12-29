using Google.Protobuf;
using System.Security.Cryptography;
using System.Text;
using PuddingNode.Protocol.V1;

namespace PuddingNode.Agent;

internal sealed class Workspace
{
    internal const int MaxFile = 1024 * 1024;
    private readonly string _root;

    public Workspace(string dataDir, Lease lease)
    {
        // The slot is reusable across leases. The lease id is only a fencing token.
        var slot = new Lease { WorkspaceId = lease.WorkspaceId, SlotId = lease.SlotId };
        var key = Convert.ToHexString(SHA256.HashData(slot.ToByteArray()));
        var spaces = Path.Combine(dataDir, "workspaces");
        CheckLink(spaces);
        _root = Path.Combine(spaces, key);
        CheckLink(_root);
        Directory.CreateDirectory(_root);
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

    public async Task<byte[]> ReadAsync(string path, CancellationToken ct)
    {
        await using var file = File.OpenRead(Resolve(path));
        var length = file.Length;
        if (length > MaxFile) throw new LimitException();
        var bytes = new byte[length];
        await file.ReadExactlyAsync(bytes, ct);
        return bytes;
    }

    public async Task WriteAsync(string path, byte[] data, CancellationToken ct)
    {
        if (data.Length > MaxFile) throw new LimitException();
        var target = Resolve(path);
        if (target == _root) throw new UnauthorizedAccessException();
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string temp = Resolve(path) + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await file.WriteAsync(data, ct);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, Resolve(path), overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    // Search by relative name. Never recurse through a junction or enumerate repository metadata.
    public List<string> List(string path, string? pattern, CancellationToken ct)
    {
        var pending = new Stack<string>();
        pending.Push(Resolve(path));
        var result = new List<string>();
        var remaining = 10000;
        var bytes = MaxFile;
        while (pending.TryPop(out var directory))
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(Resolve(Path.GetRelativePath(_root, directory))))
            {
                ct.ThrowIfCancellationRequested();
                if (--remaining < 0) throw new LimitException();
                var name = Path.GetFileName(entry);
                if (name.Equals(".git", StringComparison.OrdinalIgnoreCase)) continue;
                var attributes = File.GetAttributes(entry);
                if (attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (pattern != null && attributes.HasFlag(FileAttributes.Directory)) pending.Push(entry);
                if (pattern != null && !System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, name,
                        OperatingSystem.IsWindows())) continue;
                var relative = Path.GetRelativePath(_root, entry).Replace('\\', '/');
                if ((bytes -= Encoding.UTF8.GetByteCount(relative) + 3) < 0) throw new LimitException();
                result.Add(relative);
            }
        }
        result.Sort(StringComparer.Ordinal);
        return result;
    }
}

internal sealed class LimitException : Exception;
