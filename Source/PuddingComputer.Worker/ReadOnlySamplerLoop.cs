using System.IO;
using PuddingComputer.Connection;
using PuddingComputer.Windows;

namespace PuddingComputer.Worker;

internal interface IReadOnlyWindowSamplerBackend
{
    string? CheckInteractiveDesktopBlocked();
    WindowStamp? InspectWindow(long handle, out bool visible, out bool minimized);
    string? CheckProcessIntegrity(int targetPid);
    Task<byte[]> CaptureLumaThumbnailAsync(WindowStamp window, int targetWidth, int targetHeight, CancellationToken ct);
}

internal sealed class LiveWindowsReadOnlySamplerBackend : IReadOnlyWindowSamplerBackend
{
    private readonly WindowsDesktopInput _input = new();

    public string? CheckInteractiveDesktopBlocked() => InteractiveDesktop.BlockReason();

    public WindowStamp? InspectWindow(long handle, out bool visible, out bool minimized)
    {
        var state = _input.Inspect(handle);
        visible = state.Visible;
        minimized = state.Minimized;
        if (state.Handle <= 0)
            return null;

        return new WindowStamp(
            state.Handle,
            state.ProcessId,
            state.ProcessStartTimeUtcTicks,
            state.ThreadId,
            state.Bounds,
            state.Dpi);
    }

    public string? CheckProcessIntegrity(int targetPid) => WindowAccess.Check(targetPid);

    public async Task<byte[]> CaptureLumaThumbnailAsync(WindowStamp window, int targetWidth, int targetHeight, CancellationToken ct)
    {
        var (luma, _, _) = await WindowCapture.CaptureLumaThumbnailAsync((nint)window.Handle, targetWidth, targetHeight, ct);
        return luma;
    }
}

/// <summary>
/// Strictly read-only, single-window persistent sampling loop for <c>PuddingComputer.Worker.exe --readonly-sampler</c> (§5, M4-2).
/// <para>
/// Hard safety boundaries:
/// - NEVER calls <see cref="WindowDriver"/>, <see cref="WindowConsent"/>, <see cref="WindowMessages"/>, or <c>UiaValueWriter</c>.
/// - NEVER switches foreground window and NEVER enumerates or falls back to other windows / full desktop.
/// - NEVER refreshes authorization or issues control credentials; exits immediately on grant expiry, window mismatch, or any error.
/// </para>
/// </summary>
internal static class ReadOnlySamplerLoop
{
    internal static int RunProcessMain()
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected)
            return 2;

        using var lifetimeCts = new CancellationTokenSource(TimeSpan.FromSeconds(ReadOnlySamplerProtocol.MaxProcessLifetimeSeconds));
        using var watchdog = lifetimeCts.Token.Register(() => Environment.Exit(3));

        WindowsDpiEnforcer.Declare();
        var input = Console.OpenStandardInput();
        var output = Console.OpenStandardOutput();
        return RunAsync(input, output, new LiveWindowsReadOnlySamplerBackend(), TimeProvider.System, lifetimeCts.Token)
            .GetAwaiter().GetResult();
    }

    internal static async Task<int> RunAsync(
        Stream input,
        Stream output,
        IReadOnlyWindowSamplerBackend backend,
        TimeProvider clock,
        CancellationToken ct)
    {
        ReadOnlySamplerStart start;
        try
        {
            start = await WindowProtocol.ReadAsync<ReadOnlySamplerStart>(
                input,
                ReadOnlySamplerProtocol.RequestLimit,
                ct);
        }
        catch (EndOfStreamException)
        {
            return 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await TryWriteReplyAsync(output, new ReadOnlySamplerReply(false, 0, Error: "invalid_sampler_start"), ct);
            return 0;
        }

        var thumbWidth = Math.Clamp(start.ThumbWidth, ReadOnlySamplerProtocol.MinThumbDimension, ReadOnlySamplerProtocol.MaxThumbDimension);
        var thumbHeight = Math.Clamp(start.ThumbHeight, ReadOnlySamplerProtocol.MinThumbDimension, ReadOnlySamplerProtocol.MaxThumbDimension);

        while (!ct.IsCancellationRequested)
        {
            ReadOnlySamplerCommand command;
            try
            {
                command = await WindowProtocol.ReadAsync<ReadOnlySamplerCommand>(
                    input,
                    ReadOnlySamplerProtocol.RequestLimit,
                    ct);
            }
            catch (EndOfStreamException)
            {
                return 0;
            }
            catch (OperationCanceledException)
            {
                return 0;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                await TryWriteReplyAsync(output, new ReadOnlySamplerReply(false, 0, Error: "invalid_sampler_command"), ct);
                return 0;
            }

            if (string.Equals(command.Kind, ReadOnlySamplerCommand.StopKind, StringComparison.Ordinal))
                return 0;

            if (!string.Equals(command.Kind, ReadOnlySamplerCommand.SampleKind, StringComparison.Ordinal))
            {
                await TryWriteReplyAsync(output, new ReadOnlySamplerReply(false, command.SequenceId, Error: "unsupported_command"), ct);
                return 0;
            }

            // 1. Fail-closed validation of bound window & unexpired grant (never refreshes grant).
            if (start.ApprovedWindow.Handle <= 0 || start.ApprovedWindow.Pid <= 0 || start.ApprovedWindow.Started <= 0)
            {
                await TryWriteReplyAsync(output, new ReadOnlySamplerReply(false, command.SequenceId, Error: "window_unavailable"), ct);
                return 0;
            }

            if (clock.GetUtcNow() >= start.ExpiresUtc)
            {
                await TryWriteReplyAsync(output, new ReadOnlySamplerReply(false, command.SequenceId, Error: "permission_expired"), ct);
                return 0;
            }

            if (backend.CheckInteractiveDesktopBlocked() is { } blockReason)
            {
                await TryWriteReplyAsync(output, new ReadOnlySamplerReply(false, command.SequenceId, Error: blockReason), ct);
                return 0;
            }

            WindowStamp? stamp;
            bool visible;
            bool minimized;
            try
            {
                stamp = backend.InspectWindow(start.ApprovedWindow.Handle, out visible, out minimized);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                await TryWriteReplyAsync(output, new ReadOnlySamplerReply(false, command.SequenceId, Error: "window_unavailable"), ct);
                return 0;
            }

            if (stamp is null || !visible || minimized || stamp.Started <= 0 || stamp.Pid == Environment.ProcessId)
            {
                await TryWriteReplyAsync(output, new ReadOnlySamplerReply(false, command.SequenceId, ObservedWindow: stamp, Error: "window_unavailable"), ct);
                return 0;
            }

            if (backend.CheckProcessIntegrity(stamp.Pid) is { } denial)
            {
                await TryWriteReplyAsync(output, new ReadOnlySamplerReply(false, command.SequenceId, ObservedWindow: stamp, Error: denial), ct);
                return 0;
            }

            if (!ComputerWindowSession.SameWindow(start.ApprovedWindow, stamp))
            {
                await TryWriteReplyAsync(output, new ReadOnlySamplerReply(false, command.SequenceId, ObservedWindow: stamp, Error: "window_changed"), ct);
                return 0;
            }

            // 2. Read-only single-window thumbnail capture (no PNG encode, no WindowVisual.Analyze, no foreground switch).
            byte[] luma;
            try
            {
                luma = await backend.CaptureLumaThumbnailAsync(stamp, thumbWidth, thumbHeight, ct);
            }
            catch (OperationCanceledException)
            {
                return 0;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                var err = ex is UnauthorizedAccessException ? "window_capture_denied" : "capture_failed";
                await TryWriteReplyAsync(output, new ReadOnlySamplerReply(false, command.SequenceId, ObservedWindow: stamp, Error: err), ct);
                return 0;
            }

            if (luma.Length != checked(thumbWidth * thumbHeight))
            {
                await TryWriteReplyAsync(output, new ReadOnlySamplerReply(false, command.SequenceId, ObservedWindow: stamp, Error: "invalid_thumbnail_size"), ct);
                return 0;
            }

            // 3. Re-verify window identity and grant expiry after capture before emitting reply.
            if (clock.GetUtcNow() >= start.ExpiresUtc)
            {
                await TryWriteReplyAsync(output, new ReadOnlySamplerReply(false, command.SequenceId, ObservedWindow: stamp, Error: "permission_expired"), ct);
                return 0;
            }

            var after = backend.InspectWindow(start.ApprovedWindow.Handle, out var afterVisible, out var afterMinimized);
            if (after is null || !afterVisible || afterMinimized || !ComputerWindowSession.SameWindow(start.ApprovedWindow, after))
            {
                await TryWriteReplyAsync(output, new ReadOnlySamplerReply(false, command.SequenceId, ObservedWindow: after, Error: "window_changed"), ct);
                return 0;
            }

            await WindowProtocol.WriteAsync(
                output,
                new ReadOnlySamplerReply(
                    Ok: true,
                    SequenceId: command.SequenceId,
                    ObservedWindow: after,
                    Width: thumbWidth,
                    Height: thumbHeight,
                    LumaPixels: luma),
                ReadOnlySamplerProtocol.ReplyLimit,
                ct);
        }

        return 0;
    }

    internal static byte[] DownsampleBgra32ToLuma(
        ReadOnlySpan<byte> bgraPixels,
        int sourceWidth,
        int sourceHeight,
        int targetWidth,
        int targetHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(sourceWidth));
        if (targetWidth <= 0 || targetHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(targetWidth));

        var requiredBytes = checked(sourceWidth * sourceHeight * 4);
        if (bgraPixels.Length < requiredBytes)
            throw new ArgumentException($"Expected at least {requiredBytes} BGRA bytes, got {bgraPixels.Length}.", nameof(bgraPixels));

        var luma = new byte[checked(targetWidth * targetHeight)];
        for (var ty = 0; ty < targetHeight; ty++)
        {
            var sy0 = (ty * sourceHeight) / targetHeight;
            var sy1 = Math.Max(sy0 + 1, ((ty + 1) * sourceHeight) / targetHeight);
            for (var tx = 0; tx < targetWidth; tx++)
            {
                var sx0 = (tx * sourceWidth) / targetWidth;
                var sx1 = Math.Max(sx0 + 1, ((tx + 1) * sourceWidth) / targetWidth);

                long sum = 0;
                var count = 0;
                for (var sy = sy0; sy < sy1; sy++)
                {
                    var rowOffset = sy * sourceWidth * 4;
                    for (var sx = sx0; sx < sx1; sx++)
                    {
                        var offset = rowOffset + (sx * 4);
                        var b = bgraPixels[offset];
                        var g = bgraPixels[offset + 1];
                        var r = bgraPixels[offset + 2];
                        sum += (77 * r + 150 * g + 29 * b) >> 8;
                        count++;
                    }
                }

                luma[(ty * targetWidth) + tx] = count > 0 ? (byte)(sum / count) : (byte)0;
            }
        }

        return luma;
    }

    private static async Task TryWriteReplyAsync(Stream output, ReadOnlySamplerReply reply, CancellationToken ct)
    {
        try
        {
            await WindowProtocol.WriteAsync(output, reply, ReadOnlySamplerProtocol.ReplyLimit, ct);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
        }
    }
}
