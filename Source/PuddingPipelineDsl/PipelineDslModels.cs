using System.Text.Json;
using System.Text.Json.Serialization;
using PuddingPipelinePolicy.Contracts;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPipelineDsl;

public static class PipelineIrSchemas
{
    public const string V3 = "pudding.agent-orchestration/v3";
    public const string V3_1 = "pudding.agent-orchestration/v3.1";
}

/// <summary>Workflow 模型路由保留字常量。</summary>
public static class PipelineModelRoutes
{
    /// <summary>显式声明继承当前工作区默认主代理配置的 LLM 路由。</summary>
    public const string InheritWorkspaceDefault = "inherit_workspace_default";
}

public static class PipelineNodeKinds
{
    public const string SubAgent = "subAgent";
    public const string MainAgent = "mainAgent";
    public const string HumanGate = "humanGate";
    public const string Classifier = "classifier";
    public const string Scorer = "scorer";
    public const string Judge = "judge";
    public const string Checker = "checker";
    public const string CodeExec = "codeExec";
    public const string HttpRequest = "httpRequest";
    public const string Tool = "tool";
    public const string Counter = "counter";
    public const string Condition = "condition";
    public const string Delay = "delay";
    public const string Workflow = "workflow";
    public const string Transform = "transform";
    public const string EventEmit = "eventEmit";
    public const string Hook = "hook";
}

public static class PipelineEdgeOutcomes
{
    public const string Completed = "completed";
    public const string Rejected = "rejected";
    public const string Failed = "failed";
    public const string NeedHuman = "needHuman";
    public const string Deferred = "deferred";
    public const string Custom = "custom";

    public static bool IsFeedbackOutcome(string? outcome) =>
        string.Equals(outcome, Rejected, StringComparison.OrdinalIgnoreCase)
        || string.Equals(outcome, Failed, StringComparison.OrdinalIgnoreCase)
        || string.Equals(outcome, NeedHuman, StringComparison.OrdinalIgnoreCase)
        || string.Equals(outcome, Deferred, StringComparison.OrdinalIgnoreCase);

    public static bool IsForwardCompletionOutcome(string? outcome) =>
        string.IsNullOrWhiteSpace(outcome)
        || string.Equals(outcome, Completed, StringComparison.OrdinalIgnoreCase)
        || string.Equals(outcome, Custom, StringComparison.OrdinalIgnoreCase);
}

public enum PipelineTriggerSourceKind
{
    Webhook = 0,
    Channel = 1,
    InternalDomain = 2,
    Message = 3,
    ExplicitCommand = 4
}

public sealed record PipelineTriggerSpec
{
    public required string TriggerId { get; init; }
    public PipelineTriggerSourceKind SourceKind { get; init; } = PipelineTriggerSourceKind.InternalDomain;
    public string SourceAdapter { get; init; } = "task_ledger";
    public required string EventType { get; init; }
    public IReadOnlyDictionary<string, string> Filter { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, string> InputMappings { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
    public bool Enabled { get; init; } = true;
}

public sealed record PipelineNodeHookSpec
{
    public required string HookId { get; init; }
    /// <summary>onEnter | onTurnSettled | onCompleted | onRejected | onFailed | onNeedHuman</summary>
    public string LifecycleEvent { get; init; } = "onCompleted";
    /// <summary>emitEvent | notifyMainAgent | webhook | customHook</summary>
    public string Action { get; init; } = "emitEvent";
    public string? EventType { get; init; }
    public string? PayloadTemplate { get; init; }
    public string? CustomHookId { get; init; }
    public bool Enabled { get; init; } = true;
}

public sealed record PipelineNodeAgentProfile
{
    public string TemplateId { get; init; } = "general-assistant";
    public string Role { get; init; } = "worker";
    public string? RouteKey { get; init; }
    public bool Interactive { get; init; } = true;
    public bool AllowUserChat { get; init; } = true;
    public IReadOnlyList<string> AllowedTools { get; init; } = Array.Empty<string>();
}

public sealed record PipelineL1CheckSpec : PipelineL1CheckRequirement
{
    /// <summary>JsonSchemaMatch 校验节点 JSON 回复或 requiredPaths 指定的文件，默认采用节点 outputSchemaJson。</summary>
    public string? SchemaJson { get; init; }
}

public sealed record PipelineL2CheckerSpec
{
    public bool Enabled { get; init; } = true;
    public string CheckerKind { get; init; } = "classifier_subagent";
    public string? RouteKey { get; init; }
    public string? Rubric { get; init; }
}

public sealed record PipelineCompletionGateSpec
{
    public int MaxVerificationLoops { get; init; } = 3;
    public int NoProgressThreshold { get; init; } = 2;
    public bool RequireL1Pass { get; init; } = true;
    public PipelineExhaustionBehavior ExhaustionBehavior { get; init; } = PipelineExhaustionBehavior.AwaitHuman;
    public IReadOnlyList<PipelineL1CheckSpec> L1Checks { get; init; } = Array.Empty<PipelineL1CheckSpec>();
    public PipelineL2CheckerSpec L2Checker { get; init; } = new();
}

public sealed record PipelineHandoffContractSpec
{
    public bool RequireSummary { get; init; } = true;
    public bool IncludeGitSnapshot { get; init; } = true;
    public string DownstreamContextMode { get; init; } = "append";
    public string? DefaultDownstreamPrompt { get; init; }
}

public sealed record PipelineExecutorPool(string Scope, string RoleTag)
{
    [JsonIgnore]
    public bool IsValid => Scope == "taskCrew" && RoleTag is "coder" or "verifier";
}

public sealed record PipelineNodeSpec
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PipelineExecutorPool? ExecutorPool { get; init; }
    public required string NodeId { get; init; }
    /// <summary>subAgent | mainAgent | checker | tool | humanGate | eventEmit | hook</summary>
    public string Kind { get; init; } = PipelineNodeKinds.SubAgent;
    public required string Title { get; init; }
    public string Objective { get; init; } = string.Empty;
    public string ComponentType { get; init; } = "agent.subagent";
    public string PermissionMode { get; init; } = "readOnly";
    /// <summary>当 Kind == mainAgent 时指定路由目标主代理（为空则路由工作区默认主代理）。</summary>
    public string? TargetAgentId { get; init; }
    /// <summary>当 Kind == eventEmit 时指定发射的自定义事件类型。</summary>
    public string? EmitEventType { get; init; }
    public string? OutputSchemaJson { get; init; }
    public WorkspaceIsolationPolicy? Isolation { get; init; }
    public PipelineApprovalGateMode ApprovalGateMode { get; init; } = PipelineApprovalGateMode.Auto;
    public PipelineNodeAgentProfile? AgentProfile { get; init; }
    // 仅内建确定性组件默认走自身的执行结果。显式配置门禁时，空必验清单仍须拒绝。
    private static readonly PipelineCompletionGateSpec AgentGate = new();
    private static readonly PipelineCompletionGateSpec ComponentGate = new() { RequireL1Pass = false };
    private readonly PipelineCompletionGateSpec? _completionGate;
    public PipelineCompletionGateSpec CompletionGate
    {
        get => _completionGate ?? (PipelinePortCatalog.FindComponent(Kind)?.Kind is PipelineNodeKinds.Transform or PipelineNodeKinds.Condition
            or PipelineNodeKinds.Workflow or PipelineNodeKinds.HumanGate or PipelineNodeKinds.EventEmit
            or PipelineNodeKinds.Classifier or PipelineNodeKinds.Scorer or PipelineNodeKinds.Judge
            or PipelineNodeKinds.CodeExec or PipelineNodeKinds.HttpRequest or PipelineNodeKinds.Delay
            or PipelineNodeKinds.Counter ? ComponentGate : AgentGate);
        init => _completionGate = value;
    }
    public PipelineHandoffContractSpec HandoffContract { get; init; } = new();
    public IReadOnlyList<PipelineNodeHookSpec> Hooks { get; init; } = Array.Empty<PipelineNodeHookSpec>();
    public int? TimeoutSeconds { get; init; }
    /// <summary>可视化编排画布节点坐标（可选，跨画布/YAML/JSON 往返保留）。</summary>
    public double? PositionX { get; init; }
    public double? PositionY { get; init; }
    /// <summary>组件专用参数配置（供 Jev 分类器/打分器/判断器、计数器、Python/C# 代码执行、HTTP 请求、条件分支、延迟与变换组件使用）。</summary>
    [JsonConverter(typeof(FlexibleStringDictionaryConverter))]
    public IReadOnlyDictionary<string, string> Config { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
}

public sealed record PipelineEdgeSpec
{
    public required string EdgeId { get; init; }
    public required string FromNodeId { get; init; }
    public required string ToNodeId { get; init; }
    public string Kind { get; init; } = "control";
    /// <summary>多终态出口端口：completed | rejected | failed | needHuman | deferred | custom</summary>
    public string Outcome { get; init; } = PipelineEdgeOutcomes.Completed;
    public string? SourcePort { get; init; }
    public string TargetPort { get; init; } = "in";
    public bool IsLoopback { get; init; }
    [JsonIgnore]
    public string EffectiveSourcePort => !string.IsNullOrWhiteSpace(SourcePort)
        ? SourcePort : string.IsNullOrWhiteSpace(Outcome) ? PipelineEdgeOutcomes.Completed : Outcome;
    public string Condition { get; init; } = "onSuccess";
    public string? PredicateExpression { get; init; }
    /// <summary>当为回退/重试流向（rejected/failed）时的最大回环次数上限，防止死循环。</summary>
    public int MaxRetries { get; init; } = 2;
    public string? HandoffMode { get; init; }
    public string? HandoffTemplate { get; init; }
}

public sealed record PipelineGraphDocument
{
    public string SchemaVersion { get; init; } = PipelineIrSchemas.V3_1;
    public required string GraphId { get; init; }
    public string WorkspaceId { get; init; } = "default";
    public required string Title { get; init; }
    public string Objective { get; init; } = string.Empty;
    public int MaxConcurrency { get; init; } = 2;
    /// <summary>Workflow 全局默认执行模型路由（格式 provider/model，或显式填 inherit_workspace_default）。</summary>
    public string? DefaultNodeRouteKey { get; init; }
    /// <summary>Workflow 全局默认检查器/判定器模型路由（格式 provider/model，或显式填 inherit_workspace_default）。</summary>
    public string? DefaultCheckerRouteKey { get; init; }
    public WorkspaceIsolationPolicy DefaultIsolation { get; init; } = new();
    public IReadOnlyList<PipelineTriggerSpec> Triggers { get; init; } = Array.Empty<PipelineTriggerSpec>();
    public IReadOnlyList<PipelineNodeSpec> Nodes { get; init; } = Array.Empty<PipelineNodeSpec>();
    public IReadOnlyList<PipelineEdgeSpec> Edges { get; init; } = Array.Empty<PipelineEdgeSpec>();
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
}

public static class PipelineDslJson
{
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var opts = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = true
        };
        opts.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return opts;
    }

    public static string Serialize(PipelineGraphDocument document)
        => JsonSerializer.Serialize(document, Options);
}

/// <summary>允许 YAML/JSON 配置字典中直接写数字或布尔标量（如 maxCount: 3），自动转为字符串。</summary>
public sealed class FlexibleStringDictionaryConverter : JsonConverter<IReadOnlyDictionary<string, string>>
{
    public override IReadOnlyDictionary<string, string> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        if (reader.TokenType == JsonTokenType.Null)
            return dict;
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("Expected object for config dictionary.");

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                return dict;
            var key = reader.GetString() ?? string.Empty;
            reader.Read();
            dict[key] = reader.TokenType switch
            {
                JsonTokenType.String => reader.GetString() ?? string.Empty,
                JsonTokenType.True => "true",
                JsonTokenType.False => "false",
                JsonTokenType.Null => string.Empty,
                JsonTokenType.Number => JsonDocument.ParseValue(ref reader).RootElement.GetRawText(),
                _ => JsonDocument.ParseValue(ref reader).RootElement.GetRawText()
            };
        }
        return dict;
    }

    public override void Write(Utf8JsonWriter writer, IReadOnlyDictionary<string, string> value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var (k, v) in value)
            writer.WriteString(k, v);
        writer.WriteEndObject();
    }
}
