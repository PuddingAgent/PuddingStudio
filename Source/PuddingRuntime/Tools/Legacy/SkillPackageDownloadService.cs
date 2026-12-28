using PuddingCode.Platform;
using PuddingCode.Security;

namespace PuddingRuntime.Services.Skills;

/// <summary>只发布完整解压的技能包。失败时不触碰已有安装。</summary>
public sealed class SkillPackageDownloadService(
    IHttpClientFactory httpClientFactory,
    ILogger<SkillPackageDownloadService> logger)
{
    internal string Root { get; init; } = "/pudding-skills";
    internal const int MaxDownloadBytes = 200 * 1024 * 1024;

    public async Task EnsureDownloadedAsync(IReadOnlyList<SkillPackageInfo> packages, CancellationToken ct = default)
    {
        foreach (var pkg in packages)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await InstallAsync(pkg, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // 预签名下载地址和底层异常可能包含敏感查询参数。
                logger.LogError("[SkillDL] 安装失败 ({Reason})", ex.GetType().Name);
            }
        }
    }

    internal async Task InstallAsync(SkillPackageInfo pkg, CancellationToken ct)
    {
        if (!SkillPackageNames.IsValidId(pkg.SkillPackageId) ||
            !SkillPackageNames.IsValidVersion(pkg.Version))
            throw new InvalidDataException("技能包名称或版本无效。");

        var uri = OutboundUrlSafetyPolicy.SkillDownload.Require(pkg.DownloadUrl);
        var root = Path.GetFullPath(Root);
        var destination = SkillArchive.Child(root, pkg.SkillPackageId);
        Directory.CreateDirectory(root);
        RejectLink(root);
        if (Directory.Exists(destination))
        {
            RejectLink(destination);
            if (Directory.EnumerateFileSystemEntries(destination).Any()) return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        using var http = httpClientFactory.CreateClient("SkillPackageDL");
        using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxDownloadBytes)
            throw new InvalidDataException("技能包下载超过限制。");

        await using var archive = SkillArchive.TemporaryFile();
        await using (var body = await response.Content.ReadAsStreamAsync(timeout.Token))
            await SkillArchive.CopyAsync(body, archive, MaxDownloadBytes, timeout.Token);

        var name = $".install-{Guid.NewGuid():N}";
        var stage = SkillArchive.Child(root, name);
        RejectLink(root);
        Directory.CreateDirectory(stage);
        try
        {
            RejectLink(stage);
            await SkillArchive.ExtractAsync(archive, stage, ct);
            ct.ThrowIfCancellationRequested();
            RejectLink(root);
            RejectLink(stage);
            if (Directory.Exists(destination))
            {
                RejectLink(destination);
                Directory.Delete(SkillArchive.Child(root, pkg.SkillPackageId), recursive: false);
            }
            Directory.Move(stage, destination);
        }
        finally
        {
            if (Directory.Exists(stage))
            {
                RejectLink(root);
                RejectLink(stage);
                Directory.Delete(SkillArchive.Child(root, name), recursive: true);
            }
        }
    }

    private static void RejectLink(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("技能包目录不能是链接。");
    }
}
