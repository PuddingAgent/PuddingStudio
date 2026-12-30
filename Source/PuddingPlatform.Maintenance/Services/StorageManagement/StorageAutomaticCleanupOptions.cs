namespace PuddingPlatform.Services.StorageManagement;

/// <summary>保留期调度器的唤醒参数。实际清理周期由保留策略控制。</summary>
public sealed class StorageAutomaticCleanupOptions
{
    /// <summary>等待到期时重新读取策略的最长间隔，包括清理被禁用的情况。</summary>
    public TimeSpan EvaluationInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>启动延迟之后的首次抖动，只在没有成功记录时生效。</summary>
    public TimeSpan FirstRunJitter { get; set; } = TimeSpan.FromMinutes(Random.Shared.Next(1, 11));
}
