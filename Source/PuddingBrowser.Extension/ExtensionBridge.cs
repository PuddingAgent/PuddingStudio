using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace PuddingBrowser.Extension;

public sealed record ShareOwner(string Workspace, string Agent, string Session, string Conversation, string User);
public sealed record TabCommand(string Action, string? Ref = null, string? ExpectedPageVersion = null,
    string? Text = null, int? DeltaY = null, string? Mode = null, int? Offset = null);
public sealed record TabReply(JsonElement? Value = null, string? Error = null);

/// <summary>One explicitly shared tab per trusted conversation. No credentials or tab state on disk.</summary>
public sealed class ExtensionBridge(Func<int> getPort, TimeProvider? timeProvider = null)
{
    public const string Origin = "chrome-extension://pkbegdgmamkhnblhfmemblkidgacplkp";
    public const string Path = "/internal/browser-extension/v1";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<ShareOwner, Invitation> _pending = [];
    private readonly Dictionary<ShareOwner, SharedTab> _tabs = [];

    private sealed record Invitation(string Ticket, string Proof, DateTimeOffset Expires);

    public TabReply Pair(ShareOwner owner)
    {
        var port = getPort();
        if (port is < 1 or > 65535)
            return new(Error: "本机浏览器服务尚未启动，请打开桌面端后重试。");

        lock (_gate)
        {
            if (_tabs.ContainsKey(owner))
                return new(Error: "此对话已连接标签页。要换页，请先停止共享。");
            var now = _clock.GetUtcNow();
            foreach (var key in _pending.Where(x => x.Value.Expires <= now).Select(x => x.Key).ToArray())
                _pending.Remove(key);
            if (_pending.Count + _tabs.Count >= 32 && !_pending.ContainsKey(owner))
                return new(Error: "等待连接的对话过多，请稍后重试。");

            // Only the ticket goes to the listening port. The extension checks the other half
            // before it accepts any command (e.g. if the port has been reused after a restart).
            var invite = new Invitation(RandomPart(), RandomPart(), now.AddMinutes(2));
            _pending[owner] = invite;
            return new(JsonSerializer.SerializeToElement(new
            {
                code = $"{port}.{invite.Ticket}.{invite.Proof}",
                expiresInSeconds = 120,
                instruction = "请把连接码原样交给用户。在目标标签页打开 PuddingStudio 扩展，粘贴并确认共享。等待用户确认后再获取快照。"
            }));
        }

        static string RandomPart() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
    }

    public void Stop(ShareOwner owner)
    {
        SharedTab? tab;
        lock (_gate)
        {
            _pending.Remove(owner);
            _tabs.Remove(owner, out tab);
        }
        tab?.Stop();
    }

    public Task<TabReply> ExecuteAsync(ShareOwner owner, TabCommand command, CancellationToken ct)
    {
        SharedTab? tab;
        lock (_gate) _tabs.TryGetValue(owner, out tab);
        if (command.Action == "status")
            return Task.FromResult(new TabReply(JsonSerializer.SerializeToElement(new
            {
                connected = tab != null, canWrite = tab?.CanWrite ?? false
            })));

        var error = command.Action switch
        {
            "snapshot" or "scroll" when command.Mode is not (null or "overview" or "text" or "controls") =>
                "请选用 overview、text 或 controls 读取页面。",
            "snapshot" when command.Offset is < 0 or > 1_000_000
                || (command.Offset > 0 && command.Mode is not ("text" or "controls")) =>
                "请用 text 或 controls 和上次快照返回的位置继续读取。",
            "snapshot" => null,
            "click" or "fill" or "scroll" when string.IsNullOrWhiteSpace(command.ExpectedPageVersion)
                || command.ExpectedPageVersion.Length > 64 => "请先获取快照并使用最新页面版本。",
            "click" or "fill" when string.IsNullOrWhiteSpace(command.Ref) || command.Ref.Length > 16 =>
                "请使用最新快照中的元素编号。",
            "fill" when command.Text is null or { Length: > 4000 } => "请提供不超过 4000 个字符的填写内容。",
            "scroll" when command.DeltaY is null or 0 or < -2000 or > 2000 => "请指定滚动距离，单次最多 2000 像素。",
            "click" or "fill" or "scroll" => null,
            _ => "不支持该操作。请使用 snapshot、click、fill 或 scroll。"
        };
        if (error != null) return Task.FromResult(new TabReply(Error: error));
        if (tab == null)
            return Task.FromResult(new TabReply(Error: "此对话未连接标签页。请用 pair 获取连接码，在扩展中确认共享。"));
        if (command.Action != "snapshot" && !tab.CanWrite)
            return Task.FromResult(new TabReply(Error: "当前仅允许阅读。如需操作，请用户停止共享后重新连接并允许操作。"));

        // Forward only the fields needed by this operation, even when a caller supplied extras.
        var request = command.Action switch
        {
            "snapshot" => new TabCommand("snapshot", Mode: command.Mode, Offset: command.Offset),
            "scroll" => new TabCommand("scroll", ExpectedPageVersion: command.ExpectedPageVersion,
                DeltaY: command.DeltaY, Mode: command.Mode),
            _ => new TabCommand(command.Action, command.Ref, command.ExpectedPageVersion,
                command.Action == "fill" ? command.Text : null)
        };
        return tab.ExecuteAsync(request, ct);
    }

    /// <summary>Caller owns the socket. A rejected or interrupted connection is never resumed.</summary>
    public async Task ServeAsync(WebSocket socket, CancellationToken ct)
    {
        ShareOwner? owner = null;
        SharedTab? tab = null;
        try
        {
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct);
            handshake.CancelAfter(TimeSpan.FromSeconds(5));
            var hello = await SharedTab.ReadAsync(socket, new byte[512], handshake.Token);
            if (!hello.TryGetProperty("ticket", out var ticket) || ticket.ValueKind != JsonValueKind.String
                || !hello.TryGetProperty("write", out var write)
                || write.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return;

            Invitation? invite;
            lock (_gate)
            {
                (owner, invite) = _pending.FirstOrDefault(x => x.Value.Ticket == ticket.GetString());
                if (owner == null || invite == null || invite.Expires <= _clock.GetUtcNow()) return;
                _pending.Remove(owner);
                tab = new SharedTab(socket, write.GetBoolean());
                _tabs.Add(owner, tab);
            }

            using var lifetime = new CancellationTokenSource(Lifetime, _clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            await tab.RunAsync(invite.Proof, linked.Token);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or JsonException
            or InvalidDataException or IOException or ObjectDisposedException) { }
        finally
        {
            if (tab != null && owner != null)
            {
                lock (_gate)
                    if (_tabs.GetValueOrDefault(owner) == tab) _tabs.Remove(owner);
                tab.Stop();
            }
            else socket.Abort();
        }
    }
}
