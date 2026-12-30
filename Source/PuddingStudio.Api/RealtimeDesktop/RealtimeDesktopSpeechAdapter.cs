using System.Threading.Channels;
using PuddingPlatform.Services;
using PuddingSpeech;
using PuddingRealtimeAgent;

namespace PuddingHost.RealtimeDesktop;

/// <summary>
/// 复用既有 <see cref="RealtimeAudioTranscriptionService"/> 与 <see cref="IStreamingSpeechRecognizer"/> 的工厂抽象，
/// 允许宿主与测试无缝复用 <see cref="RealtimeAsrSession"/>，且不触碰普通聊天语音端点。
/// </summary>
public interface IRealtimeDesktopSpeechRecognizerFactory
{
    Task<IStreamingSpeechRecognizer> CreateRecognizerAsync(CancellationToken ct = default);
}

public sealed class PlatformRealtimeDesktopSpeechRecognizerFactory(
    RealtimeAudioTranscriptionService transcriptionService) : IRealtimeDesktopSpeechRecognizerFactory
{
    public Task<IStreamingSpeechRecognizer> CreateRecognizerAsync(CancellationToken ct = default) =>
        transcriptionService.CreateAsync(ct);
}

/// <summary>
/// 复用 <see cref="RealtimeAsrSession"/> 的单轮按住说话（PTT）流式语音桥接器（M3）：
/// <list type="bullet">
/// <item>接收 PCM16 16kHz 单声道帧与 finish / cancel 控制消息，按既有有界通道与排空协议交给 <see cref="RealtimeAsrSession"/>。</item>
/// <item>将 <see cref="RealtimeSpeechEvent"/> 翻译为纯 BCL 的 <see cref="SpeechStreamEvent"/> 回调给实时桌面会话。</item>
/// <item>改口或停止时立刻发送 cancel 并取消底层识别器，丢弃未定稿转写，不阻塞模型或 UI。</item>
/// </list>
/// </summary>
public sealed class RealtimeDesktopSpeechBridge : IAsyncDisposable
{
    private readonly Channel<RealtimeSpeechInput> _inputs = Channel.CreateUnbounded<RealtimeSpeechInput>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly CancellationTokenSource _cts;
    private readonly Task _runner;
    private readonly TaskCompletionSource _readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;
    private long _audioBytesSent;

    private RealtimeDesktopSpeechBridge(
        IStreamingSpeechRecognizer recognizer,
        Func<SpeechStreamEvent, RealtimeSpeechEvent, Task> onEvent,
        CancellationToken parentCt)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(parentCt);
        var peer = new BridgePeer(_inputs.Reader, _readyTcs, onEvent);
        _runner = Task.Run(async () =>
        {
            try
            {
                await new RealtimeAsrSession().RunAsync(peer, recognizer, _cts.Token);
            }
            catch (OperationCanceledException)
            {
                // Expected on cancel / voice correction / stop.
            }
            finally
            {
                _readyTcs.TrySetCanceled();
            }
        }, CancellationToken.None);
    }

    public Task ReadyTask => _readyTcs.Task;
    public Task Completion => _runner;
    public double SentAudioSeconds => Volatile.Read(ref _audioBytesSent) / (16000.0 * 2.0);

    public static async Task<RealtimeDesktopSpeechBridge> StartAsync(
        IStreamingSpeechRecognizer recognizer,
        Func<SpeechStreamEvent, RealtimeSpeechEvent, Task> onEvent,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(recognizer);
        ArgumentNullException.ThrowIfNull(onEvent);

        var bridge = new RealtimeDesktopSpeechBridge(recognizer, onEvent, ct);
        await bridge.ReadyTask.WaitAsync(TimeSpan.FromSeconds(10), ct);
        return bridge;
    }

    public bool TryEnqueuePcm16(byte[] pcmBytes)
    {
        if (Volatile.Read(ref _disposed) != 0 || pcmBytes.Length == 0)
            return false;

        Interlocked.Add(ref _audioBytesSent, pcmBytes.Length);
        return _inputs.Writer.TryWrite(new RealtimeSpeechInput(Audio: pcmBytes));
    }

    public bool Finish()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return false;

        return _inputs.Writer.TryWrite(new RealtimeSpeechInput(Control: "finish"));
    }

    public async Task CancelAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _inputs.Writer.TryWrite(new RealtimeSpeechInput(Control: "cancel"));
        _inputs.Writer.TryComplete();
        try { await _cts.CancelAsync(); }
        catch (ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await CancelAsync();
        try { await _runner.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch { /* Best-effort teardown */ }
        _cts.Dispose();
    }

    private sealed class BridgePeer(
        ChannelReader<RealtimeSpeechInput> reader,
        TaskCompletionSource readyTcs,
        Func<SpeechStreamEvent, RealtimeSpeechEvent, Task> onEvent) : IRealtimeSpeechPeer
    {
        public async Task<RealtimeSpeechInput?> ReceiveAsync(CancellationToken ct)
        {
            while (await reader.WaitToReadAsync(ct))
            {
                if (reader.TryRead(out var item))
                    return item;
            }
            return null;
        }

        public async Task SendAsync(RealtimeSpeechEvent message, CancellationToken ct)
        {
            switch (message.Type)
            {
                case "ready":
                    readyTcs.TrySetResult();
                    return;

                case "transcript":
                {
                    var evt = new SpeechStreamEvent(
                        SpeechEventKind.TranscriptDelta,
                        SentenceId: message.SentenceId ?? 0,
                        Text: message.Text ?? string.Empty,
                        IsFinal: message.IsFinal == true);
                    await onEvent(evt, message);
                    return;
                }

                case "completed":
                {
                    var evt = new SpeechStreamEvent(
                        SpeechEventKind.Completed,
                        Text: message.Text ?? string.Empty);
                    await onEvent(evt, message);
                    return;
                }

                case "failed":
                {
                    var evt = new SpeechStreamEvent(
                        SpeechEventKind.Failed,
                        Text: message.ConfirmedText,
                        ErrorCode: message.Code ?? "voice_failed");
                    await onEvent(evt, message);
                    return;
                }
            }
        }
    }
}
