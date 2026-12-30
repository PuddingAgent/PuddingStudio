using System.Text;
using PuddingCode.Tasks;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Services.ReleaseCenter;

internal sealed class TaskArtifactPublisher(ArtifactCatalog catalog) : ITaskArtifactPublisher
{
    public async Task<PublishedArtifact> PublishAsync(string workspace, string agent, string task, string assignment,
        string directory, PublishArtifactArgs args, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(args.Path) || string.IsNullOrWhiteSpace(directory) ||
            args.TaskId != null && args.TaskId != task || string.IsNullOrWhiteSpace(assignment) ||
            args.Path.Split('/', '\\').Any(s => s.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith(".env", StringComparison.OrdinalIgnoreCase)))
            throw ArtifactException.Invalid("请选择任务工作目录内的制成品。");
        await catalog.RequireAssignmentAsync(workspace, agent, task, assignment, ct);
        var path = ArtifactStorage.Resolve(directory, args.Path);
        if (!File.Exists(path) || new DirectoryInfo(directory).LinkTarget != null)
            throw ArtifactException.Missing();

        var user = ArtifactAccess.ForAssignment(workspace, agent);
        var head = await HeadAsync(directory, ct);
        try
        {
            await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var pending = await catalog.StageAsync(user, Path.GetFileName(path), source, ct);
            var file = await catalog.CommitAsync(user, pending,
                new(task, args.Platform, args.Version, head, ReleaseId: args.ReleaseId), ct, assignment);
            return new(file.ArtifactId, task, file.ReleaseId, file.Name, head, file.SizeBytes, file.Sha256,
                $"/api/workspaces/{Uri.EscapeDataString(workspace)}/artifacts/{file.ArtifactId}/download");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw ArtifactException.Invalid("无法读取或保存该文件，请检查文件权限和磁盘空间。");
        }
    }

    private static async Task<string?> HeadAsync(string directory, CancellationToken ct)
    {
        if (!Path.Exists(Path.Combine(directory, ".git"))) return null;
        using var output = new MemoryStream();
        try
        {
            var exit = await GateProcess.ExecuteAsync("git", directory, output, ct,
                "--no-optional-locks", "--no-replace-objects", "rev-parse", "--verify", "HEAD^{commit}");
            return exit == 0 ? Encoding.ASCII.GetString(output.ToArray()).Trim() : null;
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }
}
