namespace PuddingPipelineDsl;

public sealed record PipelineOutputField(string Name, string Type, string Description);

public sealed record PipelineComponentCatalogEntry(
    string Kind, string DisplayName, string Category, IReadOnlyList<string> InputPorts,
    IReadOnlyList<string> DynamicPortRules, IReadOnlyList<PipelineOutputField> OutputFields)
{
    public IReadOnlyList<PipelinePortSpec> DefaultOutputPorts => PipelinePortCatalog.GetOutputPorts(Kind);
}

public static partial class PipelinePortCatalog
{
    private static readonly IReadOnlyList<string> Input = Array.AsReadOnly(["in"]);
    private static readonly IReadOnlyList<string> AgentInputs = Array.AsReadOnly(["in", "feedback"]);
    private static readonly IReadOnlyList<PipelineOutputField> AgentFields =
    [
        new("summary", "string", "交付摘要"), new("changedFiles", "string[]", "变更文件"),
        new("headCommitSha", "string", "交付提交"), new("verificationDecision", "string", "门禁裁决"),
        new("subAgentRunId", "string", "实际执行标识"), new("structuredOutput", "any", "节点自定义输出")
    ];

    public static IReadOnlyList<PipelineComponentCatalogEntry> Components { get; } = Array.AsReadOnly<PipelineComponentCatalogEntry>(
    [
        new(PipelineNodeKinds.SubAgent, "子代理", "agent", AgentInputs, ["enableRejectPort"], AgentFields),
        new(PipelineNodeKinds.MainAgent, "主代理", "agent", AgentInputs, ["enableRejectPort"], AgentFields),
        new(PipelineNodeKinds.HumanGate, "人工审批", "agent", Input, [],
            [new("decision", "string", "approved 或 rejected"), new("comment", "string", "审批意见"), new("editedHandoff", "string", "交接内容")]),
        new(PipelineNodeKinds.Checker, "检查器", "jev", Input, [],
            [new("decision", "string", "校验结果"), new("reasonCode", "string", "裁决原因"), new("summary", "string", "校验摘要")]),
        new(PipelineNodeKinds.Judge, "判断器", "jev", Input, ["allowUncertain", "enableErrorPort"],
            [new("verdict", "string", "true、false 或 uncertain"), new("probability", "number", "成立概率"),
             new("confidence", "number", "置信度"), new("reason", "string", "判定依据")]),
        new(PipelineNodeKinds.Scorer, "打分器", "jev", Input, ["threshold", "enableErrorPort"],
            [new("score", "number", "得分"), new("threshold", "number|null", "通过阈值"),
             new("passed", "boolean|null", "是否达标"), new("confidence", "number", "置信度"), new("rationale", "string", "评分依据")]),
        new(PipelineNodeKinds.Classifier, "分类器", "jev", Input, ["choicesJson", "enableErrorPort"],
            [new("category", "string", "分类标签"), new("port", "string", "命中端口"), new("confidence", "number", "置信度")]),
        new(PipelineNodeKinds.CodeExec, "代码执行", "tool", Input, [],
            [new("exitCode", "number", "退出码"), new("stdout", "string", "标准输出"), new("stderr", "string", "错误输出"),
             new("durationMs", "number", "执行毫秒数"), new("parsedJson", "any", "解析后的输出")]),
        new(PipelineNodeKinds.HttpRequest, "HTTP 请求", "tool", Input, [],
            [new("statusCode", "number", "响应状态码"), new("body", "string", "响应正文"),
             new("parsedJson", "any", "解析后的响应"), new("durationMs", "number", "请求毫秒数")]),
        new(PipelineNodeKinds.Tool, "确定性工具", "tool", Input, [], [new("result", "any", "工具结果")]),
        new(PipelineNodeKinds.Counter, "计数器", "flow", Input, ["enableErrorPort"],
            [new("counterKey", "string", "计数键"), new("count", "number", "当前次数"), new("maxCount", "number", "次数上限"),
             new("remaining", "number", "剩余次数"), new("withinLimit", "boolean", "是否在上限内")]),
        new(PipelineNodeKinds.Condition, "条件分支", "flow", Input, ["enableErrorPort"],
            [new("matched", "boolean", "条件是否成立"), new("expression", "string", "条件文本"), new("detail", "string", "匹配说明")]),
        new(PipelineNodeKinds.Delay, "延迟", "flow", Input, ["enableErrorPort"], [new("delaySeconds", "number", "延迟秒数")]),
        new(PipelineNodeKinds.Workflow, "调用工作流", "flow", Input, [],
            [new("results", "object[]", "按原顺序汇总的子工作流结果"), new("count", "number", "子工作流数量")]),
        new(PipelineNodeKinds.Transform, "模板变换", "flow", Input, ["enableErrorPort"], [new("value", "any", "变换结果")]),
        new(PipelineNodeKinds.EventEmit, "事件发射", "flow", Input, ["enableErrorPort"],
            [new("eventType", "string", "事件类型"), new("payload", "any", "事件数据")])
    ]);

    private static readonly Dictionary<string, PipelineComponentCatalogEntry> ByKind =
        Components.ToDictionary(entry => entry.Kind, StringComparer.OrdinalIgnoreCase);

    public static PipelineComponentCatalogEntry? FindComponent(string? kind) =>
        kind is null ? null : ByKind.GetValueOrDefault(kind);

    private static string? CanonicalKind(string? kind) => FindComponent(kind)?.Kind ?? kind;
}
