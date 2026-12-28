using System.Collections.Concurrent;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingDeliverables;
using PuddingPlatform.Data;
using static PuddingDeliverables.DeliverableLimits;

namespace PuddingPlatform.Services.Tasks;

internal sealed class TaskDeliverableArchiveService(PlatformDbContext db, DeliverableWorkspace workspace)
{
    private static readonly SemaphoreSlim Slots = new(MaxConcurrentArchives, MaxConcurrentArchives);
    private static readonly ConcurrentDictionary<string, byte> Actors = new(StringComparer.Ordinal);

    internal static IDisposable? TryAcquire(string actor)
    {
        if (!Actors.TryAdd(actor, 0)) return null;
        if (Slots.Wait(0)) return new ArchiveLease(actor);
        Actors.TryRemove(actor, out _);
        return null;
    }

    private sealed class ArchiveLease(string actor) : IDisposable
    {
        public void Dispose()
        {
            if (Actors.TryRemove(actor, out _)) Slots.Release();
        }
    }

    private sealed record PlannedEntry(string EntryName, long Length, Func<CancellationToken, ValueTask<Stream>> Open)
        : IDeliverableArchiveEntrySource
    {
        public ValueTask<Stream> OpenReadAsync(CancellationToken ct) => Open(ct);
    }

    private readonly List<PlannedEntry> _entries = [];
    private readonly HashSet<string> _visited = new(DeliverableWorkspace.PathComparer);
    private int _directories;
    internal int Count => _entries.Count;
    internal long TotalBytes { get; private set; }

    internal async Task PlanAsync(TaskDeliverableManifest manifest, string[]? itemIds, bool includeTextSummary,
        CancellationToken ct)
    {
        var ids = (itemIds ?? []).ToHashSet(StringComparer.Ordinal);
        var explicitSelection = ids.Count > 0;
        if (explicitSelection && !ids.IsSubsetOf(manifest.Items.Select(i => i.Id))) return;

        foreach (var item in manifest.Items)
        {
            ct.ThrowIfCancellationRequested();
            if (!item.Exists || (explicitSelection && !ids.Contains(item.Id))) continue;
            if (explicitSelection && item.SizeBytes > MaxDownloadBytes)
                throw new DeliverableLimitException("文件超过 200 MiB，请分批下载");
            if (!item.Downloadable) continue;
            if (item.Source == "attachment")
            {
                var comment = item.CommentId!;
                var prefix = comment[..Math.Min(8, comment.Length)];
                if (!DeliverablePathResolver.ValidSegment(prefix) || !DeliverablePathResolver.ValidSegment(item.Label))
                    throw new InvalidDataException();
                Add(new($"attachments/{prefix}_{item.Label}", item.SizeBytes!.Value,
                    token => OpenAttachmentAsync(manifest.TaskId, comment, token)));
            }
            else if (item.FullPath != null && item.Path != null)
            {
                if (item.Kind == "directory") await VisitAsync(item.FullPath, item.Path, 0, ct);
                else await FileAsync(item.FullPath, item.Path, ct);
            }
        }
        if (includeTextSummary && (!explicitSelection || Count > 0 ||
            manifest.Items.Any(i => i.Kind == "text" && ids.Contains(i.Id))))
        {
            var posts = manifest.Items.Where(i => i.Kind == "text" && !string.IsNullOrEmpty(i.Content))
                .Select(i => i.Content!).ToArray();
            if (posts.Length > 0)
            {
                var length = posts.Sum(p => (long)Encoding.UTF8.GetByteCount(p)) + 2L * (posts.Length - 1);
                Add(new("deliverables-summary.md", length, _ => ValueTask.FromResult<Stream>(new SummaryStream(posts))));
            }
        }
    }

    // Encode only the current post, without joining the entire history or buffering the ZIP.
    private sealed class SummaryStream(string[] posts) : Stream
    {
        private int _next;
        private ReadOnlyMemory<byte> _remaining;

        private int Copy(Span<byte> buffer)
        {
            if (_remaining.IsEmpty && _next < posts.Length)
            {
                _remaining = Encoding.UTF8.GetBytes(_next == 0 ? posts[_next] : "\n\n" + posts[_next]);
                _next++;
            }
            var count = Math.Min(buffer.Length, _remaining.Length);
            _remaining.Span[..count].CopyTo(buffer);
            _remaining = _remaining[count..];
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Copy(buffer.Span));
        }
        public override int Read(byte[] buffer, int offset, int count) => Copy(buffer.AsSpan(offset, count));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private void Add(PlannedEntry entry)
    {
        if (Count >= MaxArchiveEntries || entry.Length > MaxArchiveTotalBytes - TotalBytes ||
            entry.EntryName.Length > 240 || entry.EntryName.Count(c => c == '/') > MaxArchiveDepth)
            throw new DeliverableLimitException("打包超过文件数量、路径或大小上限，请分批下载");
        TotalBytes += entry.Length;
        _entries.Add(entry);
    }

    // A direct folder export must fail before writing if a visible child is unsafe or changes.
    // Task manifests keep their existing best-effort handling of missing candidates.
    internal Task PlanDirectoryAsync(ResolvedDeliverableDirectory directory, CancellationToken ct) =>
        VisitAsync(directory.FullPath, Path.GetFileName(directory.FullPath), 0, ct, strict: true);

    private async Task VisitAsync(string full, string relative, int depth, CancellationToken ct, bool strict = false)
    {
        if (!_visited.Add(full)) return;
        if (depth > MaxArchiveDepth || ++_directories > MaxArchiveEntries)
            throw new DeliverableLimitException("目录过多或嵌套过深，请分批下载");
        var (dir, _) = await workspace.DirectoryAsync(full, ct);
        if (dir == null || !DeliverableWorkspace.PathComparer.Equals(dir.FullPath, full) ||
            (relative != ".work" && DeliverableWorkspace.Hidden(dir.FullPath)))
        {
            if (strict) throw new FileNotFoundException();
            return;
        }
        foreach (var child in new DirectoryInfo(dir.FullPath).EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            if (strict && (child.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("目录包含链接，请选择普通目录");
            if (!DeliverableWorkspace.Visible(child)) continue;
            var name = $"{relative}/{child.Name}";
            if (child is DirectoryInfo) await VisitAsync(child.FullName, name, depth + 1, ct, strict);
            else await FileAsync(child.FullName, name, ct, strict);
        }
    }

    private async Task FileAsync(string full, string relative, CancellationToken ct, bool strict = false)
    {
        if (!_visited.Add(full)) return;
        var (file, _) = await workspace.OpenAsync(full, ct);
        if (file != null) await file.Stream.DisposeAsync();
        if (file == null || DeliverableWorkspace.Hidden(file.FullPath))
        {
            if (strict) throw new FileNotFoundException();
            return;
        }
        Add(new("files/" + relative, file.Length, async token =>
        {
            var (opened, _) = await workspace.OpenAsync(full, token);
            if (opened == null) throw new FileNotFoundException();
            if (opened.Length != file.Length || opened.LastWriteTimeUtc != file.LastWriteTimeUtc ||
                DeliverableWorkspace.Hidden(opened.FullPath))
            {
                await opened.Stream.DisposeAsync();
                throw new IOException("交付物已变化，请刷新后重试");
            }
            return opened.Stream;
        }));
    }

    // Keep the row lookup alive until SQLite opens a read-only handle on that exact blob.
    private async ValueTask<Stream> OpenAttachmentAsync(string taskId, string commentId, CancellationToken ct)
    {
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open) await db.Database.OpenConnectionAsync(ct);
        await using var query = connection.CreateCommand();
        query.CommandText = """
            SELECT d.rowid FROM task_post_details d JOIN task_comments c ON c.comment_id=d.comment_id
            WHERE c.workspace_id=$ws AND c.task_id=$task AND d.comment_id=$comment AND d.file_data IS NOT NULL
            """;
        query.Parameters.AddWithValue("$ws", workspace.WorkspaceId);
        query.Parameters.AddWithValue("$task", taskId);
        query.Parameters.AddWithValue("$comment", commentId);
        await using var reader = await query.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new FileNotFoundException();
        return new SqliteBlob(connection, "task_post_details", "file_data", reader.GetInt64(0), readOnly: true);
    }

    // The component validates all final names (including collision suffixes) before the first output byte,
    // then enforces each reservation again while copying to the non-seekable response stream.
    internal Task WriteAsync(Stream output, CancellationToken ct) =>
        DeliverableZipBuilder.WriteAsync(output, _entries, ct);
}
