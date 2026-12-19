using Pudding.Contracts.Computer;
using PuddingComputer.Connection;
using PuddingRealtimeAgent;

namespace PuddingHost.RealtimeDesktop;

/// <summary>
/// 宿主侧按窗口授权的只读采样帧源工厂（M4-2）：
/// 仅在 <see cref="RealtimeDesktopAgentOptions.EnableReadOnlySamplerExperiment"/> 显式开启时由会话中心创建；
/// 绝不调用 <see cref="ComputerWindowSession.ObserveAsync"/>、绝不签发控制凭据、绝不刷新授权。
/// </summary>
public interface IRealtimeReadOnlyFrameSourceFactory
{
    IReadOnlyWindowFrameSource Create(
        SessionBinding binding,
        CapabilityGrant grant,
        IRealtimeClock clock,
        ReadOnlySamplerOptions options);
}

/// <summary>
/// 默认宿主实现：把 <see cref="ReadOnlyWindowSamplerProcess"/> 适配为纯 BCL 叶子组件的
/// <see cref="IReadOnlyWindowFrameSource"/> 端口。
/// </summary>
public sealed class ProcessReadOnlyWindowFrameSourceFactory : IRealtimeReadOnlyFrameSourceFactory
{
    public IReadOnlyWindowFrameSource Create(
        SessionBinding binding,
        CapabilityGrant grant,
        IRealtimeClock clock,
        ReadOnlySamplerOptions options)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(grant);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(options);

        var stamp = new WindowStamp(
            binding.Window.Handle,
            binding.Window.Pid,
            binding.Window.StartedUtc.UtcTicks,
            checked((uint)Math.Max(0, binding.Window.ThreadId)),
            default(PhysicalRect),
            96);

        var start = new ReadOnlySamplerStart(
            stamp,
            grant.ExpiresAtUtc,
            options.EffectiveThumbnailWidth,
            options.EffectiveThumbnailHeight);

        return new ChannelReadOnlyWindowFrameSource(new ReadOnlyWindowSamplerProcess(start), clock);
    }
}

/// <summary>
/// 将 <see cref="IReadOnlySamplerChannel"/> 适配为 <see cref="IReadOnlyWindowFrameSource"/>：
/// 只返回短暂驻留内存的灰度缩略图，不产生快照 ID 或控制凭据，不自动切前台，出错即停。
/// </summary>
public sealed class ChannelReadOnlyWindowFrameSource : IReadOnlyWindowFrameSource, IAsyncDisposable
{
    private readonly IReadOnlySamplerChannel _channel;
    private readonly IRealtimeClock _clock;

    public ChannelReadOnlyWindowFrameSource(IReadOnlySamplerChannel channel, IRealtimeClock clock)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public async Task<ReadOnlySampleCaptureResult> CaptureThumbnailAsync(
        ReadOnlySampleFrameRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        ReadOnlySamplerReply reply;
        try
        {
            reply = await _channel.SampleAsync(request.SequenceId, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return ReadOnlySampleCaptureResult.Fail(
                ReadOnlySampleErrorKind.UnexpectedException,
                $"readonly_sampler_channel_exception:{ex.Message}");
        }

        WindowIdentity? observed = reply.ObservedWindow is { } stamp
            ? new WindowIdentity(
                stamp.Handle,
                stamp.Pid,
                new DateTimeOffset(stamp.Started, TimeSpan.Zero),
                unchecked((int)stamp.Thread))
            : null;

        if (!reply.Ok || reply.LumaPixels is null || reply.Width <= 0 || reply.Height <= 0)
        {
            return ReadOnlySampleCaptureResult.Fail(
                ClassifyError(reply.Error),
                reply.Error ?? "capture_failed",
                observed);
        }

        var frameWindow = observed ?? request.BoundWindow;
        var frame = new ThumbnailFrame(
            request.SequenceId,
            frameWindow,
            _clock.Elapsed,
            reply.Width,
            reply.Height,
            reply.LumaPixels);

        return ReadOnlySampleCaptureResult.Ok(frame, frameWindow);
    }

    public ValueTask DisposeAsync() => _channel.DisposeAsync();

    internal static ReadOnlySampleErrorKind ClassifyError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
            return ReadOnlySampleErrorKind.CaptureFailed;

        var lower = error.ToLowerInvariant();
        if (lower.Contains("permission_expired", StringComparison.Ordinal) || lower.Contains("expired", StringComparison.Ordinal))
            return ReadOnlySampleErrorKind.PermissionExpired;
        if (lower.Contains("denied", StringComparison.Ordinal) || lower.Contains("integrity", StringComparison.Ordinal))
            return ReadOnlySampleErrorKind.PermissionDenied;
        if (lower.Contains("window_changed", StringComparison.Ordinal) || lower.Contains("cross_window", StringComparison.Ordinal))
            return ReadOnlySampleErrorKind.WindowIdentityMismatch;
        if (lower.Contains("screen_locked", StringComparison.Ordinal) || lower.Contains("locked", StringComparison.Ordinal))
            return ReadOnlySampleErrorKind.ScreenLocked;
        if (lower.Contains("disconnected", StringComparison.Ordinal))
            return ReadOnlySampleErrorKind.Disconnected;
        if (lower.Contains("window_unavailable", StringComparison.Ordinal) || lower.Contains("minimized", StringComparison.Ordinal))
            return ReadOnlySampleErrorKind.WindowUnavailable;
        if (lower.Contains("foreground", StringComparison.Ordinal))
            return ReadOnlySampleErrorKind.ForegroundActivationRejected;

        return ReadOnlySampleErrorKind.CaptureFailed;
    }
}
