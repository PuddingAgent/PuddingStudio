using System.Buffers;
using System.Security.Cryptography;
using PuddingCode.Configuration;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.ReleaseCenter;

public sealed class ArtifactStorage(PuddingDataPaths paths)
{
    internal const long MaxBytes = 2L * 1024 * 1024 * 1024;
    private readonly string root = Path.Combine(paths.DataRoot, "artifacts");

    private static void ValidateSegment(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 180 || value.EndsWith('.') || value != value.Trim() ||
            value.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c)) ||
            value.Split('.')[0].ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL" ||
            System.Text.RegularExpressions.Regex.IsMatch(value, @"^(COM|LPT)[0-9](\.|$)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            throw ArtifactException.Invalid("文件名或工作区名称无效，请使用不含路径的名称。");
    }

    internal static string Resolve(string root, string relative)
    {
        if (!Path.IsPathFullyQualified(root) || Path.IsPathRooted(relative) || string.IsNullOrWhiteSpace(relative))
            throw ArtifactException.Invalid("请使用工作目录内的相对路径。");
        var path = root;
        foreach (var part in relative.Split('/', '\\'))
        {
            ValidateSegment(part);
            path = Path.Combine(path, part);
            if (Path.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw ArtifactException.Invalid("不支持链接文件或链接目录。");
        }
        return path;
    }

    internal string FilePath(ArtifactFile file)
    {
        if (file.StorageRelPath != $"{file.WorkspaceId}/{file.CreatedAtUtc:yyyyMM}/{file.ArtifactId}/{file.Name}" ||
            new DirectoryInfo(root).LinkTarget != null)
            throw ArtifactException.Missing();
        return Resolve(root, file.StorageRelPath);
    }

    internal FileStream Open(ArtifactFile file)
    {
        try
        {
            return new FileStream(FilePath(file), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (IOException) { throw ArtifactException.Missing(); }
    }

    internal async Task<PendingFile> StageAsync(string workspace, DateTimeOffset now, string name,
        Stream source, CancellationToken ct)
    {
        ValidateSegment(workspace);
        ValidateSegment(name);
        var id = Guid.NewGuid().ToString("N");
        var relative = $"{workspace}/{now:yyyyMM}/{id}/{name}";
        if (new DirectoryInfo(root).LinkTarget != null) throw ArtifactException.Denied();
        var target = Resolve(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var pending = new PendingFile(id, name, now, relative, target);
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int count;
            while ((count = await source.ReadAsync(buffer, ct)) > 0)
            {
                pending.Size += count;
                if (pending.Size > MaxBytes) throw new ArtifactException(413, "文件不能超过 2 GB。");
                hash.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), ct);
            }
            if (pending.Size == 0) throw ArtifactException.Invalid("请上传非空文件。");
            pending.Hash = Convert.ToHexStringLower(hash.GetHashAndReset());
            return pending;
        }
        catch
        {
            pending.Dispose();
            throw;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}

// Until the metadata transaction commits the bytes are invisible and owned by the caller.
internal sealed class PendingFile(string id, string name, DateTimeOffset created, string relative, string path) : IDisposable
{
    public string Id => id;
    public string Name => name;
    public DateTimeOffset Created => created;
    public string Relative => relative;
    public long Size { get; set; }
    public string Hash { get; set; } = "";
    public bool Committed { get; set; }

    public void Dispose()
    {
        if (Committed) return;
        File.Delete(path);
        Directory.Delete(Path.GetDirectoryName(path)!);
    }
}
