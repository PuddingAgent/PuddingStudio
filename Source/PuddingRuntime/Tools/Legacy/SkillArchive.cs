using System.Buffers;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace PuddingRuntime.Services.Skills;

internal sealed class SkillArchive(string root)
{
    internal const int MaxEntries = 4096;
    internal const int MaxFile = 64 * 1024 * 1024;
    internal const int MaxTotal = 256 * 1024 * 1024;
    private int _count;
    private long _remaining = MaxTotal;

    internal static FileStream TemporaryFile() => new(
        Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), FileMode.CreateNew,
        FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);

    internal static string Child(string parent, string name)
    {
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent)) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(name, prefix);
        if (!full.StartsWith(prefix, StringComparison.Ordinal) || full.Length == prefix.Length)
            throw new InvalidDataException("路径超出技能包目录。");
        return full;
    }

    internal static async Task ExtractAsync(Stream archive, string root, CancellationToken ct)
    {
        var writer = new SkillArchive(root);
        archive.Position = 0;
        var gzip = archive.ReadByte() == 0x1f && archive.ReadByte() == 0x8b;
        archive.Position = 0;
        if (gzip)
        {
            // 同时限制 TAR 头、扩展属性及填充的解压总量。
            await using var tar = TemporaryFile();
            await using var gz = new GZipStream(archive, CompressionMode.Decompress, leaveOpen: true);
            await CopyAsync(gz, tar, MaxTotal + MaxEntries * 2048L, ct);
            tar.Position = 0;
            using var reader = new TarReader(tar, leaveOpen: true);
            while (await reader.GetNextEntryAsync(cancellationToken: ct) is { } entry)
            {
                if (entry.EntryType is not (TarEntryType.Directory or TarEntryType.RegularFile or TarEntryType.V7RegularFile)
                    || !string.IsNullOrEmpty(entry.LinkName))
                    throw new InvalidDataException("不支持链接或特殊文件。");
                await writer.WriteAsync(entry.Name, entry.EntryType == TarEntryType.Directory, entry.Length,
                    () => entry.DataStream ?? Stream.Null, ct);
            }
        }
        else
        {
            using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
            if (zip.Entries.Count > MaxEntries) throw new InvalidDataException("条目过多。");
            foreach (var entry in zip.Entries)
            {
                var type = (entry.ExternalAttributes >> 16) & 0xf000;
                if (type is not (0 or 0x8000 or 0x4000) ||
                    (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("不支持链接或特殊文件。");
                var directory = type == 0x4000 || entry.FullName.EndsWith('/') ||
                    (entry.ExternalAttributes & (int)FileAttributes.Directory) != 0;
                await writer.WriteAsync(entry.FullName, directory, entry.Length, entry.Open, ct);
            }
        }
        if (writer._count == 0) throw new InvalidDataException("技能包为空。");
    }

    private async Task WriteAsync(string name, bool directory, long length, Func<Stream> open, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (++_count > MaxEntries || length < 0 || length > MaxFile || length > _remaining || directory && length != 0)
            throw new InvalidDataException("技能包条目数量或大小超限。");

        name = name.Replace('\\', '/');
        var offset = 0;
        while (name.AsSpan(offset).StartsWith("./", StringComparison.Ordinal)) offset += 2;
        name = name[offset..];
        if (directory && name is "" or ".") return;
        if (directory && name.EndsWith('/')) name = name[..^1];
        var parts = name.Split('/');
        if (parts.Length > 64 || parts.Any(p => p is "" or "." or ".." || p.EndsWith('.') || p.EndsWith(' ') ||
            p.Contains(':') || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            Regex.IsMatch(p, @"\A(?:con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³]) *(?:\.|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
            throw new InvalidDataException("技能包路径无效。");

        var path = Child(root, name);
        Directory.CreateDirectory(directory ? path : Path.GetDirectoryName(path)!);
        if (directory) return;

        // 仅写新建的普通文件。不恢复归档中的权限、链接或其他文件系统元数据。
        await using var input = open();
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await CopyAsync(input, file, length, ct);
        if (file.Length != length) throw new InvalidDataException("技能包文件长度不符。");
        _remaining -= length;
    }

    internal static async Task CopyAsync(Stream source, Stream target, long limit, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                if (read > limit) throw new InvalidDataException("技能包数据超限。");
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
                limit -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
