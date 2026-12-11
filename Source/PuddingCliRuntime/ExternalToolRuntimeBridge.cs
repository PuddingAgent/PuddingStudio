using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PuddingAgentRuntimeBridge;

namespace PuddingCliRuntime;

public sealed record CliWorkArea(string Directory, bool IsolatedWorktree, Func<ValueTask> Release) : IAsyncDisposable
{
    public ValueTask DisposeAsync() => Release();
}
public sealed record CliApprovalRequest(BridgeApproval Approval, string Tool, string? Note, DateTimeOffset ExpiresAt);
public interface ICliApprovalGate
{
    Task<string> RequestAsync(CliApprovalRequest request, CancellationToken ct);
}

public sealed class ScopedCliTools(BridgeTurn turn, CliWorkArea area, IReadOnlyList<string> granted, ICliApprovalGate approvals)
{
    private readonly HashSet<string> calls = new(StringComparer.Ordinal);
    public async Task<CliToolResult> ExecuteAsync(string callId, string name, JsonElement args, CancellationToken ct)
    {
        if (turn.Session.ActorId == null || string.IsNullOrWhiteSpace(callId) || callId.Length > 160 ||
            !calls.Add(callId) || !granted.Contains(name, StringComparer.Ordinal) || args.ValueKind != JsonValueKind.Object)
            return new(false, "cli.tool_denied");
        var properties = args.EnumerateObject().ToArray();
        string? note = null;
        if (name == "studio_save_note" && area.IsolatedWorktree && properties.Length == 1 &&
            properties[0].Name == "text" && properties[0].Value.ValueKind == JsonValueKind.String)
            note = properties[0].Value.GetString();
        else if (name != "studio_turn_context" || properties.Length != 0) return new(false, "cli.tool_denied");
        if (note is { Length: 0 or > 2048 }) return new(false, "cli.tool_denied");
        var approval = new BridgeApproval(turn, Guid.NewGuid().ToString("N"), callId);
        var decision = await approvals.RequestAsync(new(approval, name, note, DateTimeOffset.UtcNow.AddSeconds(45)), ct);
        ct.ThrowIfCancellationRequested();
        if (decision != "allow_once") return new(false, decision == "timeout" ? "cli.approval_timeout" : "cli.tool_denied");
        if (name == "studio_turn_context")
            return new(true, JsonSerializer.Serialize(new { turn.Session.WorkspaceId, turn.Session.AgentId, turn.Session.SessionId, turn.TaskId }));
        // The wire cannot supply a path. CreateNew also rejects a pre-existing hard link or symlink.
        var file = Path.Combine(area.Directory, "studio-note-" + ExternalToolRuntimeBridge.Key(callId) + ".txt");
        await using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(note!), ct);
        return new(true, Path.GetFileName(file));
    }
}

public sealed class ExternalToolRuntimeBridge(BridgeTurn turn, string acceptedText, CliLaunch launch,
    IReadOnlyList<string> tools, Func<CancellationToken, Task<CliWorkArea>> acquire, ICliApprovalGate approvals,
    string? rolePrompt = null, ICliPeerMailbox? peers = null)
    : IAgentRuntimeBridge
{
    private int started;
    public BridgeTurn Turn => turn;
    public BridgeCapabilities Capabilities => BridgeCapabilities.Cancellation |
        (tools.Count == 0 ? BridgeCapabilities.None : BridgeCapabilities.Tools | BridgeCapabilities.Approval);
    public static string Key(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public async IAsyncEnumerable<BridgeEvent> ExecuteAsync(BridgeInput input, [EnumeratorCancellation] CancellationToken ct)
    {
        input.ValidateFor(this);
        if (input.Text != acceptedText) throw new UnauthorizedAccessException("Input differs from accepted turn.");
        if (Interlocked.Exchange(ref started, 1) != 0) throw new InvalidOperationException("Turn already started.");
        await using var area = await acquire(ct);
        var gate = new ScopedCliTools(turn, area, tools, approvals);
        var process = new HostedCliProcess(launch with { Directory = area.Directory });
        var prompt = string.IsNullOrWhiteSpace(rolePrompt) ? input.Text : $"智能体职责\n{rolePrompt}\n\n用户消息\n{input.Text}";
        var conversation = peers is not null && turn.Origin is BridgeOrigin.UserChat
            ? new CliPeerConversation(await peers.ReadAsync(ct), turn.TurnId) : null;
        var result = await process.RunAsync(turn.OperationId, conversation?.Prepare(prompt) ?? prompt, tools, gate.ExecuteAsync, ct);
        if (result.Completed && conversation != null)
        {
            try { result = result with { Text = await conversation.DeliverAsync(result.Text!, peers!, ct) }; }
            catch (UnauthorizedAccessException) { result = new(false, null, "cli.peer_denied"); }
        }
        if (result.Completed)
            yield return new(turn, 1, BridgeEventTypes.TurnCompleted, JsonSerializer.SerializeToElement(new { reply = result.Text }));
        else
        {
            var (code, message, hint) = result.Reason switch
            {
                "cli.peer_denied" => ("cli.peer_denied", "此智能体无权向所选联系人发送私聊。", "请从当前工作区已授权的通讯录重新选择。"),
                "cli.auth_required" => ("cli.auth_required", "CLI 登录已失效。", "请在对应客户端完成登录后重新发送。"),
                "cli.access_denied" => ("cli.access_denied", "本机 CLI 无权使用所需资源。", "请确认 Core 的运行账号可使用该客户端。"),
                "cli.timeout" => ("cli.timeout", "CLI 未在时限内回复。", "请核对任务状态后重试。"),
                "cli.interrupted" => ("cli.interrupted", "CLI 执行中断，结果待核对。", "请核对上一轮操作后再发送。"),
                "cli.unavailable" or "cli.launch_failed" => ("cli.unavailable", "本机 CLI 未能启动。", "请检查已登记的安装路径。"),
                _ => ("cli.execution_failed", "CLI 未返回成功回执。", "请检查本机客户端状态。")
            };
            yield return new(turn, 1, BridgeEventTypes.TurnFailed, JsonSerializer.SerializeToElement(
                new BridgeFailure(code, message, "cli", false, hint, turn.AttemptId)));
        }
    }
}
