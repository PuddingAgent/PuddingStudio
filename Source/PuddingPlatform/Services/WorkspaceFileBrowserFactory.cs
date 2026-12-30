using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Configuration;
using PuddingDeliverables;
using PuddingPlatform.Data;
using PuddingWorkspace;
using PuddingWorkspace.Contracts;

namespace PuddingPlatform.Services;

/// <summary>每次请求重新求值工作区权限与根目录。没有项目时只认当前工作区的托管目录。</summary>
public sealed class WorkspaceFileBrowserFactory(IWorkspaceAccessQueries db, PuddingDataPaths paths, WorkspacePathValidator validator)
{
    public async Task<WorkspaceFileBrowser> OpenAsync(string workspaceId, string? actor, CancellationToken ct)
    {
        if (actor is null || !DeliverablePathResolver.ValidSegment(workspaceId)) throw Missing();
        var workspace = await WorkspaceAccessQuery.FilterAccessibleWorkspaces(db, actor)
            .Where(w => w.WorkspaceId == workspaceId && w.IsEnabled)
            .Select(w => new { w.WorkspaceId, w.ProjectBasePath }).SingleOrDefaultAsync(ct);
        if (workspace is null) throw Missing();

        var managed = string.IsNullOrWhiteSpace(workspace.ProjectBasePath);
        var root = managed ? paths.WorkspaceRoot(workspace.WorkspaceId)
            : DocumentPreviewPathPolicy.ResolveWorkspaceRoot(workspace.ProjectBasePath, validator);
        if (root is null || !DocumentPreviewPathPolicy.IsRegularPath(root, directory: true, out _))
            throw new WorkspaceException(WorkspaceErrorCodes.SourceUnavailable, "目录不可用，请检查工作区的项目目录设置");
        return new WorkspaceFileBrowser(new LocalSource(workspace.WorkspaceId, root, managed, validator));
    }

    internal static string ComputeRootId(string workspaceId, string root) => Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes(workspaceId + "\0" + root)).AsSpan(0, 16));

    private static WorkspaceException Missing() =>
        new(WorkspaceErrorCodes.NotFound, "文件或目录不存在或不可访问，请刷新文件列表");

    private sealed class LocalSource(string workspaceId, string root, bool managed, WorkspacePathValidator validator)
        : IWorkspaceFileSource
    {
        public string WorkspaceId => workspaceId;
        // 项目换绑后旧引用必须失效，不能把物理路径交给客户端当作授权依据。
        public string RootId { get; } = ComputeRootId(workspaceId, root);

        public IEnumerable<WorkspaceChild> Enumerate(string directory, CancellationToken ct)
        {
            var parent = Resolve(directory, directory: true);
            foreach (var entry in new DirectoryInfo(parent).EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if (!Visible(entry.Name, directory.Length == 0) ||
                    (!managed && validator.IsForbiddenPath(entry.FullName)) ||
                    (entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;

                var mtime = entry.LastWriteTimeUtc;
                if (entry is not FileInfo file)
                {
                    yield return new(entry.Name, true, null, mtime, false, false, null);
                    continue;
                }

                var size = file.Length;
                var media = DeliverableMediaCatalog.Classify(entry.Name);
                var text = media.IsText && size <= DocumentPreviewPathPolicy.MaxContentBytes;
                var preview = text || (media.Kind == "image" && size <= DeliverablePreview.ImageLimit)
                    || (media.Kind == "office" && size <= DeliverableLimits.MaxOoxmlFileBytes);
                yield return new(entry.Name, false, size, mtime, preview, text, Version(mtime, size));
            }
        }

        public async Task<WorkspaceText> ReadTextAsync(string path, string? versionRef, CancellationToken ct)
        {
            var full = Resolve(path, directory: false);
            if (!DeliverableMediaCatalog.Classify(path).IsText) throw Unsupported();
            await using var file = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read,
                4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (!DeliverablePathResolver.IsExpectedFile(file.SafeFileHandle, full)) throw Missing();

            var length = file.Length;
            var version = Version(File.GetLastWriteTimeUtc(file.SafeFileHandle), length);
            if (versionRef != null && versionRef != version) throw Changed();
            if (length > DocumentPreviewPathPolicy.MaxContentBytes)
                throw new WorkspaceException(WorkspaceErrorCodes.TooLarge, "文件超过 2 MiB，请在本地打开或选择较小的文件");

            var bytes = new byte[length];
            try { await file.ReadExactlyAsync(bytes, ct); }
            catch (EndOfStreamException) { throw Changed(); }
            if (version != Version(File.GetLastWriteTimeUtc(file.SafeFileHandle), file.Length) ||
                !DeliverablePathResolver.IsExpectedFile(file.SafeFileHandle, full)) throw Changed();
            try { return new(DeliverablePreview.DecodeText(bytes), version); }
            catch (DecoderFallbackException) { throw Unsupported(); }
        }

        private string Resolve(string relative, bool directory)
        {
            var full = root;
            if (relative.Length > 0)
            {
                var first = true;
                foreach (var segment in relative.Split('/'))
                {
                    if (!Visible(segment, first)) throw Missing();
                    first = false;
                }
                if (!DocumentPreviewPathPolicy.TryResolveFullPath(root, relative, out full) ||
                    (!managed && validator.IsForbiddenPath(full))) throw Missing();
            }
            if (!DocumentPreviewPathPolicy.IsRegularPath(full, directory, out _)) throw Missing();
            return full;
        }

        private bool Visible(string segment, bool atRoot) =>
            DeliverablePathResolver.ValidSegment(segment) &&
            !(managed && atRoot && segment.Equals("agents", StringComparison.OrdinalIgnoreCase));

        private static string Version(DateTime mtime, long size) => $"m{mtime.Ticks:x}-{size:x}";
        private static WorkspaceException Changed() =>
            new(WorkspaceErrorCodes.VersionConflict, "文件已更新，请重新选择引用范围");
        private static WorkspaceException Unsupported() =>
            new(WorkspaceErrorCodes.Unsupported, "请选择 UTF-8 文本、代码或 Markdown 文件");
    }
}
