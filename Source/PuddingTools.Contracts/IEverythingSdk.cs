namespace PuddingCode.Tools;

public interface IEverythingSdk
{
    bool IsAvailable(out string? error);
    Task<EverythingQueryResult> QueryAsync(EverythingQueryRequest request, CancellationToken ct);
}

public sealed record EverythingQueryRequest(string Directory, string Pattern, int MaxResults)
{
    public const int MaxResultsCeiling = 500;
}

// ADR-089 U0-S3：IsCompleteManifest 供测试桩/未来 SDK 自证清单完整；真实 SDK
// 无该出口，恒为 false → 上层必须差分补足（设计 L100：覆盖和时效不可验证时补充现有文件枚举）。
public sealed record EverythingQueryResult(IReadOnlyList<EverythingQueryItem> Items, bool IsCompleteManifest = false);

public sealed record EverythingQueryItem(string FullPath);
