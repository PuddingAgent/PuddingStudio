namespace PuddingRuntime.Services.Deployment;

public enum ReleaseTier
{
    L0, // 合入即可
    L1, // 仅构建和部署前端
    L2, // 合批构建、重启 Core
}

/// <summary>对仓库相对路径取最高发布级别，不访问文件系统或 Git。</summary>
public static class ReleaseTierClassifier
{
    public static ReleaseTier Classify(IEnumerable<string> changedPaths)
    {
        ArgumentNullException.ThrowIfNull(changedPaths);
        var tier = ReleaseTier.L0;
        foreach (var raw in changedPaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) return ReleaseTier.L2;
            var path = raw.Replace('\\', '/');
            while (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
            if (path.Split('/').Contains("..")) return ReleaseTier.L2;

            const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
            if (path.StartsWith("Docs/", comparison) || path.StartsWith("Tests/", comparison)
                || path.StartsWith("Tools/", comparison) || path.EndsWith(".md", comparison))
                continue;

            if (!path.StartsWith("Source/PuddingPlatformAdmin/", comparison)
                || path.EndsWith(".cs", comparison) || path.EndsWith(".csproj", comparison)
                || path.EndsWith(".props", comparison) || path.EndsWith(".targets", comparison))
                return ReleaseTier.L2;
            tier = ReleaseTier.L1;
        }
        return tier;
    }
}
