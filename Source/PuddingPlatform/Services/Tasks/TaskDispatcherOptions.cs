namespace PuddingPlatform.Services.Tasks;

/// <summary>TaskDispatcher 配置。</summary>
public sealed class TaskDispatcherOptions
{
    /// <summary>待验收与阻塞卡总数达到此值时缓派编码卡。0 表示关闭。</summary>
    public int MaxPendingVerificationAndBlockedWip { get; set; }

    /// <summary>扫描间隔（默认 5s）。</summary>
    public TimeSpan ScanInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>领取租约时长（默认 2min）。</summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>派发失败重试上限（达到 → dead）。</summary>
    public int MaxAttempts { get; set; } = 3;
}
