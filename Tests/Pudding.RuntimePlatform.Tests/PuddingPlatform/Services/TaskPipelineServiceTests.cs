using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using PuddingCode.Configuration;
using PuddingCode.Pipelines;
using PuddingPlatform.Data;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Pipelines;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;
using PuddingWorkspaceIsolation;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPlatformTests.Services;

[TestClass]
[TestCategory("Component.PuddingPlatform")]
public sealed partial class TaskPipelineServiceTests
{
    private string _tempDir = string.Empty;
    private SqliteConnection? _keepAlive;
    private TestDbContextFactory? _dbFactory;

    [TestInitialize]
    public async Task InitAsync()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "pudding-pipe-e2e", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "platform.db");
        var connStr = $"Data Source={dbPath}";
        _keepAlive = new SqliteConnection(connStr);
        await _keepAlive.OpenAsync();
        _dbFactory = new TestDbContextFactory(connStr);
        await using var db = _dbFactory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        db.WorkspaceTasks.AddRange(
            new() { WorkspaceId = "default", TaskId = "task-1001", Title = "修复问题" },
            new() { WorkspaceId = "studio", TaskId = "task-a", Title = "确定接口" },
            new() { WorkspaceId = "studio", TaskId = "task-b", Title = "实现接口" });
        await db.SaveChangesAsync();
        await TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(db);
    }

    [TestMethod]
    [DataRow(CollaborationPlaybooks.Review)]
    [DataRow(CollaborationPlaybooks.Parallel)]
    [DataRow(CollaborationPlaybooks.Direct)]
    public async Task Playbook_RelaysEachCommittedDeliveryBeforeHumanApproval(string graph)
    {
        var runner = new ScriptedPipelineNodeRunner();
        var service = new SqliteTaskPipelineService(_dbFactory!, new WorkspaceIsolationManager(), runner,
            NullLogger<SqliteTaskPipelineService>.Instance, workspaceRootResolver: _ => _tempDir);
        var controller = new PuddingPlatform.Controllers.Api.TaskPipelineApiController(service);
        var listed = await controller.ListDefinitions("studio", default, includePlaybooks: true);
        var result = (Microsoft.AspNetCore.Mvc.OkObjectResult)listed.Result!;
        var definition = ((TaskPipelineDefinitionRecord[])result.Value!).Single(x => x.GraphId == graph);
        var turns = new Dictionary<string, PipelineNodeAgentTurnRequest>();
        foreach (var spec in definition.Document.Nodes)
            runner.EnqueueTurn(spec.NodeId, request =>
            {
                turns.Add(request.Node.NodeId, request);
                return new() { Succeeded = true, ActualSubSessionId = request.SubSessionId, Reply = $"完成产物-{request.Node.NodeId}-123" };
            });
        var run = await service.StartRunAsync(new()
        {
            WorkspaceId = "studio", TaskId = "task-b", GraphId = graph, InitialPrompt = "修复并验证", Actor = "user:admin"
        });
        for (int i = 0; i < definition.Document.Nodes.Count; i++)
        {
            Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run.RunId));
            if (graph == CollaborationPlaybooks.Review && i == 0)
                await service.ApproveNodeAsync(run.RunId, "plan", note: "确认方案", actor: "user:admin");
        }
        Assert.AreEqual(definition.Document.Nodes.Count, turns.Count);
        Assert.AreEqual(turns.Count, turns.Values.Select(t => t.SubSessionId).Distinct().Count());
        foreach (var edge in definition.Document.Edges)
        {
            var prompt = turns[edge.ToNodeId].Prompt;
            StringAssert.Contains(prompt, "完成产物-" + edge.FromNodeId + "-123");
            foreach (var section in new[] { "目标完成度：", "关键产物：", "验证实录：", "风险与下一步：" })
                StringAssert.Contains(prompt, section);
        }
        var last = definition.Document.Nodes.Last().NodeId;
        var current = await service.GetRunAsync(run.RunId);
        Assert.AreEqual(PipelineNodeLifecycleStatus.AwaitingHandoffApproval,
            current!.Nodes.Single(n => n.NodeId == last).Status);
        await service.ApproveNodeAsync(run.RunId, last, note: "终审通过", actor: "user:admin");
    }

    [TestMethod]
    public async Task Playbook_SameReviewerCannotSignImplementation()
    {
        var runner = new ScriptedPipelineNodeRunner();
        foreach (var id in new[] { "plan", "implement", "verify" })
            runner.EnqueueTurn(id, _ => new() { Succeeded = true, ActualSubSessionId = "same", Reply = "完成" });
        var service = new SqliteTaskPipelineService(_dbFactory!, new WorkspaceIsolationManager(), runner,
            NullLogger<SqliteTaskPipelineService>.Instance, workspaceRootResolver: _ => _tempDir);
        var run = await service.StartRunAsync(new() { WorkspaceId = "studio", TaskId = "task-b",
            GraphId = CollaborationPlaybooks.Review, InitialPrompt = "独立验证", Actor = "user:admin" });
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run.RunId));
        await service.ApproveNodeAsync(run.RunId, "plan", note: "确认方案", actor: "user:admin");
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run.RunId));
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run.RunId));
        var current = await service.GetRunAsync(run.RunId);
        Assert.AreEqual(PipelineNodeLifecycleStatus.AwaitingHumanInput,
            current!.Nodes.Single(n => n.NodeId == "verify").Status);
        Assert.IsFalse(current.Handoffs.Any(h => h.FromNodeId == "verify"));
    }

    [TestCleanup]
    public async Task CleanupAsync()
    {
        if (_keepAlive is not null)
        {
            await _keepAlive.CloseAsync();
            await _keepAlive.DisposeAsync();
        }
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    [TestMethod]
    [DataRow("data")]
    [DataRow("project")]
    [DataRow("definition")]
    [DataRow("run")]
    public async Task ProjectBasePath_LeaseHonorsRepositoryPriorityAndKeepsStorageManaged(string winner)
    {
        var paths = PuddingDataPaths.FromRoot(Path.Combine(_tempDir, "data"));
        var cache = new WorkspaceProjectRootCache();
        var project = Directory.CreateDirectory(Path.Combine(_tempDir, "project")).FullName;
        var definition = Directory.CreateDirectory(Path.Combine(_tempDir, "definition")).FullName;
        var input = Directory.CreateDirectory(Path.Combine(_tempDir, "run")).FullName;
        cache.Set("studio", winner == "data" ? null : project);
        var isolation = new Mock<IWorkspaceIsolationManager>();
        var manager = new WorkspaceIsolationManager();
        isolation.Setup(i => i.AcquireAsync(It.IsAny<WorkspaceIsolationAcquireRequest>(), It.IsAny<CancellationToken>()))
            .Returns((WorkspaceIsolationAcquireRequest request, CancellationToken ct) => manager.AcquireAsync(request, ct));
        isolation.Setup(i => i.CaptureSnapshotAsync(It.IsAny<WorkspaceIsolationLease>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns((WorkspaceIsolationLease l, bool commit, string? msg, CancellationToken ct) =>
                manager.CaptureSnapshotAsync(l, commit, msg, ct));
        var service = new SqliteTaskPipelineService(_dbFactory!, isolation.Object, new ScriptedPipelineNodeRunner(),
            NullLogger<SqliteTaskPipelineService>.Instance, paths, projectRoots: new WorkspaceProjectRootResolver(paths, cache));
        var metadata = new Dictionary<string, string>();
        if (winner is "definition" or "run") metadata["repoPath"] = definition;
        await service.SaveDefinitionFromDslAsync(new()
        {
            WorkspaceId = "studio", Language = "json",
            Source = JsonSerializer.Serialize(new
            {
                graphId = "root-test", title = "Root test", metadata,
                defaultIsolation = new { mode = "directoryWeakIsolation" },
                nodes = new[] { new { nodeId = "collect", title = "Collect", kind = "tool", componentType = "builtin.task.intake",
                    completionGate = new { l1Checks = new[] { new { checkId = "intake", kind = "requiredArtifactsExist", requiredPaths = new[] { "intake.json" } } } } } }
            })
        });
        var run = await service.StartRunAsync(new()
        {
            WorkspaceId = "studio", GraphId = "root-test", Title = "Collect input",
            InputPayloadJson = winner == "run" ? JsonSerializer.Serialize(new { repositoryPath = input }) : null
        });
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run.RunId));
        var node = (await service.GetRunAsync(run.RunId))!.Nodes.Single();
        Assert.AreEqual(PipelineNodeLifecycleStatus.Completed, node.Status);
        var dataRoot = paths.WorkspaceRoot("studio");
        var storage = Path.Combine(dataRoot, ".pudding-pipelines");
        var expectedRepo = winner == "data" ? dataRoot : Path.Combine(_tempDir, winner);
        isolation.Verify(i => i.AcquireAsync(It.Is<WorkspaceIsolationAcquireRequest>(r =>
            r.WorkspaceRoot == expectedRepo && r.PipelineStorageRoot == storage), It.IsAny<CancellationToken>()), Times.Once);
        StringAssert.StartsWith(node.WorkingDirectoryPath!, storage + Path.DirectorySeparatorChar);
        foreach (var repo in new[] { project, definition, input })
            Assert.IsFalse(Directory.Exists(Path.Combine(repo, ".pudding-pipelines")));
    }

    [TestMethod]
    public async Task EndToEndWorkflow_SubAgentQuestionPausesForHuman_HandoffEditedAndApproved_RollbackWorks()
    {
        var workspaceDir = Path.Combine(_tempDir, "ws-default");
        Directory.CreateDirectory(workspaceDir);
        var runner = new ScriptedPipelineNodeRunner();
        var service = new SqliteTaskPipelineService(
            _dbFactory!,
            new WorkspaceIsolationManager(),
            runner,
            NullLogger<SqliteTaskPipelineService>.Instance,
            dataPaths: null,
            workspaceRootResolver: _ => workspaceDir);

        // 1. 使用声明式 JS DSL 定义一条 3 节点流水线（修复 -> 测试[审批] -> 提交）
        const string jsDsl = """
            export default definePipeline({
              graphId: 'e2e-fix-flow',
              title: '三节点研发闭环',
              defaultIsolation: { mode: 'directoryWeakIsolation' },
              triggers: [
                {
                  triggerId: 'on-bug',
                  sourceKind: 'internalDomain',
                  sourceAdapter: 'task_ledger',
                  eventType: 'task.created',
                  filter: { taskType: 'bugfix' }
                }
              ],
              nodes: [
                {
                  nodeId: 'fix',
                  title: '代码修复',
                  kind: 'subAgent',
                  permissionMode: 'explicitWrite',
                  approvalGateMode: 'auto',
                  completionGate: {
                    maxVerificationLoops: 3,
                    l1Checks: [{ checkId: 'has-file', kind: 'gitDiffNonEmpty', required: true }],
                    l2Checker: { enabled: true }
                  }
                },
                {
                  nodeId: 'test',
                  title: '回归测试',
                  kind: 'subAgent',
                  permissionMode: 'readOnly',
                  approvalGateMode: 'approveBeforeHandoff',
                  completionGate: {
                    maxVerificationLoops: 2,
                    l1Checks: [{ checkId: 'report', kind: 'requiredArtifactsExist', requiredPaths: ['report.json'] }],
                    l2Checker: { enabled: true }
                  }
                },
                {
                  nodeId: 'commit',
                  title: '提交交付',
                  kind: 'tool',
                  componentType: 'builtin.git.commit',
                  completionGate: { requireL1Pass: false },
                  approvalGateMode: 'auto'
                }
              ],
              edges: [
                { edgeId: 'e1', fromNodeId: 'fix', toNodeId: 'test' },
                { edgeId: 'e2', fromNodeId: 'test', toNodeId: 'commit' }
              ]
            });
            """;

        var def = await service.SaveDefinitionFromDslAsync(new SavePipelineDslRequest
        {
            WorkspaceId = "default",
            Source = jsDsl,
            Language = "js",
            Actor = "user:admin"
        });
        Assert.AreEqual(1, def.CurrentRevision);

        // 2. 通过多源事件触发器启动（并验证幂等去重）
        var dispatch1 = await service.DispatchTriggerEventAsync(new PipelineTriggerEventEnvelope
        {
            SourceKind = PipelineTriggerSourceKind.InternalDomain,
            SourceAdapter = "task_ledger",
            EventType = "task.created",
            WorkspaceId = "default",
            IdempotencyKey = "task:1001:created",
            TaskId = "task-1001",
            Attributes = new Dictionary<string, string> { ["taskType"] = "bugfix" },
            PayloadJson = "{\"issue\":\"NRE in parser\"}"
        });
        Assert.IsFalse(dispatch1.Deduplicated);
        Assert.AreEqual(1, dispatch1.TriggeredRunIds.Count);

        var dispatchDup = await service.DispatchTriggerEventAsync(new PipelineTriggerEventEnvelope
        {
            SourceKind = PipelineTriggerSourceKind.InternalDomain,
            SourceAdapter = "task_ledger",
            EventType = "task.created",
            WorkspaceId = "default",
            IdempotencyKey = "task:1001:created",
            TaskId = "task-1001",
            Attributes = new Dictionary<string, string> { ["taskType"] = "bugfix" }
        });
        Assert.IsTrue(dispatchDup.Deduplicated);
        Assert.AreEqual(dispatch1.TriggeredRunIds[0], dispatchDup.TriggeredRunIds[0]);

        var runId = dispatch1.TriggeredRunIds[0];

        // 3. 第一轮 fix：子代理仅提问不改文件 -> Checker 判 NeedHuman -> 必须停在 AwaitingHumanInput，绝不判完成！
        runner.EnqueueTurn("fix", _ => new PipelineNodeAgentTurnResult
        {
            Succeeded = true,
            Reply = "请问需要保留旧版解析接口的兼容层吗？"
        });
        runner.EnqueueChecker("fix", _ => new PipelineL2CheckerVerdict
        {
            Decision = PipelineVerificationDecision.NeedHuman,
            ReasonCode = "subagent_asked_clarifying_question",
            Summary = "子代理正在向用户确认需求，尚未产出修复代码。",
            QuestionForHuman = "请问需要保留旧版解析接口的兼容层吗？",
            ParseSucceeded = true
        });

        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(runId));
        var afterQuestion = (await service.GetRunAsync(runId))!;
        Assert.AreEqual(TaskPipelineRunStatus.AwaitingHumanInput, afterQuestion.Status);
        var fixNode = afterQuestion.Nodes.First(n => n.NodeId == "fix");
        Assert.AreEqual(PipelineNodeLifecycleStatus.AwaitingHumanInput, fixNode.Status);
        StringAssert.Contains(fixNode.LastQuestionForHuman, "兼容层");

        // 4. 用户在节点独立对话窗口回复 -> 恢复 fix -> 第 2 轮先没写文件被 L1 拦下回流 Continue，第 3 轮写入 patch.cs 并通过 Handoff！
        await service.SendMessageToNodeAgentAsync(runId, "fix", "不需要兼容层，直接修复并覆盖。", resumeIfWaiting: true, actor: "user:admin");

        runner.EnqueueTurn("fix", _ => new PipelineNodeAgentTurnResult
        {
            Succeeded = true,
            Reply = "好的，我先分析一下。"
        });
        runner.EnqueueChecker("fix", _ => new PipelineL2CheckerVerdict
        {
            Decision = PipelineVerificationDecision.Handoff, // 即使 Checker 误判 Handoff，L1 无文件变更必须强制降级为 Continue！
            ReasonCode = "premature_ok",
            Summary = "looks ok",
            ParseSucceeded = true
        });
        runner.EnqueueTurn("fix", req =>
        {
            File.WriteAllText(Path.Combine(req.WorkingDirectoryPath, "patch.cs"), "// fixed NRE");
            return new PipelineNodeAgentTurnResult
            {
                Succeeded = true,
                Reply = "已修改 patch.cs 修复空引用。"
            };
        });
        runner.EnqueueChecker("fix", _ => new PipelineL2CheckerVerdict
        {
            Decision = PipelineVerificationDecision.Handoff,
            ReasonCode = "goal_satisfied",
            Summary = "代码修改与 L1 检查均通过。",
            ParseSucceeded = true
        });

        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(runId));
        var afterFix = (await service.GetRunAsync(runId))!;
        Assert.AreEqual(PipelineNodeLifecycleStatus.Completed, afterFix.Nodes.First(n => n.NodeId == "fix").Status);
        Assert.AreEqual(PipelineNodeLifecycleStatus.Ready, afterFix.Nodes.First(n => n.NodeId == "test").Status);
        Assert.AreEqual(1, afterFix.Handoffs.Count);

        // 5. 编辑 fix -> test 的交接包上下文，验证 test 节点执行时收到修改后的交接指令
        var editedHandoff = await service.EditHandoffAsync(new EditPipelineHandoffRequest
        {
            RunId = runId,
            FromNodeId = "fix",
            DownstreamContextMode = "append",
            DownstreamMessageMarkdown = "请重点回归测试空字符串与超长输入边界。",
            Comment = "补充边界测试要求",
            Actor = "user:admin"
        });
        Assert.AreEqual(2, editedHandoff.Version);

        string? capturedTestPrompt = null;
        runner.EnqueueTurn("test", req =>
        {
            capturedTestPrompt = req.Prompt;
            File.WriteAllText(Path.Combine(req.WorkingDirectoryPath, "report.json"), """{"passed":12}""");
            return new PipelineNodeAgentTurnResult
            {
                Succeeded = true,
                Reply = "已执行全部回归测试，12/12 通过。"
            };
        });
        runner.EnqueueChecker("test", _ => new PipelineL2CheckerVerdict
        {
            Decision = PipelineVerificationDecision.Handoff,
            ReasonCode = "tests_passed",
            Summary = "测试报告完整通过。",
            ParseSucceeded = true
        });

        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(runId));
        StringAssert.Contains(capturedTestPrompt, "重点回归测试空字符串与超长输入边界");

        // test 节点配置了 ApproveBeforeHandoff -> 停在 AwaitingHandoffApproval
        var awaitingApproval = (await service.GetRunAsync(runId))!;
        Assert.AreEqual(TaskPipelineRunStatus.AwaitingApproval, awaitingApproval.Status);
        Assert.AreEqual(PipelineNodeLifecycleStatus.AwaitingHandoffApproval, awaitingApproval.Nodes.First(n => n.NodeId == "test").Status);

        // 6. 批准 test 交接 -> 驱动 commit 工具节点 -> 整条流水线完成
        await service.ApproveNodeAsync(runId, "test", note: "测试充分，放行提交", actor: "user:admin");
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(runId));
        var completed = (await service.GetRunAsync(runId))!;
        Assert.AreEqual(TaskPipelineRunStatus.Completed, completed.Status);
        Assert.AreEqual(PipelineNodeLifecycleStatus.Completed, completed.Nodes.First(n => n.NodeId == "commit").Status);

        // 7. 撤回至 test 节点：fix 保持 Completed，test 重置为 Ready，commit 重置为 Pending
        var rolledBack = await service.RollbackRunToNodeAsync(runId, "test", "补充性能用例", "main_agent");
        Assert.AreEqual(PipelineNodeLifecycleStatus.Completed, rolledBack.Nodes.First(n => n.NodeId == "fix").Status);
        Assert.AreEqual(PipelineNodeLifecycleStatus.Ready, rolledBack.Nodes.First(n => n.NodeId == "test").Status);
        Assert.AreEqual(PipelineNodeLifecycleStatus.Pending, rolledBack.Nodes.First(n => n.NodeId == "commit").Status);
    }

    [TestMethod]
    public async Task EndToEnd_YamlMultiOutcomeRouting_HooksCustomEventsAndMainAgentFallback()
    {
        var wsRoot = Path.Combine(_tempDir, "ws-r1");
        Directory.CreateDirectory(wsRoot);

        var runner = new ScriptedPipelineNodeRunner();
        var service = new SqliteTaskPipelineService(
            _dbFactory!,
            new WorkspaceIsolationManager(),
            runner,
            NullLogger<SqliteTaskPipelineService>.Instance,
            workspaceRootResolver: _ => wsRoot);

        // 1. 注册自定义事件与 Hook
        await service.UpsertCustomEventAsync(new TaskPipelineCustomEventRecord
        {
            WorkspaceId = "ws-r1",
            EventType = "review.rejected.alert",
            DisplayName = "审查打回告警",
            Description = "当审查节点打回时广播"
        });
        await service.UpsertCustomHookAsync(new TaskPipelineCustomHookRecord
        {
            WorkspaceId = "ws-r1",
            HookId = "hook-notify-reject",
            Name = "打回通知 Hook",
            LifecycleEvent = "onRejected",
            Action = "emitEvent",
            TargetEventType = "review.rejected.alert"
        });
        Assert.AreEqual(1, (await service.ListCustomEventsAsync("ws-r1")).Count);
        Assert.AreEqual(1, (await service.ListCustomHooksAsync("ws-r1")).Count);

        // 2. 用 YAML 保存包含多终态路由（rejected 回退 + failed 路由至 mainAgent）的工作流
        const string yaml = """
            graphId: yaml-multi-outcome
            title: YAML 多终态与主代理兜底工作流
            nodes:
              - nodeId: fix
                title: 代码修复
                kind: subAgent
                approvalGateMode: auto
                completionGate:
                  maxVerificationLoops: 1
                  requireL1Pass: false
                  l2Checker:
                    enabled: true
              - nodeId: review
                title: 代码审查
                kind: subAgent
                approvalGateMode: approveBeforeHandoff
                completionGate:
                  maxVerificationLoops: 1
                  requireL1Pass: false
                  l2Checker:
                    enabled: true
                hooks:
                  - hookId: emit-reject
                    lifecycleEvent: onRejected
                    action: emitEvent
                    eventType: review.rejected.alert
                    enabled: true
              - nodeId: main-fallback
                title: 主代理异常接管
                kind: mainAgent
                targetAgentId: default
                approvalGateMode: auto
                completionGate:
                  requireL1Pass: false
                  l2Checker:
                    enabled: false
            edges:
              - edgeId: e1
                fromNodeId: fix
                toNodeId: review
                outcome: completed
              - edgeId: e2
                fromNodeId: review
                toNodeId: fix
                outcome: rejected
                maxRetries: 2
                handoffTemplate: "请按审查意见重修"
              - edgeId: e3
                fromNodeId: fix
                toNodeId: main-fallback
                outcome: failed
                maxRetries: 1
            """;

        var saved = await service.SaveDefinitionFromDslAsync(new SavePipelineDslRequest
        {
            WorkspaceId = "ws-r1",
            Source = yaml,
            Language = "yaml"
        });
        Assert.IsFalse(string.IsNullOrWhiteSpace(saved.DefinitionYaml));

        var run = await service.StartRunAsync(new StartPipelineRunRequest
        {
            WorkspaceId = "ws-r1",
            GraphId = "yaml-multi-outcome"
        });
        // fix 是唯一入口节点（不受 review->fix rejected 边阻塞），main-fallback 从 Pending 起步
        Assert.AreEqual(PipelineNodeLifecycleStatus.Ready, run.Nodes.First(n => n.NodeId == "fix").Status);
        Assert.AreEqual(PipelineNodeLifecycleStatus.Pending, run.Nodes.First(n => n.NodeId == "main-fallback").Status);

        // 3. fix 通过 -> review 停在待交接审批 -> 人工打回 review -> 按 rejected 边退回 fix 并触发 Hook 发射自定义事件
        runner.EnqueueTurn("fix", _ => new PipelineNodeAgentTurnResult { Succeeded = true, Reply = "初版修复完成" });
        runner.EnqueueChecker("fix", _ => new PipelineL2CheckerVerdict { Decision = PipelineVerificationDecision.Handoff, ParseSucceeded = true });
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run.RunId));

        runner.EnqueueTurn("review", _ => new PipelineNodeAgentTurnResult { Succeeded = true, Reply = "发现边界未处理" });
        runner.EnqueueChecker("review", _ => new PipelineL2CheckerVerdict { Decision = PipelineVerificationDecision.Handoff, ParseSucceeded = true });
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run.RunId));

        var afterReject = await service.RejectNodeAsync(run.RunId, "review", "缺少空指针防护");
        Assert.AreEqual(PipelineNodeLifecycleStatus.Ready, afterReject.Nodes.First(n => n.NodeId == "fix").Status);
        Assert.AreEqual(PipelineNodeLifecycleStatus.Pending, afterReject.Nodes.First(n => n.NodeId == "review").Status);
        Assert.IsTrue(afterReject.Nodes.First(n => n.NodeId == "fix").Messages.Any(m => m.Content.Contains("缺少空指针防护")));
        Assert.IsTrue(afterReject.Events.Any(e => e.EventType == TaskPipelineEventTypes.CustomEventEmitted));

        // 4. 第二轮 fix 遇到 Abort 失败 -> 自动按 failed 边路由到 main-fallback（主代理接管）并完成整条流！
        runner.EnqueueTurn("fix", _ => new PipelineNodeAgentTurnResult { Succeeded = true, Reply = "无法修复上游依赖" });
        runner.EnqueueChecker("fix", _ => new PipelineL2CheckerVerdict { Decision = PipelineVerificationDecision.Abort, ReasonCode = "dep_broken", Summary = "依赖损坏需主代理接管", ParseSucceeded = true });
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run.RunId));

        var afterFail = (await service.GetRunAsync(run.RunId))!;
        Assert.AreEqual(PipelineNodeLifecycleStatus.Ready, afterFail.Nodes.First(n => n.NodeId == "main-fallback").Status);
        Assert.AreEqual(TaskPipelineRunStatus.Active, afterFail.Status);

        var capturedMainKind = "";
        runner.EnqueueTurn("main-fallback", req =>
        {
            capturedMainKind = req.Node.Kind;
            return new PipelineNodeAgentTurnResult { Succeeded = true, Reply = "主代理已接管并输出应急方案。" };
        });
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run.RunId));
        Assert.AreEqual(PipelineNodeKinds.MainAgent, capturedMainKind);

        var finalRun = (await service.GetRunAsync(run.RunId))!;
        Assert.AreEqual(PipelineNodeLifecycleStatus.Completed, finalRun.Nodes.First(n => n.NodeId == "main-fallback").Status);
        Assert.AreEqual(TaskPipelineRunStatus.Completed, finalRun.Status);
    }

    [TestMethod]
    public async Task EndToEnd_JevOperators_Counter_Condition_Transform_WorkCleanly()
    {
        var wsRoot = Path.Combine(_tempDir, "ws-ops");
        Directory.CreateDirectory(wsRoot);

        var runner = new ScriptedPipelineNodeRunner();
        runner.EnqueueOperator("cls", _ => new PipelineOperatorEvalResult
        {
            Succeeded = true,
            Passed = true,
            SelectedLabel = "bug",
            Confidence = 0.96,
            SummaryMarkdown = "**Jev 分类器**：选中 `bug`（96%）"
        });
        runner.EnqueueOperator("score", _ => new PipelineOperatorEvalResult
        {
            Succeeded = true,
            Passed = true,
            Score = 4.5,
            Confidence = 0.91,
            SummaryMarkdown = "**Jev 打分器**：4.50 >= 3.00 达标"
        });
        runner.EnqueueOperator("judge", _ => new PipelineOperatorEvalResult
        {
            Succeeded = true,
            Passed = true,
            Probability = 0.89,
            SummaryMarkdown = "**Jev 判断器**：成立概率 89%"
        });

        var service = new SqliteTaskPipelineService(
            _dbFactory!,
            new WorkspaceIsolationManager(),
            runner,
            NullLogger<SqliteTaskPipelineService>.Instance,
            workspaceRootResolver: _ => wsRoot);

        const string yaml = """
            graphId: ops-chain
            title: Jev 算子与基础组件链
            nodes:
              - nodeId: cls
                title: Jev 分类器
                kind: classifier
              - nodeId: score
                title: Jev 打分器
                kind: scorer
              - nodeId: judge
                title: Jev 判断器
                kind: judge
              - nodeId: cnt
                title: 循环计数器
                kind: counter
                config:
                  counterKey: retries
                  maxCount: 3
                  increment: "1"
              - nodeId: cond
                title: 条件检查
                kind: condition
                config:
                  field: counter:retries
                  operator: lte
                  value: "3"
              - nodeId: tx
                title: 汇总模板
                kind: transform
                config:
                  template: "汇总完成：{{upstream}}"
            edges:
              - edgeId: e1
                fromNodeId: cls
                toNodeId: score
                sourcePort: "fallback"
                outcome: completed
              - edgeId: e2
                fromNodeId: score
                toNodeId: judge
                outcome: completed
              - edgeId: e3
                fromNodeId: judge
                toNodeId: cnt
                sourcePort: "true"
                outcome: completed
              - edgeId: e4
                fromNodeId: cnt
                toNodeId: cond
                sourcePort: "withinLimit"
                outcome: completed
              - edgeId: e5
                fromNodeId: cond
                toNodeId: tx
                sourcePort: "true"
                outcome: completed
            """;

        await service.SaveDefinitionFromDslAsync(new SavePipelineDslRequest
        {
            WorkspaceId = "ws-ops",
            Source = yaml,
            Language = "yaml"
        });
        var run = await service.StartRunAsync(new StartPipelineRunRequest
        {
            WorkspaceId = "ws-ops",
            GraphId = "ops-chain"
        });

        for (var i = 0; i < 6; i++)
            Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run.RunId));

        var done = (await service.GetRunAsync(run.RunId))!;
        Assert.AreEqual(TaskPipelineRunStatus.Completed, done.Status);
        Assert.IsTrue(done.Nodes.All(n => n.Status == PipelineNodeLifecycleStatus.Completed));
        StringAssert.Contains(done.Handoffs.First(h => h.FromNodeId == "tx").SummaryMarkdown, "汇总完成");
    }

    [TestMethod]
    public async Task IssueToCommit_CollectIssuePropagatesInitialPromptAndSubAgentFailurePreservesReply()
    {
        var wsRoot = Path.Combine(_tempDir, "ws-intake");
        Directory.CreateDirectory(wsRoot);

        var runner = new ScriptedPipelineNodeRunner();
        var service = new SqliteTaskPipelineService(
            _dbFactory!,
            new WorkspaceIsolationManager(),
            runner,
            NullLogger<SqliteTaskPipelineService>.Instance,
            workspaceRootResolver: _ => wsRoot);

        await service.SeedIssueToCommitTemplateAsync("ws-intake");

        // 仅传 Title + InitialPrompt（不传 InputPayloadJson），模拟前端“发起任务流水线”弹窗
        var run = await service.StartRunAsync(new StartPipelineRunRequest
        {
            WorkspaceId = "ws-intake",
            GraphId = "template-issue-to-commit",
            Title = "测试3",
            InitialPrompt = "请实现一个 hello.py 脚本输出 Hello Pudding 并附带单元测试。"
        });

        // 1. 执行 collect-issue：应写出非空结构化 intake.json 并将需求摘要交接给下游
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run.RunId));
        var afterIntake = (await service.GetRunAsync(run.RunId))!;
        var collectNode = afterIntake.Nodes.First(n => n.NodeId == "collect-issue");
        Assert.AreEqual(PipelineNodeLifecycleStatus.Completed, collectNode.Status);
        var intakeFile = Path.Combine(collectNode.WorkingDirectoryPath!, "intake.json");
        Assert.IsTrue(File.Exists(intakeFile));
        var intakeJson = await File.ReadAllTextAsync(intakeFile);
        Assert.AreNotEqual("{}", intakeJson.Trim());
        StringAssert.Contains(intakeJson, "Hello Pudding");
        StringAssert.Contains(intakeJson, "测试3");

        var intakeHandoff = afterIntake.Handoffs.First(h => h.FromNodeId == "collect-issue");
        StringAssert.Contains(intakeHandoff.SummaryMarkdown, "Hello Pudding");

        // 2. 执行 fix-code：验证收到上游需求且当子代理返回受阻/失败时，真实原因与完整回复均被保留
        string? capturedPrompt = null;
        string? fixIntakeContent = null;
        runner.EnqueueTurn("fix-code", req =>
        {
            capturedPrompt = req.Prompt;
            fixIntakeContent = File.ReadAllText(Path.Combine(req.WorkingDirectoryPath, "intake.json"));
            return new PipelineNodeAgentTurnResult
            {
                Succeeded = false,
                Error = "目标仓库路径未配置，无法定位业务源码",
                Reply = "## SUMMARY\n需要提供目标 Git 仓库路径或代码片段。\n## BLOCKERS\n- 缺少 repositoryPath"
            };
        });

        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run.RunId));
        StringAssert.Contains(capturedPrompt, "Hello Pudding");
        StringAssert.Contains(fixIntakeContent, "Hello Pudding");

        var afterFix = (await service.GetRunAsync(run.RunId))!;
        var fixNode = afterFix.Nodes.First(n => n.NodeId == "fix-code");
        Assert.AreEqual(PipelineNodeLifecycleStatus.AwaitingHumanInput, fixNode.Status);
        StringAssert.Contains(fixNode.LastQuestionForHuman, "目标仓库路径未配置");
        StringAssert.Contains(fixNode.LastVerificationSummary, "目标仓库路径未配置");
        Assert.IsTrue(fixNode.Messages.Any(m =>
            m.Role == "assistant"
            && m.Content.Contains("目标仓库路径未配置")
            && m.Content.Contains("缺少 repositoryPath")));
    }

    private sealed class TestDbContextFactory(string connectionString) : IDbContextFactory<PlatformDbContext>
    {
        public PlatformDbContext CreateDbContext()
        {
            var opts = new DbContextOptionsBuilder<PlatformDbContext>()
                .UseSqlite(connectionString)
                .Options;
            return new PlatformDbContext(opts);
        }
    }

    private sealed class ScriptedPipelineNodeRunner : ITaskPipelineNodeAgentRunner
    {
        private readonly Dictionary<string, Queue<Func<PipelineNodeAgentTurnRequest, PipelineNodeAgentTurnResult>>> _turns = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Queue<Func<PipelineCheckerRequest, PipelineL2CheckerVerdict>>> _checkers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Queue<Func<PipelineOperatorEvalRequest, PipelineOperatorEvalResult>>> _operators = new(StringComparer.Ordinal);

        public void EnqueueOperator(string nodeId, Func<PipelineOperatorEvalRequest, PipelineOperatorEvalResult> handler)
        {
            if (!_operators.TryGetValue(nodeId, out var q)) _operators[nodeId] = q = new();
            q.Enqueue(handler);
        }

        public void EnqueueTurn(string nodeId, Func<PipelineNodeAgentTurnRequest, PipelineNodeAgentTurnResult> handler)
        {
            if (!_turns.TryGetValue(nodeId, out var q)) _turns[nodeId] = q = new();
            q.Enqueue(handler);
        }

        public void EnqueueChecker(string nodeId, Func<PipelineCheckerRequest, PipelineL2CheckerVerdict> handler)
        {
            if (!_checkers.TryGetValue(nodeId, out var q)) _checkers[nodeId] = q = new();
            q.Enqueue(handler);
        }

        public Task<PipelineNodeAgentTurnResult> RunNodeTurnAsync(PipelineNodeAgentTurnRequest request, CancellationToken ct = default)
        {
            if (_turns.TryGetValue(request.Node.NodeId, out var q) && q.Count > 0)
                return Task.FromResult(q.Dequeue()(request));
            return Task.FromResult(new PipelineNodeAgentTurnResult { Succeeded = true, Reply = "ok" });
        }

        public Task<PipelineL2CheckerVerdict> EvaluateNodeTurnAsync(PipelineCheckerRequest request, CancellationToken ct = default)
        {
            if (_checkers.TryGetValue(request.Node.NodeId, out var q) && q.Count > 0)
                return Task.FromResult(q.Dequeue()(request));
            return Task.FromResult(new PipelineL2CheckerVerdict { Decision = PipelineVerificationDecision.Handoff, ParseSucceeded = true });
        }

        public Task<PipelineOperatorEvalResult> EvaluateOperatorNodeAsync(PipelineOperatorEvalRequest request, CancellationToken ct = default)
        {
            if (_operators.TryGetValue(request.Node.NodeId, out var q) && q.Count > 0)
                return Task.FromResult(q.Dequeue()(request));
            return Task.FromResult(new PipelineOperatorEvalResult { Succeeded = true, Passed = true, SummaryMarkdown = "ok" });
        }
    }
}
