using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using PuddingCode.Abstractions;
using PuddingCode.Agents;
using PuddingCode.Models;
using PuddingCode.Pipelines;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;
using PuddingRuntime.Services.AgentLoop;

namespace PuddingRuntime.Services.Pipelines;

/// <summary>
/// Runtime 侧任务流水线节点子代理与 L2 Checker 分类器执行器（ADR-100 D4/D6）。
/// 每个节点作为主代理的独立派生子代理运行，绑定节点隔离工作目录与权限边界；
/// L2 Checker 以独立只读子代理运行，严格输出五态受控裁决 JSON，解析失败一律 fail-closed。
/// </summary>
public sealed class RuntimeTaskPipelineNodeAgentRunner(
    ISubAgentInvocationService subAgents,
    ILlmConfigService llmConfigs,
    ILogger<RuntimeTaskPipelineNodeAgentRunner> logger,
    IJevDecisionService? jevDecision = null,
    IWorkspaceAgentQueryService? workspaceAgents = null,
    AgentProfileProvider? agentProfiles = null,
    ISubAgentRunStore? runStore = null) : ITaskPipelineNodeAgentRunner
{
    public async Task<PipelineNodeAgentTurnResult> RunNodeTurnAsync(
        PipelineNodeAgentTurnRequest request,
        CancellationToken cancellationToken = default)
    {
        var isMainAgentRoute = string.Equals(request.Node.Kind, PipelineNodeKinds.MainAgent, StringComparison.OrdinalIgnoreCase);
        var resolved = await ResolveLlmConfigAsync(
            request.WorkspaceId,
            nodeRouteKey: request.Node.AgentProfile?.RouteKey,
            runDefaultRouteKey: request.RunDefaultRouteKey,
            graphDefaultRouteKey: request.GraphDefaultRouteKey,
            targetAgentId: request.Node.TargetAgentId,
            allowTargetAgentImplicitRoute: isMainAgentRoute,
            cancellationToken);
        if (!resolved.Success || resolved.Config is null)
        {
            return new PipelineNodeAgentTurnResult
            {
                Succeeded = false,
                Error = resolved.Error ?? $"节点 '{request.Node.NodeId}' 未配置可用模型路由。请在 Workflow 模板（节点属性 / 全局默认模型）中显式指定，或在启动 Workflow 时选择模型。"
            };
        }

        var providerId = resolved.ProviderId!;
        var modelId = resolved.ModelId!;
        var llmConfig = resolved.Config;
        var profile = request.Node.AgentProfile ?? new PipelineNodeAgentProfile();
        var explicitWrite = string.Equals(request.Node.PermissionMode, "explicitWrite", StringComparison.OrdinalIgnoreCase);

        var historyBlock = BuildConversationContext(request);
        var safeParentSessionId = SanitizeSessionId(request.RootSessionId, $"ws-{Sanitize(request.WorkspaceId)}-main");
        var allowWriteOrShell = explicitWrite || isMainAgentRoute;
        var hasExplicitAllowedTools = profile.AllowedTools is { Count: > 0 };
        var result = await subAgents.InvokeAsync(new SubAgentInvocationRequest
        {
            ParentSessionId = safeParentSessionId,
            WorkspaceId = request.WorkspaceId,
            WorkingDirectory = request.WorkingDirectoryPath,
            ParentAgentInstanceId = CreateOwnerId(request.WorkspaceId, request.RunId),
            ParentAgentId = isMainAgentRoute ? SanitizeSessionId(request.Node.TargetAgentId, "default") : "pipeline-main",
            TemplateId = profile.TemplateId,
            Task = request.Prompt,
            ExpectedOutputContract = CanonicalWorkReport.ExpectedOutputContract,
            DelegationProtocol = isMainAgentRoute ? "pudding-workflow-main-agent/v1" : "pudding-task-pipeline/v3",
            IsAsync = false,
            LlmConfig = llmConfig,
            LlmProfile = new LlmInvocationProfile
            {
                ProviderId = providerId,
                ProfileId = isMainAgentRoute ? "pipeline.main-agent" : $"pipeline.{Sanitize(profile.Role)}",
                ModelId = modelId,
                Role = isMainAgentRoute ? "main-agent" : profile.Role
            },
            ParentContextSnapshot = historyBlock,
            CapabilityPolicy = new CapabilityPolicy
            {
                AllowFileWrite = allowWriteOrShell,
                AllowShellExecution = allowWriteOrShell,
                AllowNetworkAccess = false,
                AllowedToolNames = hasExplicitAllowedTools ? profile.AllowedTools : Array.Empty<string>(),
                DefaultToolNames = hasExplicitAllowedTools
                    ? Array.Empty<string>()
                    : (allowWriteOrShell ? DefaultWriteSubAgentTools : DefaultReadOnlySubAgentTools),
                RequiresGrantToolNames = Array.Empty<string>()
            },
            // 流水线节点由完成门禁与最终回复直接回收结果，不绑定 TaskPlanStore，避免注入不存在的 report_task_result 约束
            TaskPlanId = null,
            TaskNodeId = request.Node.NodeId,
            RoleInPlan = isMainAgentRoute ? "main-agent" : profile.Role,
            AllowSubDelegation = isMainAgentRoute,
            AllowAgentCreation = false,
            AssignedObjective = request.Node.Objective,
            PermissionMode = allowWriteOrShell ? SubAgentPermissionModes.Inherit : SubAgentPermissionModes.Low,
            TimeoutSeconds = request.Node.TimeoutSeconds,
            InvocationId = $"{SanitizeSessionId(request.RunId, "run")}-{Sanitize(request.Node.NodeId)}-l{request.LoopIndex}-{Guid.NewGuid():N}"[..48],
            OriginToolId = isMainAgentRoute ? "workflow_main_agent" : "task_pipeline"
        }, cancellationToken);

        var succeeded = string.Equals(result.Status, "completed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(result.Status, "succeeded", StringComparison.OrdinalIgnoreCase);
        var budgetExhausted = string.Equals(result.Status, "budget_exhausted", StringComparison.OrdinalIgnoreCase);

        var toolCallsJson = await BuildToolCallsJsonAsync(result.RunId, result.SubSessionId, cancellationToken);

        return new PipelineNodeAgentTurnResult
        {
            Succeeded = succeeded,
            Reply = result.Reply?.Trim() ?? string.Empty,
            ToolCallsJson = toolCallsJson,
            SubAgentRunId = result.RunId,
            ActualSubSessionId = result.SubSessionId,
            Error = succeeded ? null : (result.Error ?? $"SubAgent ended with status '{result.Status}'."),
            BudgetExhausted = budgetExhausted,
            ResolvedRouteKey = $"{providerId}/{modelId}",
            ResolvedRouteSource = resolved.Source
        };
    }

    /// <summary>
    /// 从子代理运行归档回读工具审计，生成节点消息的结构化工具调用轨迹；归档不可用时静默降级为空。
    /// </summary>
    private async Task<string?> BuildToolCallsJsonAsync(string? subAgentRunId, string? subSessionId, CancellationToken cancellationToken)
    {
        if (runStore is null || string.IsNullOrWhiteSpace(subAgentRunId))
            return null;
        try
        {
            var archive = await runStore.GetRunArchiveAsync(subAgentRunId, cancellationToken);
            if (archive is null || archive.Tools.Count == 0)
                return null;
            return JsonSerializer.Serialize(new
            {
                subAgentRunId,
                subSessionId,
                steps = archive.Tools.Select((t, i) => new
                {
                    step = i + 1,
                    toolCallId = t.ToolCallId,
                    tool = t.ToolName,
                    success = t.Success,
                    durationMs = t.DurationMs,
                    outputLength = t.OutputLength,
                    error = t.ErrorMessage
                })
            }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "[TaskPipeline] Failed to load tool trace for sub-agent run {RunId}", subAgentRunId);
            return null;
        }
    }

    public async Task<PipelineL2CheckerVerdict> EvaluateNodeTurnAsync(
        PipelineCheckerRequest request,
        CancellationToken cancellationToken = default)
    {
        var checkerSpec = request.Node.CompletionGate.L2Checker;
        var resolved = await ResolveLlmConfigAsync(
            request.WorkspaceId,
            nodeRouteKey: checkerSpec.RouteKey ?? request.Node.AgentProfile?.RouteKey,
            runDefaultRouteKey: request.RunDefaultCheckerRouteKey,
            graphDefaultRouteKey: request.GraphDefaultCheckerRouteKey,
            targetAgentId: request.Node.TargetAgentId,
            allowTargetAgentImplicitRoute: false,
            cancellationToken);
        if (!resolved.Success || resolved.Config is null)
        {
            return new PipelineL2CheckerVerdict
            {
                Decision = PipelineVerificationDecision.NeedHuman,
                ReasonCode = "checker_route_unavailable",
                Summary = resolved.Error ?? "未配置可用的 Checker 模型路由，无法自动验证节点完成状态。",
                QuestionForHuman = "请在 Workflow 全局配置、节点检查器或启动参数中显式指定检查器模型路由，或人工审阅本节点输出。",
                ParseSucceeded = false
            };
        }

        var providerId = resolved.ProviderId!;
        var modelId = resolved.ModelId!;
        var llmConfig = resolved.Config;
        var checkerPrompt = BuildCheckerPrompt(request);

        try
        {
            var result = await subAgents.InvokeAsync(new SubAgentInvocationRequest
            {
                ParentSessionId = $"checker-{SanitizeSessionId(request.RunId, "run")}",
                WorkspaceId = request.WorkspaceId,
                ParentAgentInstanceId = CreateOwnerId(request.WorkspaceId, $"checker-{request.RunId}"),
                ParentAgentId = "pipeline-checker",
                TemplateId = "general-assistant",
                Task = checkerPrompt,
                DelegationProtocol = "pudding-pipeline-checker/v1",
                IsAsync = false,
                LlmConfig = llmConfig,
                LlmProfile = new LlmInvocationProfile
                {
                    ProviderId = providerId,
                    ProfileId = "pipeline.checker",
                    ModelId = modelId,
                    Role = "checker"
                },
                CapabilityPolicy = new CapabilityPolicy
                {
                    AllowFileWrite = false,
                    AllowShellExecution = false,
                    AllowNetworkAccess = false,
                    AllowedToolNames = Array.Empty<string>(),
                    DefaultToolNames = Array.Empty<string>(),
                    RequiresGrantToolNames = Array.Empty<string>()
                },
                // L2 Checker 不绑定 TaskPlanStore
                TaskPlanId = null,
                TaskNodeId = $"{request.Node.NodeId}-checker",
                RoleInPlan = "checker",
                AllowSubDelegation = false,
                AllowAgentCreation = false,
                PermissionMode = SubAgentPermissionModes.None,
                TimeoutSeconds = 90,
                InvocationId = $"chk-{SanitizeSessionId(request.RunId, "run")}-{Sanitize(request.Node.NodeId)}-l{request.LoopIndex}-{Guid.NewGuid():N}"[..48],
                OriginToolId = "task_pipeline_checker"
            }, cancellationToken);

            return ParseCheckerVerdict(result.Reply);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[TaskPipelineChecker] Checker invocation failed for run={RunId} node={NodeId}", request.RunId, request.Node.NodeId);
            return new PipelineL2CheckerVerdict
            {
                Decision = PipelineVerificationDecision.NeedHuman,
                ReasonCode = "checker_invocation_failed",
                Summary = $"检查器调用异常：{ex.Message}",
                QuestionForHuman = "自动检查器调用异常，请人工确认节点状态。",
                ParseSucceeded = false
            };
        }
    }

    /// <summary>
    /// 使用已接入的 IJevDecisionService 执行分类器（Choice）、打分器（Score）与判断器（Noul）基础组件。
    /// </summary>
    public async Task<PipelineOperatorEvalResult> EvaluateOperatorNodeAsync(
        PipelineOperatorEvalRequest request,
        CancellationToken cancellationToken = default)
    {
        if (jevDecision is null)
        {
            return new PipelineOperatorEvalResult
            {
                Succeeded = false,
                Passed = false,
                Error = "宿主未注入 IJevDecisionService，请检查 Jev 服务注册与配置。"
            };
        }

        var cfg = request.Node.Config;
        var kind = request.Node.Kind.Trim().ToLowerInvariant();
        var instructions = cfg.TryGetValue("instructions", out var ins) && !string.IsNullOrWhiteSpace(ins)
            ? ins
            : (string.IsNullOrWhiteSpace(request.Node.Objective) ? request.Node.Title : request.Node.Objective);
        var modelId = cfg.TryGetValue("modelId", out var mid) && !string.IsNullOrWhiteSpace(mid) ? mid.Trim() : null;

        JevQuestion question;
        if (kind == "classifier")
        {
            Dictionary<string, string?>? choices = null;
            if (cfg.TryGetValue("choicesJson", out var cj) && !string.IsNullOrWhiteSpace(cj))
            {
                try { choices = JsonSerializer.Deserialize<Dictionary<string, string?>>(cj); }
                catch { /* fallback below */ }
            }
            choices ??= new Dictionary<string, string?>
            {
                ["bug"] = "缺陷修复或异常问题",
                ["feature"] = "新功能或增强需求",
                ["other"] = "其他类型任务"
            };
            question = new JevQuestion
            {
                Name = "result",
                Type = JevQuestionType.Choice,
                Instructions = instructions,
                ChoiceCriteria = choices
            };
        }
        else if (kind == "scorer")
        {
            List<string>? criteria = null;
            if (cfg.TryGetValue("scoreCriteriaJson", out var scj) && !string.IsNullOrWhiteSpace(scj))
            {
                try { criteria = JsonSerializer.Deserialize<List<string>>(scj); }
                catch { /* fallback below */ }
            }
            criteria ??= ["1 - 不可接受", "2 - 较差", "3 - 合格", "4 - 良好", "5 - 优秀"];
            question = new JevQuestion
            {
                Name = "result",
                Type = JevQuestionType.Score,
                Instructions = instructions,
                ScoreCriteria = criteria
            };
        }
        else
        {
            // judge -> JevQuestionType.Noul (0..1 校准概率真/假判断)
            var trueCrit = cfg.TryGetValue("trueCriteria", out var tc) && !string.IsNullOrWhiteSpace(tc) ? tc : null;
            var falseCrit = cfg.TryGetValue("falseCriteria", out var fc) && !string.IsNullOrWhiteSpace(fc) ? fc : null;
            question = new JevQuestion
            {
                Name = "result",
                Type = JevQuestionType.Noul,
                Instructions = instructions,
                NoulCriteria = (trueCrit is not null || falseCrit is not null)
                    ? new JevBoolCriteria { True = trueCrit, False = falseCrit }
                    : null
            };
        }

        try
        {
            var stateNode = JsonValue.Create(string.IsNullOrWhiteSpace(request.InputText) ? "(empty)" : request.InputText);
            var res = await jevDecision.DecideAsync(new JevDecisionRequest
            {
                State = stateNode,
                Questions = [question],
                ModelId = modelId
            }, cancellationToken);

            var ans = res.GetAnswer("result");
            if (ans is null)
            {
                return new PipelineOperatorEvalResult
                {
                    Succeeded = false,
                    Passed = false,
                    Error = "Jev 决策响应缺少 'result' 字段。"
                };
            }

            var rawJson = JsonSerializer.Serialize(ans, PipelineDslJson.Options);
            if (kind == "classifier")
            {
                var expected = cfg.TryGetValue("expectedChoice", out var exp) && !string.IsNullOrWhiteSpace(exp) ? exp.Trim() : null;
                var passed = expected is null || string.Equals(ans.Choice, expected, StringComparison.OrdinalIgnoreCase);
                return new PipelineOperatorEvalResult
                {
                    Succeeded = true,
                    Passed = passed,
                    SelectedLabel = ans.Choice,
                    Confidence = ans.Confidence,
                    RawJson = rawJson,
                    SummaryMarkdown = $"**Jev 分类器结果**：选中 `{ans.Choice ?? "null"}`（置信度 `{ans.Confidence?.ToString("P1", CultureInfo.InvariantCulture) ?? "n/a"}`，模型 `{res.Model}`）" +
                        (expected is null ? "" : $"；期望标签 `{expected}` → {(passed ? "匹配通过" : "不匹配走打回分支")}")
                };
            }

            if (kind == "scorer")
            {
                var threshold = cfg.TryGetValue("passThreshold", out var pt) && double.TryParse(pt, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : 3.0;
                var scoreVal = ans.Score ?? 0.0;
                var passed = scoreVal >= threshold;
                return new PipelineOperatorEvalResult
                {
                    Succeeded = true,
                    Passed = passed,
                    Score = scoreVal,
                    Confidence = ans.Confidence,
                    SelectedLabel = passed ? "pass" : "reject",
                    RawJson = rawJson,
                    SummaryMarkdown = $"**Jev 打分器结果**：得分 `{scoreVal:F2}`（阈值 `>= {threshold:F2}`，置信度 `{ans.Confidence?.ToString("P1", CultureInfo.InvariantCulture) ?? "n/a"}`，模型 `{res.Model}`）→ **{(passed ? "达标放行" : "未达标打回")}**"
                };
            }

            // judge (noul)
            var trueThreshold = cfg.TryGetValue("trueThreshold", out var tt) && double.TryParse(tt, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsedT)
                ? parsedT
                : 0.5;
            var prob = ans.Noul ?? 0.0;
            var judgedTrue = prob >= trueThreshold;
            return new PipelineOperatorEvalResult
            {
                Succeeded = true,
                Passed = judgedTrue,
                Probability = prob,
                Confidence = ans.Confidence,
                SelectedLabel = judgedTrue ? "true" : "false",
                RawJson = rawJson,
                SummaryMarkdown = $"**Jev 判断器结果**：成立概率 `{prob:P1}`（阈值 `>= {trueThreshold:P0}`，模型 `{res.Model}`）→ **{(judgedTrue ? "判定为真（通过）" : "判定为假（打回分支）")}**"
            };
        }
        catch (JevDecisionException ex)
        {
            logger.LogWarning(ex, "[TaskPipelineOperator] Jev decision failed code={Code} run={RunId} node={NodeId}", ex.Code, request.RunId, request.Node.NodeId);
            return new PipelineOperatorEvalResult
            {
                Succeeded = false,
                Passed = false,
                Error = $"Jev 算子调用失败 [{ex.Code}]：{ex.Message}"
            };
        }
    }

    internal static PipelineL2CheckerVerdict ParseCheckerVerdict(string? rawReply)
    {
        if (string.IsNullOrWhiteSpace(rawReply))
            return new PipelineL2CheckerVerdict { ParseSucceeded = false, ReasonCode = "checker_empty_reply" };

        var text = rawReply.Trim();
        var fenceStart = text.IndexOf("```", StringComparison.Ordinal);
        if (fenceStart >= 0)
        {
            var firstNewline = text.IndexOf('\n', fenceStart);
            var fenceEnd = text.LastIndexOf("```", StringComparison.Ordinal);
            if (firstNewline > fenceStart && fenceEnd > firstNewline)
                text = text[(firstNewline + 1)..fenceEnd].Trim();
        }

        var objStart = text.IndexOf('{');
        var objEnd = text.LastIndexOf('}');
        if (objStart >= 0 && objEnd > objStart)
            text = text[objStart..(objEnd + 1)];

        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (!root.TryGetProperty("decision", out var decProp) || decProp.ValueKind != JsonValueKind.String)
                return new PipelineL2CheckerVerdict { ParseSucceeded = false, ReasonCode = "checker_missing_decision" };

            if (!Enum.TryParse<PipelineVerificationDecision>(decProp.GetString(), ignoreCase: true, out var decision))
                return new PipelineL2CheckerVerdict { ParseSucceeded = false, ReasonCode = "checker_unknown_decision" };

            return new PipelineL2CheckerVerdict
            {
                Decision = decision,
                Confidence = root.TryGetProperty("confidence", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetDouble() : 0.8,
                ReasonCode = root.TryGetProperty("reasonCode", out var rc) && rc.ValueKind == JsonValueKind.String ? rc.GetString() ?? "" : "",
                Summary = root.TryGetProperty("summary", out var sm) && sm.ValueKind == JsonValueKind.String ? sm.GetString() ?? "" : "",
                FeedbackToSubAgent = root.TryGetProperty("feedbackToSubAgent", out var fb) && fb.ValueKind == JsonValueKind.String ? fb.GetString() : null,
                QuestionForHuman = root.TryGetProperty("questionForHuman", out var qh) && qh.ValueKind == JsonValueKind.String ? qh.GetString() : null,
                DeferSeconds = root.TryGetProperty("deferSeconds", out var ds) && ds.ValueKind == JsonValueKind.Number ? ds.GetInt32() : null,
                ParseSucceeded = true
            };
        }
        catch
        {
            return new PipelineL2CheckerVerdict { ParseSucceeded = false, ReasonCode = "checker_json_parse_error" };
        }
    }

    private sealed record ResolvedPipelineLlmRoute(
        bool Success,
        string? ProviderId = null,
        string? ModelId = null,
        LlmConfig? Config = null,
        string? Source = null,
        string? Error = null);

    /// <summary>
    /// 严格显式四层模型路由解析（禁止盲取列表第一个模型，未配置或配置无效一律 Fail-Fast）：
    /// 1. 节点属性显式指定（agentProfile.routeKey / l2Checker.routeKey）
    /// 2. 启动 Workflow 时显式指定（run.defaultNodeRouteKey / run.defaultCheckerRouteKey）
    /// 3. Workflow 模板全局默认配置（doc.defaultNodeRouteKey / doc.defaultCheckerRouteKey）
    /// 4. 仅当上述任一层显式声明为 <see cref="PipelineModelRoutes.InheritWorkspaceDefault"/>（或 mainAgent 路由目标）时，
    ///    才继承当前工作区默认主代理配置的模型路由。
    /// </summary>
    private async Task<ResolvedPipelineLlmRoute> ResolveLlmConfigAsync(
        string workspaceId,
        string? nodeRouteKey,
        string? runDefaultRouteKey,
        string? graphDefaultRouteKey,
        string? targetAgentId,
        bool allowTargetAgentImplicitRoute,
        CancellationToken ct)
    {
        var candidates = new (string Source, string? RouteKey)[]
        {
            ("node_config", nodeRouteKey),
            ("run_launch_override", runDefaultRouteKey),
            ("workflow_template_default", graphDefaultRouteKey)
        };

        string? selectedToken = null;
        string? selectedSource = null;
        foreach (var (source, key) in candidates)
        {
            if (!string.IsNullOrWhiteSpace(key))
            {
                selectedToken = key.Trim();
                selectedSource = source;
                break;
            }
        }

        // 未在任何层级显式指定：仅 mainAgent 节点允许按 targetAgentId 继承目标主代理配置，其余一律 Fail-Fast
        if (selectedToken is null)
        {
            if (allowTargetAgentImplicitRoute)
            {
                return await ResolveWorkspaceAgentRouteAsync(
                    workspaceId,
                    targetAgentId,
                    sourceLabel: "main_agent_profile",
                    ct);
            }

            return new ResolvedPipelineLlmRoute(
                Success: false,
                Error: "未配置可用模型路由（节点属性、启动参数与 Workflow 模板全局默认均为空）。请在 Workflow 编排器的「全局配置」或节点属性中显式指定模型，或在启动 Workflow 时选择执行模型。");
        }

        // 显式声明继承工作区默认主代理
        if (string.Equals(selectedToken, PipelineModelRoutes.InheritWorkspaceDefault, StringComparison.OrdinalIgnoreCase))
        {
            return await ResolveWorkspaceAgentRouteAsync(
                workspaceId,
                targetAgentId,
                sourceLabel: $"{selectedSource}:inherit_workspace_default",
                ct);
        }

        // 显式 provider/model 路由
        var sep = selectedToken.IndexOf('/');
        if (sep <= 0 || sep >= selectedToken.Length - 1)
        {
            return new ResolvedPipelineLlmRoute(
                Success: false,
                Error: $"模型路由 '{selectedToken}'（来源：{selectedSource}）格式无效，必须为 'providerId/modelId' 或 '{PipelineModelRoutes.InheritWorkspaceDefault}'。");
        }

        var p = selectedToken[..sep].Trim();
        var m = selectedToken[(sep + 1)..].Trim();
        var cfg = llmConfigs.Resolve(p, m);
        if (cfg is null)
        {
            return new ResolvedPipelineLlmRoute(
                Success: false,
                Error: $"显式指定的模型路由 '{p}/{m}'（来源：{selectedSource}）未配置、已禁用或不存在，请检查 LLM 服务商与模型资源池设置。");
        }

        return new ResolvedPipelineLlmRoute(true, p, m, cfg, selectedSource);
    }

    private async Task<ResolvedPipelineLlmRoute> ResolveWorkspaceAgentRouteAsync(
        string workspaceId,
        string? targetAgentId,
        string sourceLabel,
        CancellationToken ct)
    {
        if (workspaceAgents is null || agentProfiles is null || string.IsNullOrWhiteSpace(workspaceId))
        {
            return new ResolvedPipelineLlmRoute(
                Success: false,
                Error: $"无法解析工作区 '{workspaceId}' 的主代理模型路由（缺少工作区 Agent 查询服务）。请直接显式指定 'providerId/modelId'。");
        }

        try
        {
            var agents = await workspaceAgents.ListAgentsAsync(workspaceId, ct);
            var enabled = agents.Where(a => a.IsEnabled && !string.IsNullOrWhiteSpace(a.AgentId)).ToList();

            var ordered = !string.IsNullOrWhiteSpace(targetAgentId)
                ? enabled
                    .Where(a => string.Equals(a.AgentId, targetAgentId, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(a.Name, targetAgentId, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(a.DisplayName, targetAgentId, StringComparison.OrdinalIgnoreCase))
                    .ToList()
                : enabled;

            if (ordered.Count == 0 && !string.IsNullOrWhiteSpace(targetAgentId))
            {
                return new ResolvedPipelineLlmRoute(
                    Success: false,
                    Error: $"工作区 '{workspaceId}' 中未找到已启用的目标 Agent '{targetAgentId}'。");
            }

            foreach (var agent in ordered)
            {
                try
                {
                    var prof = await agentProfiles.LoadAsync(agent.AgentId, ct);
                    var p = prof.LlmConfig.Conscious?.ProviderId ?? prof.Instance.PreferredProviderId;
                    var m = prof.LlmConfig.Conscious?.ModelId ?? prof.Instance.PreferredModelId;
                    if (!string.IsNullOrWhiteSpace(p) && !string.IsNullOrWhiteSpace(m))
                    {
                        var cfg = llmConfigs.Resolve(p.Trim(), m.Trim());
                        if (cfg is not null)
                        {
                            var agentLabel = string.IsNullOrWhiteSpace(agent.DisplayName) ? agent.Name : agent.DisplayName;
                            return new ResolvedPipelineLlmRoute(
                                true,
                                p.Trim(),
                                m.Trim(),
                                cfg,
                                $"{sourceLabel}({agentLabel})");
                        }
                    }
                }
                catch
                {
                    // 单个 Agent profile 读取失败时尝试下一个
                }
            }

            return new ResolvedPipelineLlmRoute(
                Success: false,
                Error: $"工作区 '{workspaceId}' 已启用的主代理均未配置有效 LLM 路由，请为工作区主代理配置模型，或在 Workflow / 启动参数中直接选择模型。");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[TaskPipeline] Failed to resolve workspace agent LLM route for ws={WorkspaceId}.", workspaceId);
            return new ResolvedPipelineLlmRoute(
                Success: false,
                Error: $"读取工作区 '{workspaceId}' 主代理模型路由失败：{ex.Message}");
        }
    }

    private static string BuildConversationContext(PipelineNodeAgentTurnRequest request)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[隔离工作目录边界] 你的所有文件读取、修改与命令执行必须严格限定在目录：{request.WorkingDirectoryPath}");
        sb.AppendLine($"[节点独立会话] SubSessionId={request.SubSessionId}，当前验证轮次={request.LoopIndex}");
        sb.AppendLine("[节点交付约定] 直接在最终回复中给出完整结论、变更文件、验证证据与阻塞项（无需调用 report_task_result）。若缺少关键输入或需要人工确认，请在回复中明确提出具体问题。");

        if (request.ConversationHistory.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("[本节点历史对话与人工干预记录]");
            foreach (var msg in request.ConversationHistory.TakeLast(12))
            {
                sb.AppendLine($"- [{msg.Role} / {msg.AuthorId}] {msg.Content}");
            }
        }
        return sb.ToString();
    }

    private static string BuildCheckerPrompt(PipelineCheckerRequest request)
    {
        var sb = new StringBuilder();
        sb.AppendLine("你是独立的只读流水线完成检查器（Checker Classifier）。");
        sb.AppendLine("你必须严格审查节点执行子代理本轮回复与 L1 确定性证据，判断任务是否真正完成。");
        sb.AppendLine("特别规则：如果子代理只是在向用户提问、请求确认或等待澄清，严禁判为 Handoff，必须输出 NeedHuman！");
        sb.AppendLine();
        sb.AppendLine($"节点：{request.Node.Title} ({request.Node.NodeId})");
        sb.AppendLine($"节点目标：{request.Node.Objective}");
        sb.AppendLine($"当前循环轮次：{request.LoopIndex} / {request.MaxLoops}");
        if (!string.IsNullOrWhiteSpace(request.Node.CompletionGate.L2Checker.Rubric))
            sb.AppendLine($"审查准则：{request.Node.CompletionGate.L2Checker.Rubric}");

        sb.AppendLine();
        sb.AppendLine("## L1 确定性检查结果");
        if (request.L1Results.Count == 0)
            sb.AppendLine("- （未配置 L1 检查项）");
        else
            foreach (var r in request.L1Results)
                sb.AppendLine($"- [{r.CheckId}] required={r.Required} passed={r.Passed} exit={r.ExitCode?.ToString() ?? "n/a"}: {r.Summary}");

        if (request.IsolationSnapshot is not null)
        {
            sb.AppendLine();
            sb.AppendLine($"## 隔离目录变更摘要（hasChanges={request.IsolationSnapshot.HasChanges}）");
            sb.AppendLine(string.IsNullOrWhiteSpace(request.IsolationSnapshot.DiffSummary)
                ? "（无文件变更）"
                : request.IsolationSnapshot.DiffSummary);
        }

        sb.AppendLine();
        sb.AppendLine("## 子代理本轮输出");
        sb.AppendLine(request.SubAgentReply);
        sb.AppendLine();
        sb.AppendLine("""
            请只输出一个合法 JSON 对象（不要输出多余解释）：
            {
              "decision": "Handoff | Continue | NeedHuman | Defer | Abort",
              "confidence": 0.9,
              "reasonCode": "简短英文原因码",
              "summary": "中文结论摘要",
              "feedbackToSubAgent": "若为 Continue，给子代理的具体修复指引，否则 null",
              "questionForHuman": "若为 NeedHuman，提炼需要用户回答的问题，否则 null",
              "deferSeconds": 300
            }
            """);
        return sb.ToString();
    }

    private static string CreateOwnerId(string workspaceId, string seed)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{workspaceId}\n{seed}"));
        return $"pipeline-{Convert.ToHexStringLower(hash)[..24]}";
    }

    private static readonly string[] DefaultReadOnlySubAgentTools =
    [
        "file_read", "list_dir", "file_search", "search_grep",
        "code_outline", "code_symbol_search", "code_summary"
    ];

    private static readonly string[] DefaultWriteSubAgentTools =
    [
        "file_read", "file_write", "file_patch", "list_dir", "file_search",
        "search_grep", "code_outline", "code_symbol_search", "code_summary",
        "shell", "terminal_start", "terminal_wait", "terminal_read", "terminal_status"
    ];

    private static string SanitizeSessionId(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;
        var chars = value.Trim().Select(c =>
            char.IsLetterOrDigit(c) || c == '_' || c == '.' || c == '-' ? c : '-').ToArray();
        var cleaned = new string(chars).Trim('-');
        return cleaned.Length == 0 ? fallback : cleaned;
    }

    private static string Sanitize(string role)
    {
        var token = new string(role.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        return token.Length == 0 ? "worker" : token;
    }
}
