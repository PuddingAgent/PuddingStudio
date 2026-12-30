using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using PuddingCode.Models;
using PuddingCode.Observability;
using PuddingCode.Runtime;
using PuddingCode.Tasks;

namespace PuddingCode.Tools;

/// <summary>Tool 的后台与运行时分类，用于展示、过滤和默认策略。</summary>
public enum ToolCategory
{
    General,
    Query,
    Memory,
    FileSystem,
    Network,
    Execute,
    Messaging,
    Orchestration,
    Security,
    Shell,
}

/// <summary>Tool 的安全特征。未声明时按保守策略处理。</summary>
[Flags]
public enum ToolSafetyFlags
{
    None = 0,
    ReadOnly = 1 << 0,
    ConcurrencySafe = 1 << 1,
    Destructive = 1 << 2,
    RequiresShell = 1 << 3,
    RequiresFileWrite = 1 << 4,
    RequiresNetwork = 1 << 5,
}

/// <summary>Controls whether a tool is exposed to sub-agents.</summary>
public enum SubAgentExposure
{
    /// <summary>Default — tool is exposed to both main agents and sub-agents.</summary>
    Default,
    /// <summary>Tool is excluded from every sub-agent tool list.</summary>
    MainAgentOnly,
    /// <summary>
    /// Tool is exposed to a sub-agent only when that execution explicitly allows another
    /// delegation level and has not reached its maximum depth. CapabilityPolicy must still
    /// whitelist the tool. This supports bounded Smart-to-Smart DAG edges without recursion.
    /// </summary>
    DelegatedSubAgent,
}

/// <summary>声明一个可由 Agent 调用的 Pudding Tool。</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class ToolAttribute(
    string id,
    string name,
    string description,
    ToolCategory category = ToolCategory.General,
    ToolPermissionLevel permission = ToolPermissionLevel.Medium,
    ToolSafetyFlags safety = ToolSafetyFlags.None) : Attribute
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Description { get; } = description;
    /// <summary>工具目录中的单行用途，例如“管理记忆图书馆”。参数和调用约束留在 Description。</summary>
    public string? ShortDescription { get; set; }
    public string? ParameterSchemaResource { get; set; }
    /// <summary>供智能体逐层浏览的目录，例如“办公软件/Office 工具”。不参与权限分类。</summary>
    public string? CatalogPath { get; set; }
    public ToolCategory Category { get; } = category;
    public ToolPermissionLevel Permission { get; } = permission;
    public ToolSafetyFlags Safety { get; } = safety;
    public SubAgentExposure SubAgentExposure { get; set; } = SubAgentExposure.Default;
    public bool IsEnabledByDefault { get; set; } = true;
    public int SortOrder { get; set; } = 100;
}

/// <summary>声明 Tool 参数字段描述。</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class ToolParamAttribute(string description) : Attribute
{
    public string Description { get; } = description;
}

/// <summary>Tool 的稳定描述符。Admin、模板授权、LLM schema 和执行服务都读取它。</summary>
public sealed record ToolDescriptor
{
    public required string ToolId { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public string? ShortDescription { get; init; }
    public string? CatalogPath { get; init; }
    public ToolCategory Category { get; init; } = ToolCategory.General;
    public ToolPermissionLevel PermissionLevel { get; init; } = ToolPermissionLevel.Medium;
    public ToolSafetyFlags Safety { get; init; } = ToolSafetyFlags.None;
    public SubAgentExposure SubAgentExposure { get; init; } = SubAgentExposure.Default;
    public ToolParameterSchema Parameters { get; init; } = new([], []);
    public bool IsEnabledByDefault { get; init; } = true;
    public int SortOrder { get; init; } = 100;

    /// <summary>
    /// Tool source category for catalog and diagnostics. Built-in tools keep the default; plugin
    /// tools use this field so admin surfaces can show where a capability came from without
    /// learning about Runtime plugin internals.
    /// </summary>
    public string SourceKind { get; init; } = "BuiltIn";

    /// <summary>Set by the host when it wraps an installation-owned implementation as a plugin export.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsHostExport { get; init; }

    /// <summary>Stable source id such as a plugin id. Null for built-in tools.</summary>
    public string? SourceId { get; init; }
    /// <summary>Host-authored permission anchor for scoped dynamic contributions. Execution still authorizes the actual tool id.</summary>
    public string? PermissionOwnerToolId { get; init; }

    /// <summary>
    /// Runtime availability status. It is intentionally a string so plugin lifecycle states can
    /// evolve without forcing admin DTO and template storage migrations for every new state.
    /// </summary>
    public string RuntimeStatus { get; init; } = "Available";
}

/// <summary>Tool 在模板和运行时授权链路中的统一权限层级。</summary>
public enum ToolPermissionTier
{
    AutoAllowed,
    TemplateGranted,
    RuntimeGranted,
    Blocked,
}

/// <summary>Tool 权限策略判定结果。</summary>
public sealed record ToolPermissionDecision
{
    public required string ToolId { get; init; }
    public required ToolPermissionTier Tier { get; init; }
    public bool IsExposedToAgent { get; init; }
    public bool RequiresRuntimeAuthorization { get; init; }
    public bool RequiresShellExecution { get; init; }
    public bool RequiresFileWrite { get; init; }
    public bool RequiresNetworkAccess { get; init; }
    public string Reason { get; init; } = string.Empty;
}

/// <summary>
/// 统一 Tool 权限策略服务。
/// Tool 描述符是风险事实源；模板、指令、执行器和后台 API 都应通过该服务做权限判定。
/// </summary>
public interface IToolPermissionPolicyService
{
    ToolPermissionDecision Classify(ToolDescriptor descriptor);
    bool RequiresRuntimeAuthorization(ToolDescriptor descriptor);
    bool CanExposeToAgent(ToolDescriptor descriptor, PuddingCode.Platform.CapabilityPolicy? policy);
    PuddingCode.Platform.CapabilityPolicy BuildCapabilityPolicy(
        IEnumerable<ToolDescriptor> descriptors,
        IEnumerable<string> selectedToolNames,
        bool isTaskRole);
}

/// <summary>Tool 执行上下文，由平台注入，Tool 实现不需要自行解析会话和权限。</summary>
/// <summary>
/// 一次工具调用的**权限证据**（桌面能力链路权限证据设计的第一阶段产物）。
///
/// <para>
/// 目的：把「这次调用是否已获准」这一结论从 Tool Runtime 带到能力接缝，使接缝不必假设
/// "能拿到 DI 就能调副作用能力"。**仅进程内传播**，不上能力通道线缆
/// （线缆上出现审批凭据会让接收方无法验证真伪，等于自证）。
/// </para>
/// <para>
/// 本阶段（观察期）只**携带与记录**，不做任何拒绝 —— 缺失证据是合法状态，
/// 由 <see cref="ToolPermissionEvidence.IsAbsent"/> 真源表达，禁止用 "Approved=false" 冒充缺失。
/// </para>
/// </summary>
/// <param name="ToolCallId">被批的那一次工具调用身份（与 <see cref="ToolExecutionContext.ToolCallId"/> 对齐）。</param>
/// <param name="Decision">审批结论：<c>allowed</c> / <c>denied</c> / <c>not-required</c>。</param>
/// <param name="ApprovalId">若走了人工审批，记录审批单 id；否则为 <c>null</c>。</param>
/// <param name="Source">结论来源（如 <c>guard</c> / <c>approval-store</c> / <c>policy</c>），用于排障与审计。</param>
public sealed record ToolPermissionEvidence(
    string ToolCallId,
    string Decision,
    string? ApprovalId = null,
    string? Source = null)
{
    /// <summary>证据是否缺失（未评估）。**不允许**用 <c>Decision = "denied"</c> 表示缺失。</summary>
    public static bool IsAbsent(ToolPermissionEvidence? evidence) => evidence is null;

    /// <summary>结论为"已获准"（含"无需审批"）。</summary>
    public bool IsAllowed => string.Equals(Decision, "allowed", StringComparison.Ordinal)
        || string.Equals(Decision, "not-required", StringComparison.Ordinal);
}

/// <summary>Host-owned, closed search input. The caller owns the file handles for the duration of execution.</summary>
public interface IScopedSearchFiles
{
    IReadOnlyList<string> RelativePaths { get; }
    string ReadText(string relativePath);
}

public sealed record ToolExecutionContext
{
    [System.Text.Json.Serialization.JsonIgnore]
    public IScopedSearchFiles? SearchFiles { get; init; }
    public required string WorkspaceId { get; init; }
    public required string SessionId { get; init; }
    public required string AgentInstanceId { get; init; }
    /// <summary>
    /// Persistent Agent instance whose manifest owns runtime configuration for this execution.
    /// For delegated runs AgentInstanceId is the ephemeral sub-session identity, while this value
    /// remains the root Agent whose Smart role model bindings must be read.
    /// </summary>
    public string? ConfigurationAgentInstanceId { get; init; }
    /// <summary>
    /// 本次执行快照确定的文件工具根目录。它是文件系统边界，不等同于 WorkspaceId。
    /// </summary>
    public string? WorkingDirectory { get; init; }
    public string? AgentTemplateId { get; init; }
    public RuntimeTraceContext? Trace { get; init; }
    /// <summary>
    /// 权限证据（第一阶段：只携带与记录，不做拒绝）。默认 <c>null</c> = 未评估。
    /// </summary>
    public ToolPermissionEvidence? PermissionEvidence { get; init; }

    /// <summary>
    /// 当前 Tool 调用的身份 id。在 ToolInvocationService 进入工具前冻结，并透传到执行层；
    /// 契约来源：tool-alignment B:227-254（一次调用只有一个外部 callId，跨层不得重新生成）。
    /// </summary>
    public string? ToolCallId { get; init; }
    /// <summary>
    /// 当前 Tool 所属执行身份。ToolCallId 在 ToolInvocationService 进入工具前冻结。
    /// </summary>
    public RuntimeExecutionIdentity? ExecutionIdentity { get; init; }
    /// <summary>
    /// 本轮**入站用户消息** id（与 ChatMessages.message_id 对齐）。记忆章节的 provenance 靠它与用户 cue
    /// 精确配对：TurnId 在真实数据里主要落在 agent 行，无法稳定回到那条用户消息。
    /// 上游未提供时保持 null，工具不得自行编造。
    /// </summary>
    public string? InboundMessageId { get; init; }
    /// <summary>调用工具时剩余的 WorkUnit Token/成本预算；派生工具只能继续缩小。</summary>
    public PuddingCode.Runtime.ExecutionUsageBudget? UsageBudget { get; init; }
    /// <summary>Live host-owned parent budget/cancellation scope for leased model capabilities.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public PuddingExecutionResources.Contracts.IExecutionResourceScope? ExecutionResources { get; init; }
    /// <summary>
    /// Active Task Runtime Context（TB-06）：task_claim/task_update 强制要求非空；
    /// task_list/task_get 用 workspace/agent 身份。由派发链注入，工具不得自行解析。
    /// </summary>
    public ActiveTaskRuntimeContext? ActiveTask { get; init; }
    /// <summary>当前 Runtime Run 的绝对截止时间；派生工具和子代理不得越过。</summary>
    public DateTimeOffset? ExecutionDeadlineUtc { get; init; }
    public int? DelegationDepth { get; init; }
    public int? MaxDelegationDepth { get; init; }
    public bool? AllowSubDelegation { get; init; }
    public string? RoleInPlan { get; init; }
    public bool IsYoloMode { get; init; }
    /// <summary>
    /// 当前执行快照的工具能力边界。目录类工具只能用它缩小可发现范围；
    /// 实际执行仍必须再次经过 ToolExecutionService/AgentFirewall 授权。
    /// </summary>
    public PuddingCode.Platform.CapabilityPolicy? CapabilityPolicy { get; init; }
    /// <summary>派发快照给出的发现上限。空集合表示不可发现，仍须检查实时注册表与能力策略。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlySet<string>? DiscoverableToolIds { get; init; }
    /// <summary>
    /// 调用方模型的冻结 LLM 路由快照（ADR-077）。image_reader 等需要感知调用模型
    /// 能力/协议的工具消费它决定 native/delegate；只读，不触发任何模型目录重读。
    /// </summary>
    public PuddingCode.Platform.LlmRouteSnapshot? CallerLlmSnapshot { get; init; }
}

/// <summary>平台传给 Tool 的执行请求。</summary>
public sealed record ToolExecutionRequest
{
    public required string ToolCallId { get; init; }
    public required string ArgumentsJson { get; init; }
    public required ToolExecutionContext Context { get; init; }
}

/// <summary>由执行端确认，供统一审计使用。没有进程退出码时保留 null。</summary>
public sealed record ToolExecutionEvidence(string NodeId, string OpId, int? ExitCode,
    IReadOnlyList<ToolEgressDenial> Denials, uint OmittedDenials = 0);

public sealed record ToolEgressDenial(string Rule, string Target, bool Proxy, uint Count);

/// <summary>Tool 的结构化执行结果。</summary>
public sealed record ToolExecutionResult
{
    [System.Text.Json.Serialization.JsonIgnore]
    public ToolExecutionEvidence? RemoteEvidence { get; init; }

    public required bool Success { get; init; }
    public string Output { get; init; } = string.Empty;
    public string? Error { get; init; }
    public int ExitCode { get; init; }

    /// <summary>
    /// 结构化结果分类。null 或空等价于普通成功（无特殊分类）。
    /// 约定值见 <see cref="ToolResultStatuses"/>，用于把 no_match/timeout 等成功态与失败态严格区分。
    /// </summary>
    public string? Status { get; init; }

    /// <summary>
    /// 有序富内容部件（ADR-077 §5.5）：支持视觉的调用模型通过它直接收到
    /// image/artifactId 引用。Output 只是 UI 摘要，不得在此放置
    /// Base64、绝对路径或伪造的图片描述。
    /// </summary>
    public IReadOnlyList<PuddingCode.Models.LlmContentPart>? ToolContentParts { get; init; }
    /// <summary>同步派生执行消耗的累计 LLM 用量，父循环必须继续扣减。</summary>
    public PuddingCode.Models.TokenUsageDto? DelegatedUsage { get; init; }

    public static ToolExecutionResult Ok(string output, string? status = null) => new()
    {
        Success = true,
        Output = output,
        ExitCode = 0,
        Status = status,
    };

    /// <summary>携带 typed 内容部件的成功结果；output 为人类可读摘要文本。</summary>
    public static ToolExecutionResult OkWithParts(
        string output,
        IReadOnlyList<PuddingCode.Models.LlmContentPart> contentParts,
        string? status = null) => new()
    {
        Success = true,
        Output = output,
        ExitCode = 0,
        Status = status,
        ToolContentParts = contentParts,
    };

    public static ToolExecutionResult Fail(string error, int exitCode = 1, string? status = null) => new()
    {
        Success = false,
        Output = string.Empty,
        Error = error,
        ExitCode = exitCode,
        Status = status,
    };
}

/// <summary>Tool 执行结果的结构化状态约定（附加在 <see cref="ToolExecutionResult.Status"/>）。</summary>
public static class ToolResultStatuses
{
    /// <summary>ADR-091 §4.4：依赖等待（非拒绝、非工具失败），不参与熔断。与普通失败严格区分。</summary>
    public const string DependencyWait = "dependency_wait";
    /// <summary>当前调用需要人工业务决定；不表示已创建持久审批请求或已暂停 Run。</summary>
    public const string HumanDecisionRequired = "human_decision_required";

    /// <summary>普通成功（无特殊分类）。</summary>
    public const string Ok = "ok";
    /// <summary>成功，但未匹配到任何结果（与失败/timeout 严格区分）。</summary>
    public const string NoMatch = "no_match";
    /// <summary>成功，但结果因预算/上限被截断，可能不完整。</summary>
    public const string Truncated = "truncated";
    /// <summary>失败，扫描超时。</summary>
    public const string Timeout = "timeout";
    /// <summary>失败，参数合同错误。</summary>
    public const string ContractError = "contract_error";
    /// <summary>成功，确定性重试被失败账本短路。</summary>
    public const string ExactRetrySuppressed = "exact_retry_suppressed";
}

/// <summary>统一 Tool 抽象。新 Tool 应优先实现此接口。</summary>
public interface IPuddingTool
{
    ToolDescriptor Descriptor { get; }
    Task<ToolExecutionResult> ExecuteAsync(ToolExecutionRequest request, CancellationToken ct = default);
}

/// <summary>Tool 注册表接口。它是运行时、后台和模板授权读取 Tool 清单的统一边界。</summary>
public interface IPuddingToolRegistry
{
    long CatalogRevision => 0;
    IPuddingTool? GetTool(string toolId);
    ToolDescriptor? GetDescriptor(string toolId);
    IReadOnlyList<ToolDescriptor> ListDescriptors();
    IReadOnlyList<ToolDescriptor> ListAvailable(PuddingCode.Platform.CapabilityPolicy? policy);

    IPuddingTool? GetTool(string toolId, string workspaceId) => GetTool(toolId);
    ToolDescriptor? GetDescriptor(string toolId, string workspaceId) => GetDescriptor(toolId);
    IReadOnlyList<ToolDescriptor> ListDescriptors(string workspaceId) => ListDescriptors();
    IReadOnlyList<ToolDescriptor> ListAvailable(
        PuddingCode.Platform.CapabilityPolicy? policy,
        string workspaceId) => ListAvailable(policy);
    IPuddingTool? GetTool(string toolId, ToolExecutionContext context) => GetTool(toolId, context.WorkspaceId);
    ToolDescriptor? GetDescriptor(string toolId, ToolExecutionContext context) => GetDescriptor(toolId, context.WorkspaceId);
    IReadOnlyList<ToolDescriptor> ListAvailable(PuddingCode.Platform.CapabilityPolicy? policy, ToolExecutionContext context)
        => ListAvailable(policy, context.WorkspaceId);
    IReadOnlyList<string> ContextualToolNames(ToolExecutionContext context) => [];
    IReadOnlyDictionary<string, string> ContextualPolicyOwners(ToolExecutionContext context) => new Dictionary<string, string>();
}

/// <summary>
/// Supplies tools from a non-DI source such as manifest-discovered plugins.
/// The registry still performs the final id validation and duplicate detection, so every source
/// contributes to the same capability and execution boundary.
/// </summary>
public interface IPuddingToolSource
{
    string SourceId { get; }
    IReadOnlyList<IPuddingTool> ListTools();
}

/// <summary>
/// Supplies tools whose visibility is scoped to a workspace. Dynamic remote sources such as MCP
/// must use this boundary so one workspace can never observe or invoke another workspace's tools.
/// </summary>
public interface IWorkspacePuddingToolSource
{
    string SourceId { get; }
    IReadOnlyList<IPuddingTool> ListTools(string workspaceId);
}

/// <summary>Dynamic contributions whose visibility and execution bind to the actual agent/session.</summary>
public interface IContextualPuddingToolSource
{
    long Revision { get; }
    IReadOnlyList<IPuddingTool> ListTools(ToolExecutionContext context);
}

/// <summary>Tool Catalog 服务。后台 UI 应读取它，而不是维护独立的硬编码能力清单。</summary>
public interface IPuddingToolCatalogService
{
    IReadOnlyList<ToolDescriptor> ListTools(bool enabledByDefaultOnly = false);
    IReadOnlyList<ToolDescriptor> ListTools(string workspaceId, bool enabledByDefaultOnly = false)
        => ListTools(enabledByDefaultOnly);
}

/// <summary>统一 Tool 执行入口。调用方只传入 ToolId、参数和能力策略。</summary>
public interface IPuddingToolExecutionService
{
    Task<ToolExecutionResult> ExecuteAsync(
        string toolId,
        string argumentsJson,
        ToolExecutionContext context,
        PuddingCode.Platform.CapabilityPolicy? policy,
        CancellationToken ct = default);
}

/// <summary>强类型参数 Tool 基类。负责元数据和参数反序列化，派生类只实现业务逻辑。</summary>
public abstract class PuddingToolBase<TArgs> : IPuddingTool
    where TArgs : class
{
    private static readonly JsonSerializerOptions s_jsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    public ToolDescriptor Descriptor { get; }

    protected PuddingToolBase()
    {
        Descriptor = ToolDescriptorFactory.Create(GetType(), typeof(TArgs));
    }

    protected virtual IDisposable? BeginExecutionScope(ToolExecutionRequest request)
        => null;

    public async Task<ToolExecutionResult> ExecuteAsync(ToolExecutionRequest request, CancellationToken ct = default)
    {
        using var scope = BeginExecutionScope(request);
        try
        {
            var args = DeserializeArgs(NormalizeArgumentsJson(request.ArgumentsJson));
            return await ExecuteCoreAsync(args, request.Context, ct);
        }
        catch (JsonException ex)
        {
            return ToolExecutionResult.Fail(BuildInvalidArgumentsJsonError(ex, request.ArgumentsJson));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ToolExecutionResult.Fail(ex.Message);
        }
    }

    protected abstract Task<ToolExecutionResult> ExecuteCoreAsync(
        TArgs args,
        ToolExecutionContext context,
        CancellationToken ct);

    /// <summary>
    /// Normalizes a tool-specific compatibility payload before the shared typed deserializer runs.
    /// Implementations must keep the descriptor schema canonical and use this hook only at the
    /// execution boundary.
    /// </summary>
    protected virtual string? NormalizeArgumentsJson(string? argumentsJson)
        => argumentsJson;

    public static TArgs DeserializeArgs(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
            return Activator.CreateInstance<TArgs>();

        using var doc = JsonDocument.Parse(argumentsJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return JsonSerializer.Deserialize<TArgs>(argumentsJson, s_jsonOptions)
                   ?? Activator.CreateInstance<TArgs>();

        var normalized = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            normalized[prop.Name] = prop.Value.Clone();
            normalized[ToPascalCase(prop.Name)] = prop.Value.Clone();
        }

        var json = JsonSerializer.Serialize(normalized, s_jsonOptions);
        return JsonSerializer.Deserialize<TArgs>(json, s_jsonOptions)
               ?? Activator.CreateInstance<TArgs>();
    }

    private static string ToPascalCase(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return name;
        var parts = name.Split('_', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return name;
        return string.Concat(parts.Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
    }

    private static string BuildInvalidArgumentsJsonError(JsonException ex, string? argumentsJson)
    {
        var fieldHint = TryInferJsonField(argumentsJson, ex.LineNumber) is { Length: > 0 } field
            ? $" Near field '{field}'."
            : "";
        return "Tool arguments must be valid JSON object. String values must be wrapped in double quotes; " +
               "for example: {\"rollback_plan\": \"No rollback is required.\"}." +
               fieldHint +
               $" JSON parser error: {ex.Message}";
    }

    private static string? TryInferJsonField(string? argumentsJson, long? lineNumber)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson) || lineNumber is null)
            return null;

        var lines = argumentsJson.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');
        var index = (int)Math.Clamp(lineNumber.Value, 0, lines.Length - 1);
        for (var i = index; i >= 0; i--)
        {
            var match = Regex.Match(lines[i], "\"(?<name>[^\"]+)\"\\s*:");
            if (match.Success)
                return match.Groups["name"].Value;
        }

        return null;
    }
}

/// <summary>Tool 描述符工厂。后续可以替换为 source generator，但运行时反射已足够支撑自动发现。</summary>
public static partial class ToolDescriptorFactory
{
    public static ToolDescriptor Create<TTool, TArgs>()
        => Create(typeof(TTool), typeof(TArgs));

    public static ToolDescriptor Create(Type toolType, Type argsType)
    {
        var attr = toolType.GetCustomAttribute<ToolAttribute>()
                   ?? throw new InvalidOperationException(
                       $"Tool type '{toolType.FullName}' must be annotated with [Tool].");

        if (!ToolIdRegex().IsMatch(attr.Id))
        {
            throw new InvalidOperationException(
                $"Tool type '{toolType.FullName}' has invalid tool id '{attr.Id}'. " +
                "Tool ids must use letters, numbers, and underscores only.");
        }

        var parameters = BuildParameterSchema(argsType);
        if (attr.ParameterSchemaResource is { } resource)
        {
            using var stream = toolType.Assembly.GetManifestResourceStream(resource)
                ?? throw new InvalidOperationException($"Missing parameter schema for {attr.Id}.");
            parameters = parameters with { RawJsonSchema = JsonSerializer.Deserialize<JsonElement>(stream) };
        }

        return new ToolDescriptor
        {
            ToolId = attr.Id,
            Name = attr.Name,
            Description = attr.Description,
            ShortDescription = attr.ShortDescription,
            CatalogPath = attr.CatalogPath,
            Category = attr.Category,
            PermissionLevel = attr.Permission,
            Safety = attr.Safety,
            IsEnabledByDefault = attr.IsEnabledByDefault,
            SubAgentExposure = attr.SubAgentExposure,
            SortOrder = attr.SortOrder,
            Parameters = parameters,
        };
    }

    [GeneratedRegex(@"^[a-zA-Z0-9_]+$")]
    private static partial Regex ToolIdRegex();

    public static ToolParameterSchema BuildParameterSchema(Type argsType)
    {
        if (argsType == typeof(object))
            return new ToolParameterSchema([], []);

        var properties = new List<ToolParameter>();
        var required = new List<string>();

        foreach (var prop in argsType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (prop.GetMethod is null)
                continue;

            var name = ToSnakeCase(prop.Name);
            var description = prop.GetCustomAttribute<ToolParamAttribute>()?.Description
                              ?? prop.Name;
            properties.Add(new ToolParameter(name, MapClrTypeToJsonType(prop.PropertyType), description));

            if (prop.GetCustomAttribute<RequiredMemberAttribute>() is not null)
                required.Add(name);
        }

        return new ToolParameterSchema(properties, required);
    }

    private static string MapClrTypeToJsonType(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;

        if (underlying == typeof(string)) return "string";
        if (underlying == typeof(int)
            || underlying == typeof(long)
            || underlying == typeof(short)
            || underlying == typeof(byte)) return "integer";
        if (underlying == typeof(double)
            || underlying == typeof(float)
            || underlying == typeof(decimal)) return "number";
        if (underlying == typeof(bool)) return "boolean";
        if (underlying.IsArray
            || (underlying != typeof(string)
                && underlying.GetInterfaces().Any(i =>
                    i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))))
        {
            return "array";
        }

        return "object";
    }

    private static string ToSnakeCase(string name)
        => SnakeCaseRegex().Replace(name, "_$1").TrimStart('_').ToLowerInvariant();

    [GeneratedRegex("([A-Z])")]
    private static partial Regex SnakeCaseRegex();
}
