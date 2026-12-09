using PuddingPipelinePolicy.Contracts;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPipelineDsl;

/// <summary>
/// C# 强类型工作流 Fluent Builder（ADR-100 D8）：
/// 最终编译输出与 JSON/JS DSL 完全一致的不可变 JSON IR v3 文档。
/// </summary>
public sealed class PipelineGraphBuilder
{
    private readonly string graphId;
    private readonly string title;
    private string workspaceId = "default";
    private string objective = string.Empty;
    private int maxConcurrency = 2;
    private string? defaultNodeRouteKey;
    private string? defaultCheckerRouteKey;
    private WorkspaceIsolationPolicy defaultIsolation = new();
    private readonly List<PipelineTriggerSpec> triggers = [];
    private readonly List<PipelineNodeSpec> nodes = [];
    private readonly List<PipelineEdgeSpec> edges = [];
    private readonly Dictionary<string, string> metadata = new(StringComparer.Ordinal);

    private PipelineGraphBuilder(string graphId, string title)
    {
        this.graphId = graphId;
        this.title = title;
    }

    public static PipelineGraphBuilder Create(string graphId, string title)
    {
        if (string.IsNullOrWhiteSpace(graphId))
            throw new ArgumentException("GraphId is required.", nameof(graphId));
        if (string.IsNullOrWhiteSpace(title))
            throw new ArgumentException("Title is required.", nameof(title));
        return new PipelineGraphBuilder(graphId.Trim(), title.Trim());
    }

    public PipelineGraphBuilder InWorkspace(string id)
    {
        workspaceId = string.IsNullOrWhiteSpace(id) ? "default" : id.Trim();
        return this;
    }

    public PipelineGraphBuilder WithObjective(string value)
    {
        objective = value ?? string.Empty;
        return this;
    }

    public PipelineGraphBuilder WithMaxConcurrency(int concurrency)
    {
        maxConcurrency = Math.Clamp(concurrency, 1, 16);
        return this;
    }

    public PipelineGraphBuilder WithDefaultNodeRouteKey(string? routeKey)
    {
        defaultNodeRouteKey = string.IsNullOrWhiteSpace(routeKey) ? null : routeKey.Trim();
        return this;
    }

    public PipelineGraphBuilder WithDefaultCheckerRouteKey(string? routeKey)
    {
        defaultCheckerRouteKey = string.IsNullOrWhiteSpace(routeKey) ? null : routeKey.Trim();
        return this;
    }

    public PipelineGraphBuilder WithDefaultIsolation(WorkspaceIsolationPolicy policy)
    {
        defaultIsolation = policy ?? new WorkspaceIsolationPolicy();
        return this;
    }

    public PipelineGraphBuilder OnTrigger(PipelineTriggerSpec trigger)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        triggers.Add(trigger);
        return this;
    }

    public PipelineGraphBuilder AddNode(PipelineNodeSpec node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (nodes.Any(n => string.Equals(n.NodeId, node.NodeId, StringComparison.Ordinal)))
            throw new InvalidOperationException($"Duplicate nodeId '{node.NodeId}'.");
        nodes.Add(node);
        return this;
    }

    public PipelineGraphBuilder AddSubAgentNode(
        string nodeId,
        string nodeTitle,
        string nodeObjective,
        string role,
        bool explicitWrite = false,
        PipelineApprovalGateMode approvalGate = PipelineApprovalGateMode.Auto,
        WorkspaceIsolationPolicy? isolation = null,
        PipelineCompletionGateSpec? completionGate = null,
        PipelineHandoffContractSpec? handoff = null,
        string? routeKey = null)
    {
        return AddNode(new PipelineNodeSpec
        {
            NodeId = nodeId,
            Kind = "subAgent",
            Title = nodeTitle,
            Objective = nodeObjective,
            ComponentType = "builtin.subagent",
            PermissionMode = explicitWrite ? "explicitWrite" : "readOnly",
            ApprovalGateMode = approvalGate,
            Isolation = isolation,
            AgentProfile = new PipelineNodeAgentProfile
            {
                Role = role,
                RouteKey = routeKey,
                Interactive = true,
                AllowUserChat = true
            },
            CompletionGate = completionGate ?? new PipelineCompletionGateSpec(),
            HandoffContract = handoff ?? new PipelineHandoffContractSpec()
        });
    }

    public PipelineGraphBuilder AddToolNode(
        string nodeId,
        string nodeTitle,
        string componentType,
        string nodeObjective = "",
        PipelineApprovalGateMode approvalGate = PipelineApprovalGateMode.Auto,
        WorkspaceIsolationPolicy? isolation = null)
    {
        return AddNode(new PipelineNodeSpec
        {
            NodeId = nodeId,
            Kind = "tool",
            Title = nodeTitle,
            Objective = nodeObjective,
            ComponentType = componentType,
            PermissionMode = "explicitWrite",
            ApprovalGateMode = approvalGate,
            Isolation = isolation,
            CompletionGate = new PipelineCompletionGateSpec
            {
                RequireL1Pass = false,
                L2Checker = new PipelineL2CheckerSpec { Enabled = false }
            }
        });
    }

    public PipelineGraphBuilder AddMainAgentNode(
        string nodeId,
        string nodeTitle,
        string nodeObjective,
        string? targetAgentId = null,
        PipelineApprovalGateMode approvalGate = PipelineApprovalGateMode.Auto,
        IReadOnlyList<PipelineNodeHookSpec>? hooks = null)
    {
        return AddNode(new PipelineNodeSpec
        {
            NodeId = nodeId,
            Kind = PipelineNodeKinds.MainAgent,
            Title = nodeTitle,
            Objective = nodeObjective,
            ComponentType = "agent.main",
            PermissionMode = "explicitWrite",
            TargetAgentId = targetAgentId,
            ApprovalGateMode = approvalGate,
            Hooks = hooks ?? Array.Empty<PipelineNodeHookSpec>(),
            CompletionGate = new PipelineCompletionGateSpec
            {
                MaxVerificationLoops = 2,
                RequireL1Pass = false,
                L2Checker = new PipelineL2CheckerSpec { Enabled = false }
            }
        });
    }

    public PipelineGraphBuilder AddHumanGateNode(
        string nodeId,
        string nodeTitle,
        string nodeObjective,
        IReadOnlyList<PipelineNodeHookSpec>? hooks = null)
    {
        return AddNode(new PipelineNodeSpec
        {
            NodeId = nodeId,
            Kind = PipelineNodeKinds.HumanGate,
            Title = nodeTitle,
            Objective = nodeObjective,
            ComponentType = "human.gate",
            PermissionMode = "readOnly",
            ApprovalGateMode = PipelineApprovalGateMode.ApproveBeforeHandoff,
            Hooks = hooks ?? Array.Empty<PipelineNodeHookSpec>(),
            CompletionGate = new PipelineCompletionGateSpec
            {
                RequireL1Pass = false,
                L2Checker = new PipelineL2CheckerSpec { Enabled = false }
            }
        });
    }

    public PipelineGraphBuilder AddEventEmitNode(
        string nodeId,
        string nodeTitle,
        string emitEventType,
        string nodeObjective = "")
    {
        return AddNode(new PipelineNodeSpec
        {
            NodeId = nodeId,
            Kind = PipelineNodeKinds.EventEmit,
            Title = nodeTitle,
            Objective = nodeObjective,
            ComponentType = "event.emit",
            EmitEventType = emitEventType,
            PermissionMode = "readOnly",
            ApprovalGateMode = PipelineApprovalGateMode.Auto,
            CompletionGate = new PipelineCompletionGateSpec
            {
                RequireL1Pass = false,
                L2Checker = new PipelineL2CheckerSpec { Enabled = false }
            }
        });
    }

    public PipelineGraphBuilder Connect(
        string fromNodeId,
        string toNodeId,
        string condition = "onSuccess",
        string kind = "control",
        string? edgeId = null,
        string outcome = PipelineEdgeOutcomes.Completed,
        int maxRetries = 2,
        string? handoffTemplate = null,
        string? sourcePort = null,
        string targetPort = "in",
        bool isLoopback = false)
    {
        var port = string.IsNullOrWhiteSpace(sourcePort) ? outcome : sourcePort;
        var target = string.Equals(targetPort, "in", StringComparison.OrdinalIgnoreCase)
            ? toNodeId : $"{toNodeId}-{targetPort}";
        var id = string.IsNullOrWhiteSpace(edgeId) ? $"edge-{fromNodeId}-{port}-to-{target}" : edgeId.Trim();
        edges.Add(new PipelineEdgeSpec
        {
            EdgeId = id,
            FromNodeId = fromNodeId,
            ToNodeId = toNodeId,
            Kind = kind,
            Outcome = outcome,
            SourcePort = sourcePort,
            TargetPort = targetPort,
            IsLoopback = isLoopback,
            Condition = condition,
            MaxRetries = maxRetries,
            HandoffTemplate = handoffTemplate
        });
        return this;
    }

    public PipelineGraphBuilder WithMetadata(string key, string value)
    {
        metadata[key] = value;
        return this;
    }

    public PipelineGraphDocument Build()
    {
        var doc = new PipelineGraphDocument
        {
            SchemaVersion = PipelineIrSchemas.V3_1,
            GraphId = graphId,
            WorkspaceId = workspaceId,
            Title = title,
            Objective = objective,
            MaxConcurrency = maxConcurrency,
            DefaultNodeRouteKey = defaultNodeRouteKey,
            DefaultCheckerRouteKey = defaultCheckerRouteKey,
            DefaultIsolation = defaultIsolation,
            Triggers = triggers.ToArray(),
            Nodes = nodes.ToArray(),
            Edges = edges.ToArray(),
            Metadata = new Dictionary<string, string>(metadata, StringComparer.Ordinal)
        };

        var validation = PipelineDocumentValidator.Validate(doc);
        if (!validation.IsValid)
        {
            throw new InvalidOperationException(
                "Pipeline graph validation failed: " + string.Join("; ", validation.Errors));
        }

        return doc;
    }
}

/// <summary>内置经典工作流模板目录。</summary>
public static class PipelineBuiltinTemplates
{
    /// <summary>
    /// 经典研发闭环模板：Issue 收集 → 代码处理和修复 → 测试流程节点 → 代码审查 → 提交节点。
    /// </summary>
    public static PipelineGraphDocument CreateIssueToCommitTemplate(
        string workspaceId = "default",
        string graphId = "template-issue-to-commit")
    {
        return PipelineGraphBuilder.Create(graphId, "Issue 收集到代码提交研发流水线")
            .InWorkspace(workspaceId)
            .WithObjective("接收外部或内部 Issue 触发事件，经隔离开发修复、自动测试、独立审查与审批后完成提交。")
            .WithMaxConcurrency(2)
            .WithDefaultNodeRouteKey(PipelineModelRoutes.InheritWorkspaceDefault)
            .WithDefaultCheckerRouteKey(PipelineModelRoutes.InheritWorkspaceDefault)
            .WithDefaultIsolation(new WorkspaceIsolationPolicy
            {
                Mode = WorkspaceIsolationMode.ShareSerialWorktree,
                FallbackMode = WorkspaceIsolationMode.DirectoryWeakIsolation,
                BranchPrefix = "pudding/pipe",
                CleanupOnRunCompleted = true
            })
            .OnTrigger(new PipelineTriggerSpec
            {
                TriggerId = "trigger-issue-intake",
                SourceKind = PipelineTriggerSourceKind.InternalDomain,
                SourceAdapter = "task_ledger",
                EventType = "task.created",
                Filter = new Dictionary<string, string> { ["taskType"] = "bugfix" }
            })
            .AddToolNode(
                "collect-issue",
                "Issue 收集与落库",
                "builtin.task.intake",
                "提取上游事件载荷并结构化整理需求与复现信息。",
                PipelineApprovalGateMode.Auto)
            .AddSubAgentNode(
                "fix-code",
                "代码处理与修复",
                "在隔离分支定位根因并完成最小化代码修复与自测。",
                role: "bugfix-engineer",
                explicitWrite: true,
                approvalGate: PipelineApprovalGateMode.Auto,
                isolation: new WorkspaceIsolationPolicy
                {
                    Mode = WorkspaceIsolationMode.IsolatePerNode,
                    FallbackMode = WorkspaceIsolationMode.DirectoryWeakIsolation
                },
                completionGate: new PipelineCompletionGateSpec
                {
                    MaxVerificationLoops = 4,
                    NoProgressThreshold = 2,
                    RequireL1Pass = true,
                    L1Checks =
                    [
                        new PipelineL1CheckSpec { CheckId = "has-changes", Kind = PipelineL1CheckKind.GitDiffNonEmpty, Required = true }
                    ],
                    L2Checker = new PipelineL2CheckerSpec
                    {
                        Enabled = true,
                        CheckerKind = "classifier_subagent",
                        Rubric = "确认已完成代码修改而非仍在向用户提问；存在未答复提问必须输出 NeedHuman。"
                    }
                },
                handoff: new PipelineHandoffContractSpec
                {
                    RequireSummary = true,
                    IncludeGitSnapshot = true,
                    DownstreamContextMode = "append",
                    DefaultDownstreamPrompt = "请基于上游修复分支执行完整回归测试并补充边界用例。"
                })
            .AddSubAgentNode(
                "run-tests",
                "测试流程节点",
                "执行单元测试与集成测试，验证修复有效且无回归。",
                role: "qa-engineer",
                explicitWrite: true,
                approvalGate: PipelineApprovalGateMode.Auto,
                isolation: new WorkspaceIsolationPolicy
                {
                    Mode = WorkspaceIsolationMode.ShareSerialWorktree,
                    FallbackMode = WorkspaceIsolationMode.DirectoryWeakIsolation
                },
                completionGate: new PipelineCompletionGateSpec
                {
                    MaxVerificationLoops = 3,
                    NoProgressThreshold = 2,
                    L2Checker = new PipelineL2CheckerSpec
                    {
                        Enabled = true,
                        CheckerKind = "classifier_subagent",
                        Rubric = "核对测试已实际执行且全部通过，未出现跳过或伪造结果。"
                    }
                })
            .AddSubAgentNode(
                "code-review",
                "代码审查",
                "以独立只读身份审查代码质量、安全边界与测试充分性。",
                role: "code-reviewer",
                explicitWrite: false,
                approvalGate: PipelineApprovalGateMode.ApproveBeforeHandoff,
                isolation: new WorkspaceIsolationPolicy
                {
                    Mode = WorkspaceIsolationMode.IsolatePerNode,
                    FallbackMode = WorkspaceIsolationMode.DirectoryWeakIsolation
                },
                completionGate: new PipelineCompletionGateSpec
                {
                    MaxVerificationLoops = 2,
                    L2Checker = new PipelineL2CheckerSpec
                    {
                        Enabled = true,
                        CheckerKind = "review_evaluator",
                        Rubric = "给出明确审查结论与阻塞项清单。"
                    }
                })
            .AddToolNode(
                "commit-node",
                "提交节点",
                "builtin.git.commit",
                "在人工确认后提交并归档最终代码变更。",
                PipelineApprovalGateMode.ApproveBeforeStart)
            .AddMainAgentNode(
                "main-agent-triage",
                "主代理异常接管",
                "当子代理修复失败或熔断时，由主代理接管评估根因、决定后续策略或向用户汇报。")
            .Connect("collect-issue", "fix-code")
            .Connect("fix-code", "run-tests")
            .Connect("fix-code", "main-agent-triage", condition: "onFailed", outcome: PipelineEdgeOutcomes.Failed, maxRetries: 1)
            .Connect("run-tests", "code-review")
            .Connect("code-review", "commit-node")
            .Connect("code-review", "fix-code", condition: "onRejected", outcome: PipelineEdgeOutcomes.Rejected, maxRetries: 3, handoffTemplate: "请根据审查意见修正问题并重新测试。")
            .WithMetadata("template", "issue-to-commit")
            .Build();
    }

    /// <summary>内置模板：单步直达主代理处理（用于轻量任务或需要主代理长期记忆的场景）。</summary>
    public static PipelineGraphDocument CreateMainAgentDirectTemplate(
        string workspaceId = "default",
        string graphId = "template-main-agent-direct")
    {
        return PipelineGraphBuilder.Create(graphId, "直达主代理（单步任务）")
            .InWorkspace(workspaceId)
            .WithObjective("将任务直接路由给工作区主代理处理并交付结果，适合轻量或需要主代理全局记忆的任务。")
            .WithMaxConcurrency(1)
            .WithDefaultNodeRouteKey(PipelineModelRoutes.InheritWorkspaceDefault)
            .WithDefaultCheckerRouteKey(PipelineModelRoutes.InheritWorkspaceDefault)
            .WithDefaultIsolation(new WorkspaceIsolationPolicy
            {
                Mode = WorkspaceIsolationMode.DirectoryWeakIsolation,
                FallbackMode = WorkspaceIsolationMode.DirectoryWeakIsolation
            })
            .AddMainAgentNode(
                "main-exec",
                "主代理处理",
                "直接由主代理理解上下文、执行任务并产出交付结果。",
                approvalGate: PipelineApprovalGateMode.Auto,
                hooks:
                [
                    new PipelineNodeHookSpec
                    {
                        HookId = "hook-main-completed",
                        LifecycleEvent = "onCompleted",
                        Action = "emitEvent",
                        EventType = "workflow.main_agent.completed"
                    }
                ])
            .WithMetadata("template", "main-agent-direct")
            .Build();
    }
}
