using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using PuddingAgentRuntimeBridge;
using PuddingAgentHub.Contracts;

namespace PuddingCliRuntime;

public enum CliTaskExecutionMode { None, ReadOnly, Worktree }

public sealed record CliWorkArea(string Directory, bool IsolatedWorktree, Func<ValueTask> Release) : IAsyncDisposable
{
    public CliTaskExecutionMode TaskMode { get; init; }
    public string? Branch { get; init; }
    public ValueTask DisposeAsync() => Release();
}
public sealed record CliDirectoryListing(string Path, string WorkingDirectory);
public sealed record CliFileRead(string Path, string WorkingDirectory, bool ExplicitFile);
public sealed record CliNativeToolReview(string Category, string ToolName, string? Path, string? Command, string WorkingDirectory, bool NativePeer = false);
public sealed record CliApprovalRequest(BridgeApproval Approval, string Tool, string? Note, DateTimeOffset ExpiresAt)
{
    // Set only after validating a literal listing. Never infer permissions from
    // a localized tool title, a user-facing description or a CLI display string.
    public CliDirectoryListing? DirectoryListing { get; init; }
    public CliFileRead? FileRead { get; init; }
    public CliNativeToolReview? NativeTool { get; init; }
    public Action<string>? OnComment { get; init; }
}
public interface ICliApprovalGate
{
    Task<string> RequestAsync(CliApprovalRequest request, CancellationToken ct);
}

public sealed class ScopedCliTools(BridgeTurn turn, CliWorkArea area, IReadOnlyList<string> granted, ICliApprovalGate approvals,
    string? directoryPrompt = null, string? sessionDirectory = null, bool allowDelegationReadOnly = false, bool allowPeerNativeTools = false)
{
    private readonly HashSet<string> calls = new(StringComparer.Ordinal);
    private bool ReadOnlyOriginAllowed => turn.Origin is BridgeOrigin.UserChat ||
        (allowDelegationReadOnly && turn.Origin is BridgeOrigin.AgentDelegation);
    private bool ExplicitPath(string path)
    {
        // Only the accepted message can explicitly name the path. Never use the
        // assembled prompt (which includes history, peer messages and tool data).
        if (directoryPrompt == null || turn.Session.ProviderId != "cli:antigravity" ||
            !ReadOnlyOriginAllowed || path.Length is < 3 or > 512 ||
            !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] is not ('\\' or '/') ||
            path[2..].Any(c => !char.IsLetterOrDigit(c) && c is not ('\\' or '/' or '-' or '_' or ' ' or '.')) ||
            path.Split('\\', '/').Any(part => part.EndsWith('.') || part.EndsWith(' '))) return false;
        var message = directoryPrompt.Replace('/', '\\');
        var literal = path.Replace('/', '\\');
        var at = message.IndexOf(literal, StringComparison.OrdinalIgnoreCase);
        if (at < 0 || at > 0 && !char.IsWhiteSpace(message[at - 1]) && !"，。！？、,!?：:\"'（(【".Contains(message[at - 1])
            && char.IsAscii(message[at - 1])) return false;
        var end = at + literal.Length;
        return end == message.Length || char.IsWhiteSpace(message[end]) || "，。！？、,!?\"'）)】".Contains(message[end]);
    }

    public async Task<CliToolResult> ExecuteAsync(string callId, string name, JsonElement args, CancellationToken ct)
    {
        if (turn.Session.ActorId == null || string.IsNullOrWhiteSpace(callId) || callId.Length > 160 ||
            !calls.Add(callId) || args.ValueKind != JsonValueKind.Object)
            return new(false, "cli.tool_denied");
        var properties = args.EnumerateObject().ToArray();
        var approval = new BridgeApproval(turn, Guid.NewGuid().ToString("N"), callId);
        if (name == "studio_native_tool")
        {
            var nativePeer = allowPeerNativeTools && turn.Origin is BridgeOrigin.AgentDelegation;
            // Even denied assignment requests reach the live gate for audit.
            var assignment = turn.Origin is BridgeOrigin.TaskAssignment;
            if (turn.Origin is not BridgeOrigin.UserChat && !nativePeer && !assignment)
                return new(false, "当前轮次未获准调用本机工具。");
            var category = args.TryGetProperty("category", out var cProp) && cProp.ValueKind == JsonValueKind.String
                ? cProp.GetString() ?? "other" : "other";
            var toolName = args.TryGetProperty("toolName", out var tProp) && tProp.ValueKind == JsonValueKind.String
                ? tProp.GetString() ?? "tool" : "tool";
            var targetPath = args.TryGetProperty("path", out var pProp) && pProp.ValueKind == JsonValueKind.String
                ? pProp.GetString() : null;
            var command = args.TryGetProperty("command", out var cmdProp) && cmdProp.ValueKind == JsonValueKind.String
                ? cmdProp.GetString() : null;
            var verdict = await approvals.RequestAsync(new(approval, toolName, null, DateTimeOffset.UtcNow.AddSeconds(15))
            {
                NativeTool = new(category, toolName, targetPath, command, sessionDirectory ?? area.Directory, nativePeer)
            }, ct);
            ct.ThrowIfCancellationRequested();
            if (verdict == "allow_once" && (!assignment || area.TaskMode != CliTaskExecutionMode.None))
                return new(true, "allow_once");
            var reason = verdict.StartsWith("deny:", StringComparison.Ordinal)
                ? verdict["deny:".Length..]
                : "安全边界拦截：本次本机工具操作未获放行，请改用安全方式继续。";
            return new(false, reason);
        }
        if (name == "studio_list_directory" && properties.Length == 1 && properties[0].Name == "path" &&
            properties[0].Value.ValueKind == JsonValueKind.String && properties[0].Value.GetString() is { } path &&
            ExplicitPath(path))
        {
            var verdict = await approvals.RequestAsync(new(approval, "查看目录", null, DateTimeOffset.UtcNow.AddSeconds(45))
            {
                DirectoryListing = new(path, sessionDirectory ?? area.Directory)
            }, ct);
            ct.ThrowIfCancellationRequested();
            return verdict == "allow_once" ? new(true, "allow_once") :
                new(false, verdict == "timeout" ? "cli.approval_timeout" : "cli.approval_denied");
        }
        if (name == "studio_read_file")
        {
            if (directoryPrompt == null || !ReadOnlyOriginAllowed ||
                turn.Session.ProviderId != "cli:antigravity" || properties.Length != 1 || properties[0].Name != "path" ||
                properties[0].Value.ValueKind != JsonValueKind.String || properties[0].Value.GetString() is not { } readPath ||
                !IsProjectTextPath(readPath)) return new(false, "cli.read_denied");
            var verdict = await approvals.RequestAsync(new(approval, "读取项目文件", null, DateTimeOffset.UtcNow.AddSeconds(45))
            {
                FileRead = new(readPath, sessionDirectory ?? area.Directory, ExplicitPath(readPath))
            }, ct);
            ct.ThrowIfCancellationRequested();
            return verdict switch
            {
                "allow_once" => new(true, "allow_once"),
                "timeout" => new(false, "cli.read_timeout"),
                "outside_project" => new(false, "cli.read_scope"),
                _ => new(false, "cli.read_denied")
            };
        }
        if (turn.Origin is BridgeOrigin.TaskAssignment or BridgeOrigin.TaskDiscussion || !granted.Contains(name, StringComparer.Ordinal)) return new(false, "cli.tool_denied");
        string? note = null;
        if (name == "studio_save_note" && area.IsolatedWorktree && properties.Length == 1 &&
            properties[0].Name == "text" && properties[0].Value.ValueKind == JsonValueKind.String)
            note = properties[0].Value.GetString();
        else if (name != "studio_turn_context" || properties.Length != 0) return new(false, "cli.tool_denied");
        if (note is { Length: 0 or > 2048 }) return new(false, "cli.tool_denied");
        string? approvalComment = null;
        var decision = await approvals.RequestAsync(new(approval, name, note, DateTimeOffset.UtcNow.AddSeconds(45))
            { OnComment = text => approvalComment = text }, ct);
        string WithComment(string result) => string.IsNullOrWhiteSpace(approvalComment) ? result
            : JsonSerializer.Serialize(new { result, approvalComment });
        ct.ThrowIfCancellationRequested();
        if (decision != "allow_once") return new(false, WithComment(decision == "timeout" ? "cli.approval_timeout" : "cli.tool_denied"));
        if (name == "studio_turn_context")
            return new(true, WithComment(JsonSerializer.Serialize(new { turn.Session.WorkspaceId, turn.Session.AgentId, turn.Session.SessionId, turn.TaskId })));
        // The wire cannot supply a path. CreateNew also rejects a pre-existing hard link or symlink.
        var file = Path.Combine(area.Directory, "studio-note-" + ExternalToolRuntimeBridge.Key(callId) + ".txt");
        await using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(note!), ct);
        return new(true, WithComment(Path.GetFileName(file)));
    }

    private static bool IsProjectTextPath(string file)
    {
        if (file.Length is < 4 or > 512 || !char.IsAsciiLetter(file[0]) || file[1] != ':' ||
            file[2] is not ('\\' or '/') ||
            file[3..].Any(c => !char.IsLetterOrDigit(c) && c is not ('\\' or '/' or '-' or '_' or ' ' or '.')) ||
            file[3..].Split('\\', '/').Any(p => p.Length == 0 || p.StartsWith('.') || p.EndsWith('.') || p.EndsWith(' ')))
            return false;
        return Path.GetExtension(file).ToLowerInvariant() is ".md" or ".mdx" or ".rst" or ".cs" or ".csproj"
            or ".sln" or ".slnx" or ".ts" or ".tsx" or ".js" or ".jsx" or ".mjs" or ".py" or ".rs"
            or ".go" or ".java" or ".cpp" or ".c" or ".h" or ".hpp" or ".css" or ".html" or ".vue";
    }
}

/// <summary>Supplied by the scheduler when it can read the canonical conversation within the accepted identity.</summary>
public sealed record CliSessionContext(CliSessionRunner Runner, HubScope Scope,
    Func<CliHistoryWindow, CancellationToken, Task<CliHistory>> ReadHistory,
    string? Model = null, bool NewSession = false, string? InboxSummary = null, string? NodeInput = null,
    string? PreviousPublicTurnId = null, Func<CancellationToken, Task<string?>>? ReadPreviousPeerReply = null,
    string? OriginalPeerRequest = null, InterjectionBatch? PendingInterjections = null,
    Func<CancellationToken, Task<InterjectionBatch?>>? TakePending = null);

public sealed record CliTurnMount(CliSessionContext Session, string PipeName, CliTurnClients Clients, IAsyncDisposable Endpoint) : IAsyncDisposable
{
    public ValueTask DisposeAsync() => Endpoint.DisposeAsync();
}

public sealed class ExternalToolRuntimeBridge(BridgeTurn turn, string acceptedText, CliLaunch launch,
    IReadOnlyList<string> tools, Func<CancellationToken, Task<CliWorkArea>> acquire, ICliApprovalGate approvals,
    string? rolePrompt = null, ICliPeerMailbox? peers = null, CliSessionContext? session = null,
    Func<CancellationToken, Task<CliTurnMount>>? openHub = null, bool allowDelegationReadOnly = false, bool allowPeerNativeTools = false)
    : IAgentRuntimeBridge
{
    private int started;
    public BridgeTurn Turn => turn;
    private bool PublicActivity => (session != null || openHub != null) &&
        turn.Origin is BridgeOrigin.UserChat or BridgeOrigin.AgentDelegation or BridgeOrigin.TaskAssignment;
    public BridgeCapabilities Capabilities => BridgeCapabilities.Cancellation |
        (turn.Origin is (BridgeOrigin.UserChat or BridgeOrigin.TaskAssignment) && CliImagePolicy.Supports(launch.Driver)
            ? BridgeCapabilities.ImageInput : BridgeCapabilities.None) |
        (PublicActivity ? BridgeCapabilities.PublicProgress | BridgeCapabilities.Tools : BridgeCapabilities.None) |
        (session == null && openHub == null ? BridgeCapabilities.None :
            BridgeCapabilities.Resume | BridgeCapabilities.Usage | BridgeCapabilities.TextStream) |
        ((openHub != null && turn.Origin is (BridgeOrigin.UserChat or BridgeOrigin.TaskAssignment) || allowDelegationReadOnly || allowPeerNativeTools) && launch.Driver is ("antigravity" or "codex") ? BridgeCapabilities.Approval : BridgeCapabilities.None) |
        (tools.Count == 0 ? BridgeCapabilities.None : BridgeCapabilities.Tools | BridgeCapabilities.Approval);
    public static string Key(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public async IAsyncEnumerable<BridgeEvent> ExecuteAsync(BridgeInput input, [EnumeratorCancellation] CancellationToken ct)
    {
        input.ValidateFor(this);
        if (input.Text != acceptedText) throw new UnauthorizedAccessException("Input differs from accepted turn.");
        var images = input.Images?.Select(i => new CliImageInput(i.ArtifactId, i.LocalPath, i.MimeType, i.Sha256)).ToArray();
        if (Interlocked.Exchange(ref started, 1) != 0) throw new InvalidOperationException("Turn already started.");
        await using var area = await acquire(ct);
        var assignment = turn.Origin is BridgeOrigin.TaskAssignment;
        var taskMode = assignment ? area.TaskMode : CliTaskExecutionMode.None;
        if (assignment && (tools.Count != 0 || openHub == null ||
            taskMode == CliTaskExecutionMode.Worktree && !area.IsolatedWorktree))
            throw new UnauthorizedAccessException("派单需要单卡通道和有效的工作目录。");
        // Encode the effective grant in the existing worker protocol and session
        // fingerprint. DSH also needs the explicit mode as it has no approval RPC.
        var acceptedLaunch = launch with
        {
            Directory = area.Directory,
            PeerReply = turn.Origin is BridgeOrigin.AgentDelegation or BridgeOrigin.TaskDiscussion or BridgeOrigin.TaskAssignment,
            PeerReadOnly = assignment ? taskMode == CliTaskExecutionMode.ReadOnly :
                turn.Origin is BridgeOrigin.AgentDelegation && allowDelegationReadOnly,
            PeerNativeTools = assignment ? taskMode == CliTaskExecutionMode.Worktree :
                turn.Origin is BridgeOrigin.AgentDelegation && allowPeerNativeTools,
            PermissionMode = assignment ? taskMode switch
            {
                CliTaskExecutionMode.Worktree => "task-worktree",
                CliTaskExecutionMode.ReadOnly => "task-readonly",
                _ => "task-none"
            } : launch.PermissionMode,
            UserChat = turn.Origin is BridgeOrigin.UserChat
        };
        var prompt = session != null || openHub != null || string.IsNullOrWhiteSpace(rolePrompt) ? input.Text : $"智能体职责\n{rolePrompt}\n\n用户消息\n{input.Text}";
        // Managed sessions take their peer list and inbox from the accepted Hub scope.
        var conversation = session == null && openHub == null && peers is not null && turn.Origin is BridgeOrigin.UserChat
            ? new CliPeerConversation(await peers.ReadAsync(ct), turn.TurnId) : null;
        prompt = conversation?.Prepare(prompt) ?? prompt;
        CliReceipt result;
        long sequence = 0;
        CliSessionReply? sessionReply = null;
        var bound = session;
        if (bound == null && openHub == null)
        {
            var gate = new ScopedCliTools(turn, area, tools, approvals);
            result = await acceptedLaunch.Executor().RunAsync(turn.OperationId, prompt, tools, gate.ExecuteAsync, ct,
                images: images);
        }
        else
        {
            await using var mount = openHub == null ? null : await openHub(ct);
            bound = mount?.Session ?? session!;
            var scope = bound.Scope;
            if (assignment && (scope.WorkingDirectory != area.Directory || scope.Mode != HubMode.Standalone ||
                scope.Permissions != HubPermissions.AssignedTasks || scope.TaskId == null || scope.PeerIds.Count != 0 ||
                scope.HopBudget != 0 || scope.MessageBudget != 0))
                throw new UnauthorizedAccessException("派单范围与当前任务不符。");
            var gate = new ScopedCliTools(turn, area, tools, approvals,
                mount != null || allowDelegationReadOnly ? acceptedText : null, scope.WorkingDirectory, allowDelegationReadOnly, allowPeerNativeTools);
            if (mount != null) acceptedLaunch = acceptedLaunch with { Directory = scope.WorkingDirectory,
                HubPipe = mount.PipeName, HubClients = mount.Clients,
                UserChat = turn.Origin is BridgeOrigin.UserChat && scope.Mode == HubMode.Standalone };
            if (scope.Principal.WorkspaceId != turn.Session.WorkspaceId || scope.Principal.ActorId != turn.Session.ActorId ||
                scope.Principal.AgentId != turn.Session.AgentId || scope.SessionId != turn.Session.SessionId ||
                scope.TurnId != turn.TurnId || scope.TaskId != turn.TaskId || turn.Session.ProviderId != "cli:" + launch.Driver ||
                turn.Origin is BridgeOrigin.WorkflowNode node && (scope.Mode != HubMode.Workflow ||
                    scope.NodeId != node.NodeId || scope.RunId != node.WorkflowRunId))
                throw new UnauthorizedAccessException("Hub scope differs from the accepted turn.");
            var request = new CliSessionInput(scope, turn.OperationId, prompt,
                new(launch.Driver, turn.Session.BindingRevision, bound.Model), turn.Origin is not BridgeOrigin.UserChat,
                bound.NewSession, bound.InboxSummary, bound.NodeInput, input.Continuation?.Handle, rolePrompt, bound.PreviousPublicTurnId, images)
            {
                TaskBranch = taskMode == CliTaskExecutionMode.Worktree ? area.Branch : null,
                PendingInterjections = bound.PendingInterjections,
                OriginalPeerRequest = turn.Origin is BridgeOrigin.AgentDelegation ? bound.OriginalPeerRequest : null,
                ReadPreviousPeerReply = turn.Origin is BridgeOrigin.AgentDelegation ? bound.ReadPreviousPeerReply : null
            };
            // Drain ordered public events while the worker still owns the native session. A
            // recovered operation has only its saved receipt and emits no deltas.
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var events = Channel.CreateBounded<CliStreamEvent>(new BoundedChannelOptions(32) { SingleReader = true, SingleWriter = true });
            async Task<CliToolResult> Reverse(string id, string name, JsonElement args, CancellationToken token)
            {
                var result = await gate.ExecuteAsync(id, name, args, token);
                // Native permission decisions are not model-visible tool output.
                if (!result.Allowed || name is not ("studio_turn_context" or "studio_save_note") ||
                    bound.TakePending == null || await bound.TakePending(token) is not { } pending)
                    return result;
                return result with
                {
                    Message = JsonSerializer.Serialize(new { result = result.Message,
                        pending_interjections = JsonSerializer.Deserialize<JsonElement>(pending.ToJson()) }),
                    ConfirmDelivery = pending.ConfirmAsync
                };
            }
            async Task<CliReceipt> RunSessionAsync()
            {
                try
                {
                    sessionReply = await bound.Runner.ExecuteAsync(request, acceptedLaunch, tools, Reverse,
                        bound.ReadHistory, lifetime.Token,
                        onText: PublicActivity ? null : (delta, token) => events.Writer.WriteAsync(CliStreamEvent.Text(delta), token),
                        onEvent: PublicActivity ? events.Writer.WriteAsync : null);
                    return new(true, sessionReply.Answer.Text, null);
                }
                catch (CliSessionFailure ex) { return new(false, null, ex.Message, ex.Diagnostic); }
                finally { events.Writer.TryComplete(); }
            }
            var running = RunSessionAsync();
            try
            {
                await foreach (var item in events.Reader.ReadAllAsync(ct))
                {
                    ct.ThrowIfCancellationRequested();
                    yield return new(turn, ++sequence, item.Type, item.Payload);
                }
                result = await running;
            }
            finally
            {
                // An interrupted reader must not strand a producer blocked on a full queue.
                if (!running.IsCompleted)
                {
                    await lifetime.CancelAsync();
                    try { await running; } catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                }
            }
        }
        if (sessionReply is not null)
            yield return new(turn, ++sequence, BridgeEventTypes.UsageReported, JsonSerializer.SerializeToElement(new
            {
                usage = sessionReply.Answer.Usage, providerId = turn.Session.ProviderId,
                modelId = sessionReply.Answer.ModelId ?? bound!.Model, modelName = sessionReply.Answer.ModelName,
                profileId = "studio.cli", invocationIndex = 1, threadReason = sessionReply.Reason, threadChanges = sessionReply.Changes,
                sessionReply.CreatedAt, sessionReply.LastUsedAt
            }, JsonSerializerOptions.Web), 2);
        if (result.Completed && conversation != null)
        {
            try { result = result with { Text = await conversation.DeliverAsync(result.Text!, peers!, ct) }; }
            catch (UnauthorizedAccessException) { result = new(false, null, "cli.peer_denied"); }
        }
        if (result.Completed)
            yield return new(turn, ++sequence, BridgeEventTypes.TurnCompleted, JsonSerializer.SerializeToElement(new
            {
                reply = result.Text,
                timings = sessionReply == null ? null : new { providerTtftMs = sessionReply.Answer.Usage.FirstActivityMs ?? sessionReply.Answer.Usage.FirstTextMs,
                    completedMs = sessionReply.Answer.Usage.ElapsedMs }
            }));
        else
        {
            var (code, message, hint) = result.Reason switch
            {
                "cli.peer_denied" => ("cli.peer_denied", "此智能体无权向所选联系人发送私聊。", "请从当前工作区已授权的通讯录重新选择。"),
                "cli.auth_required" => ("cli.auth_required", "CLI 登录已失效。", "请在对应客户端完成登录后重新发送。"),
                "cli.access_denied" => ("cli.access_denied", "本机 CLI 无权使用所需资源。", "请确认 Core 的运行账号可使用该客户端。"),
                "cli.images_unsupported" => (result.Reason, "当前客户端不支持图片输入。", "请移除图片或改用支持图片的智能体。"),
                "cli.images_invalid" => (result.Reason, "图片无法读取或已超过限制。", "请重新上传图片或分批发送。"),
                "cli.timeout" => ("cli.timeout", "CLI 未在时限内回复。", "请核对任务状态后重试。"),
                "cli.interrupted" => ("cli.interrupted", "CLI 执行中断，结果待核对。", "请核对上一轮操作后再发送。"),
                "cli.remote_hub_unsupported" => (result.Reason, "远程 CLI 暂不支持协作工具。", "请切换到本机执行协作任务。"),
                "cli.remote_unavailable" => (result.Reason, "远程 CLI 暂时不可用。", "请检查工作节点连接和客户端安装后重试。"),
                "cli.model_http_unsupported" => (result.Reason, "工作节点无法通过 HTTP 访问模型服务。", "请让管理员改用获准的公网 HTTPS 模型地址（443 端口），再重新发送。"),
                "cli.model_forbidden" => (result.Reason, "访问模型服务被拒绝。", "请检查工作节点的网络访问限制和账号的模型使用权限。"),
                "cli.turn_rejected" => (result.Reason, "工作节点上的客户端拒绝了本次请求。", "请核对模型设置和客户端版本后重试。"),
                "cli.rate_limited" => (result.Reason, "模型服务已达到用量或请求频率限制。", "请检查账号额度或稍后重试。"),
                "cli.execution_failed" when launch.Remote != null => (result.Reason, "工作节点上的客户端未完成本次请求。", "请检查节点的模型设置和客户端状态后重试。"),
                "cli.handle_invalid" => (result.Reason, "节点上的 CLI 进程已退出。", "请新建会话后重试。"),
                "cli.hub_unavailable" => (result.Reason, "协作工具未能加载，消息尚未发送。", "请在当前会话重试。若仍失败，可先在任务看板处理，或检查本机 CLI 和 Node.js 是否可用。"),
                "cli.unavailable" or "cli.launch_failed" => ("cli.unavailable", "本机 CLI 未能启动。", "请检查已登记的安装路径。"),
                "cli.acp_load_unavailable" => (result.Reason, "反重力无法续接指定的线程。", "请重新打开当前会话。"),
                "cli.acp_request_failed" => (result.Reason, "反重力拒绝了本次协议请求。", "请根据操作名称和错误码检查客户端。"),
                "cli.model_catalog_unavailable" => (result.Reason, "反重力暂时无法加载模型列表，消息尚未发送。", "请检查网络连接，稍后在当前会话重试。"),
                "cli.model_unavailable" => (result.Reason, "反重力无法使用所选模型。", "请刷新模型列表，选择可用的模型后重新发送。"),
                "cli.acp_provider_failed" => (result.Reason, "反重力模型服务未能完成请求。", "请检查当前账号的模型可用性。"),
                "cli.approval_denied" => (result.Reason, "当前权限不允许查看这个目录。", "请检查智能体的可用工具，或直接粘贴目录清单。"),
                "cli.approval_timeout" => (result.Reason, "查看目录的审批已超时。", "请稍后重试，或直接粘贴目录清单。"),
                "cli.read_scope" => (result.Reason, "要读取的文件不在本次会话选定的项目中。", "请在消息里写明项目目录并先查看目录，或直接指定要读取的文档或源码完整路径。"),
                "cli.read_denied" => (result.Reason, "助手未获准读取这个文件。", "请检查助手的文件读取权限，或粘贴需要分析的非敏感内容。"),
                "cli.read_timeout" => (result.Reason, "文件读取审批超时。", "请稍后重试，或直接粘贴相关内容。"),
                "cli.tool_denied" => (result.Reason, "助手申请的操作未获允许。", "请检查助手的可用工具，或请助手根据已有信息继续。"),
                "cli.tool_failed" => (result.Reason, "本机工具执行失败，助手没有返回答复。", "请检查目录是否存在、是否可读，或直接粘贴相关内容。"),
                "cli.empty_reply" => (result.Reason, "助手结束了本轮对话，没有返回文字。", "请重试，或换一种方式描述问题。"),
                "cli.reply_too_long" or "cli.output_limit" => (result.Reason, "本轮回复过长。", "请缩小范围或要求分段回答。"),
                "cli.no_successful_result" => (result.Reason, "本机助手未能完成回复。", "请缩小问题范围后重试。"),
                "cli.worker_failed" => (result.Reason, "CLI 工作进程异常退出。", "请检查本机客户端安装。"),
                _ => ("cli.execution_failed", "CLI 未返回成功回执。", "请检查本机客户端状态。")
            };
            if (code is not ("cli.read_scope" or "cli.read_denied" or "cli.read_timeout" or "cli.tool_denied") &&
                result.Diagnostic?.Describe() is { Length: > 0 } details)
                message += $"（{details}）";
            yield return new(turn, ++sequence, BridgeEventTypes.TurnFailed, JsonSerializer.SerializeToElement(
                new BridgeFailure(code, message, "cli", code is "cli.model_catalog_unavailable" or "cli.hub_unavailable", hint, turn.AttemptId)));
        }
    }
}
