using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Goals;
using PuddingCode.Pipelines;
using PuddingCode.Tasks;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Scheduling;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Controllers;

public sealed partial class TaskControllerTests
{
    private async Task<PlatformDbContext> InboxDatabase()
    {
        var db = await _dbFactory.CreateDbContextAsync();
        db.Workspaces.Add(new WorkspaceEntity { WorkspaceId = WorkspaceId, Team = new TeamEntity { TeamId = "team" },
            TeamAccessPolicy = WorkspaceAccessPolicy.Write });
        db.AppUsers.AddRange(new AppUserEntity { UserId = "owner", Username = "owner", Email = "u1", UserType = UserType.Admin },
            new AppUserEntity { UserId = "other", Username = "other", Email = "u2" });
        db.TeamMembers.Add(new() { Team = db.Teams.Local.Single(t => t.TeamId == "team"),
            User = db.AppUsers.Local.Single(u => u.UserId == "other") });
        await db.SaveChangesAsync();
        return db;
    }

    private static WorkspaceTaskEntity Card(string id, WorkspaceTaskStatus status = WorkspaceTaskStatus.Backlog,
        string? code = null, string? creator = "owner") => new()
    {
        WorkspaceId = WorkspaceId, TaskId = id, Title = id, Status = status, BlockerKind = code,
        CreatedBy = creator, Priority = TaskPriority.P2, UpdatedAtUtc = DateTimeOffset.UtcNow,
        CreatedAtUtc = DateTimeOffset.UtcNow, PreferredAgentId = "not-an-executor"
    };

    [TestMethod]
    public async Task Inbox_OnlyLatestActionableScheduleIssueGoesToOwner()
    {
        await using var db = await InboxDatabase();
        await TaskSchedulerDecisionSchemaBootstrapper.EnsureCreatedAsync(db);
        var task = Card("missing-window", WorkspaceTaskStatus.Ready);
        task.AutoDispatchEnabled = true;
        db.WorkspaceTasks.Add(task);
        await db.SaveChangesAsync();
        var options = new TaskAutoDispatchOptions
        {
            Enabled = true, Mode = "authoritative", WorkspaceIds = [WorkspaceId]
        };
        var inbox = new TaskInboxReader(_dbFactory, options);
        var store = new TaskSchedulerDecisionStore(_dbFactory);
        Task Record(string code, int offset) => store.RecordCandidateDecisionsAsync(WorkspaceId, options.Mode,
            $"scan-{offset}", [new()
            {
                WorkspaceId = WorkspaceId, TaskId = task.TaskId, Code = code,
                EvaluatedAtUtc = task.UpdatedAtUtc.AddSeconds(offset),
                Verdict = PuddingCode.Scheduling.TaskAutoDispatchCandidateVerdict.Deferred
            }], default);

        await Record("execution_window_unknown", -1);
        Assert.IsEmpty((await inbox.ReadAsync(WorkspaceId, "owner", true, default)).Items);
        await Record("execution_window_unknown", 1);
        var item = (await inbox.ReadAsync(WorkspaceId, "owner", true, default)).Items.Single().Requests.Single();
        Assert.AreEqual("decision", item.Kind);
        StringAssert.Contains(item.Reason, "执行的时段");
        Assert.IsEmpty((await inbox.ReadAsync(WorkspaceId, "other", false, default)).Items);
        await Record("preferred_busy", 2);
        Assert.IsEmpty((await inbox.ReadAsync(WorkspaceId, "owner", true, default)).Items);
    }

    [TestMethod]
    public async Task Inbox_UnconfiguredQueuedGateRequestsDecisionOnlyFromSigner()
    {
        await using var db = await InboxDatabase();
        var task = Card("unconfigured", WorkspaceTaskStatus.Ready);
        task.AcceptanceCriteria = "复核测试结果";
        db.WorkspaceTasks.Add(task);
        await db.SaveChangesAsync();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await TaskGateStore.QueueAsync(db, task, "owner", "post", new { }, ["check"], default);
            await tx.CommitAsync();
        }
        var inbox = new TaskInboxReader(_dbFactory, new());
        var item = (await inbox.ReadAsync(WorkspaceId, "owner", true, default)).Items.Single().Requests.Single();
        Assert.AreEqual("decision", item.Kind);
        StringAssert.Contains(item.Reason, "验收规则");
        Assert.IsEmpty((await inbox.ReadAsync(WorkspaceId, "other", false, default)).Items);
        var configured = new TaskInboxReader(_dbFactory, new(), gates: new()
        {
            Cards = [new() { WorkspaceId = WorkspaceId, TaskId = task.TaskId }]
        });
        Assert.IsEmpty((await configured.ReadAsync(WorkspaceId, "owner", true, default)).Items);
    }

    private static async Task NodeAsync(PlatformDbContext db, string id, string run, string node,
        PipelineNodeLifecycleStatus state, int created = 1, string actor = "owner",
        TaskPipelineRunStatus phase = TaskPipelineRunStatus.Active)
    {
        await db.Database.ExecuteSqlAsync($"""
            INSERT OR IGNORE INTO pipeline_runs(run_id,graph_id,revision_id,workspace_id,task_id,root_session_id,
                title,status,definition_json,created_by,created_at,updated_at)
            VALUES({run},'g','rev',{WorkspaceId},{id},'root','demo',{(int)phase},'null',{actor},{created},{created})
            """);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO pipeline_node_runs(run_id,node_id,title,kind,status,approval_gate_mode,last_question_for_human,updated_at)
            VALUES({run},{node},{node},'subAgent',{(int)state},0,'发给谁？',{created})
            """);
    }

    private async Task<TaskInboxSnapshot> InboxAsync(string user = "owner")
    {
        var result = await CreateController(userId: user).Inbox(WorkspaceId);
        return Assert.IsInstanceOfType<TaskInboxSnapshot>(Assert.IsInstanceOfType<OkObjectResult>(result.Result).Value);
    }

    [TestMethod]
    [DataRow("reply", "reply", PipelineNodeLifecycleStatus.AwaitingHumanInput)]
    [DataRow("start", "approve", PipelineNodeLifecycleStatus.AwaitingStartApproval)]
    [DataRow("start", "reject", PipelineNodeLifecycleStatus.AwaitingStartApproval)]
    [DataRow("decision", "retry", PipelineNodeLifecycleStatus.Failed)]
    public async Task Inbox_ConfirmationRechecksOwnerTaskAttemptAndQuestionBeforeResuming(
        string kind, string action, PipelineNodeLifecycleStatus status)
    {
        await using var db = await InboxDatabase();
        db.WorkspaceTasks.Add(Card("task", WorkspaceTaskStatus.InProgress));
        await db.SaveChangesAsync();
        await NodeAsync(db, "task", "run", "step", status,
            phase: kind == "decision" ? TaskPipelineRunStatus.Failed : TaskPipelineRunStatus.Active);
        var graph = """{"graphId":"g","title":"Test"}""";
        await db.Database.ExecuteSqlAsync($"UPDATE pipeline_runs SET definition_json={graph}");
        var row = (await InboxAsync()).Items.Single();
        var request = row.Requests.Single();
        var service = new SqliteTaskPipelineService(_dbFactory, null!, null!,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SqliteTaskPipelineService>.Instance);
        var inbox = new TaskInboxReader(_dbFactory, new(), service);
        var choice = new TaskInboxChoice(row.TaskId, row.Version, kind, request.Attempt!.Value,
            request.SinceUtc.ToUnixTimeMilliseconds(), action, "默认隐藏");
        Task Apply(TaskInboxChoice value, string actor = "owner") =>
            service.ConfirmAsync(inbox, WorkspaceId, "run", "step", actor, value, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(choice, "other"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(choice with { ExpectedVersion = row.Version + 1 }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(choice with { ExpectedAttempt = choice.ExpectedAttempt + 1 }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(choice with { ExpectedUpdatedAt = 0 }));
        await Apply(choice);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(choice));
        Assert.AreEqual((int)PipelineNodeLifecycleStatus.Ready,
            await db.Database.SqlQueryRaw<int>("SELECT status AS Value FROM pipeline_node_runs").SingleAsync());
        if (kind == "reply")
            Assert.AreEqual(choice.Answer, await db.Database.SqlQueryRaw<string>(
                "SELECT content AS Value FROM pipeline_node_messages").SingleAsync());
    }

    [TestMethod]
    public async Task Inbox_Scenario3_Card51AndRunOutsideLatest50BothReachExactNodes()
    {
        await using var db = await InboxDatabase();
        for (var i = 1; i <= 51; i++)
        {
            var card = Card($"card{i:D2}");
            card.SortOrder = i;
            db.WorkspaceTasks.Add(card);
        }
        await db.SaveChangesAsync();
        var first = await _store.QueryTasksAsync(new TaskQuery { WorkspaceId = WorkspaceId, Limit = 50 });
        Assert.HasCount(50, first);
        Assert.IsFalse(first.Any(t => t.TaskId == "card51"));
        await NodeAsync(db, "card01", "old", "handoff", PipelineNodeLifecycleStatus.AwaitingHandoffApproval);
        for (var i = 2; i <= 51; i++)
            await NodeAsync(db, "card01", $"run{i}", "done", PipelineNodeLifecycleStatus.Completed, i,
                phase: TaskPipelineRunStatus.Completed);
        await NodeAsync(db, "card51", "new", "start", PipelineNodeLifecycleStatus.AwaitingStartApproval, 52);
        var inbox = await InboxAsync();
        Assert.IsTrue(inbox.IsComplete);
        CollectionAssert.AreEqual(new[] { "card01/old/handoff", "card51/new/start" },
            inbox.Items.Select(r => $"{r.TaskId}/{r.Requests.Single().RunId}/{r.Requests.Single().NodeId}").ToArray());
    }

    [TestMethod]
    public async Task Inbox_RestartSummarizesOnlyCompletedStepsOfTheInterruptedRun()
    {
        await using var db = await InboxDatabase();
        db.WorkspaceTasks.Add(Card("task", WorkspaceTaskStatus.InProgress));
        await db.SaveChangesAsync();
        await NodeAsync(db, "task", "earlier", "旧步骤", PipelineNodeLifecycleStatus.Completed);
        await NodeAsync(db, "task", "current", "确认范围", PipelineNodeLifecycleStatus.Completed);
        await NodeAsync(db, "task", "current", "可选步骤", PipelineNodeLifecycleStatus.Skipped);
        await NodeAsync(db, "task", "current", "实现接口", PipelineNodeLifecycleStatus.AwaitingHumanInput);
        const string question = "执行期间服务重启，请核对已产生的结果后恢复。";
        await db.Database.ExecuteSqlAsync($"UPDATE pipeline_node_runs SET last_question_for_human={question} WHERE node_id='实现接口'");

        var request = (await InboxAsync()).Items.Single().Requests.Single();
        Assert.AreEqual("reply", request.Kind);
        Assert.AreEqual(question, request.Reason);
        Assert.AreEqual("实现接口", request.StepTitle);
        Assert.AreEqual(1, request.CompletedSteps);
        var delivery = await new TaskDeliveryReader(_dbFactory, new(_dbFactory, new()))
            .ReadAsync(WorkspaceId, "task", "owner", true, true, default);
        Assert.AreEqual(request, delivery.Requests.Single());
    }

    [TestMethod]
    public async Task Inbox_ParallelDecisionsGroupAndSurviveFirstAnswer()
    {
        await using var db = await InboxDatabase();
        db.WorkspaceTasks.Add(Card("task", WorkspaceTaskStatus.InProgress));
        await db.SaveChangesAsync();
        await NodeAsync(db, "task", "live", "run", PipelineNodeLifecycleStatus.Running);
        await db.Database.ExecuteSqlAsync($"UPDATE pipeline_node_runs SET updated_at={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} WHERE node_id='run'");
        await NodeAsync(db, "task", "live", "question", PipelineNodeLifecycleStatus.AwaitingHumanInput);
        await NodeAsync(db, "task", "live", "approve", PipelineNodeLifecycleStatus.AwaitingStartApproval);
        await NodeAsync(db, "task", "other", "foreign", PipelineNodeLifecycleStatus.AwaitingHandoffApproval, actor: "other");
        await NodeAsync(db, "task", "cancelled", "cancelled", PipelineNodeLifecycleStatus.AwaitingStartApproval,
            phase: TaskPipelineRunStatus.Cancelled);
        var row = (await InboxAsync()).Items.Single();
        Assert.HasCount(2, row.Requests);
        Assert.AreEqual("foreign", (await InboxAsync("other")).Items.Single().Requests.Single().NodeId);
        await db.Database.ExecuteSqlRawAsync("UPDATE pipeline_node_runs SET status=10 WHERE node_id='approve'");
        var remaining = (await InboxAsync()).Items.Single().Requests.Single();
        Assert.AreEqual("question", remaining.NodeId);
        Assert.AreEqual("发给谁？", remaining.Reason);
    }

    [TestMethod]
    public async Task Inbox_OnlyExplicitHumanRequestsAndExhaustedRecovery()
    {
        await using var db = await InboxDatabase();
        var retry = Card("retry", WorkspaceTaskStatus.Failed);
        retry.NextEligibleAtUtc = DateTimeOffset.UtcNow.AddMinutes(5);
        retry.FailureCode = "execution_run_failed";
        var automatic = Card("repair", WorkspaceTaskStatus.NeedsReview, "task_completion_fact_missing");
        automatic.AutoDispatchEnabled = true;
        var question = Card("ask", WorkspaceTaskStatus.Blocked, "needs_input");
        question.BlockerReason = "需要发给谁？";
        var approval = Card("approve", WorkspaceTaskStatus.Blocked, "approval_required");
        approval.Priority = TaskPriority.P3;
        var overdue = Card("exhausted", WorkspaceTaskStatus.Blocked, "no_progress_circuit_open");
        overdue.DueAtUtc = DateTimeOffset.UtcNow.AddDays(-1);
        var otherWait = Card("otherWait", WorkspaceTaskStatus.Blocked, "agent_requested");
        otherWait.BlockerReason = "等同伴返回结果";
        db.WorkspaceTasks.AddRange(otherWait, retry, automatic, question, approval, overdue, Card("pool"),
            Card("other", WorkspaceTaskStatus.Blocked, "approval_required", "other"),
            Card("done", WorkspaceTaskStatus.Closed, "approval_required"),
            Card("review", WorkspaceTaskStatus.NeedsReview), Card("dependency", WorkspaceTaskStatus.Blocked, "dependency_wait"),
            Card("progress", WorkspaceTaskStatus.InProgress), Card("failed", WorkspaceTaskStatus.Failed),
            Card("stop", WorkspaceTaskStatus.Blocked, "execution_stopped"));
        await db.SaveChangesAsync();
        await NodeAsync(db, "retry", "deferred", "later", PipelineNodeLifecycleStatus.Deferred);
        var rows = (await InboxAsync()).Items;
        CollectionAssert.AreEqual(new[] { "approve", "exhausted", "ask" }, rows.Select(r => r.TaskId).ToArray());
        Assert.IsNull(rows.Last().Requests.Single().AgentId);
        Assert.AreEqual("需要发给谁？", rows.Last().Requests.Single().Reason);
        Assert.IsEmpty((await InboxAsync("unrelated")).Items);
        Assert.AreEqual("other", (await InboxAsync("other")).Items.Single().TaskId);
    }

    [TestMethod]
    public async Task Inbox_UnownedStallEscalatesToSingleEligibleWorkspaceOwner()
    {
        await using var db = await InboxDatabase();
        var stalled = Card("timeout", WorkspaceTaskStatus.InProgress, creator: null);
        stalled.UpdatedAtUtc = DateTimeOffset.UtcNow.AddHours(-2);
        db.WorkspaceTasks.Add(stalled);
        await db.SaveChangesAsync();
        var options = new TaskAutoDispatchOptions { InboxOwnerByWorkspace = { [WorkspaceId] = "other" } };
        var reader = new TaskInboxReader(_dbFactory, options);
        Assert.IsEmpty((await reader.ReadAsync(WorkspaceId, "owner", true, default)).Items);
        Assert.AreEqual("timeout", (await reader.ReadAsync(WorkspaceId, "other", false, default)).Items.Single().TaskId);
        db.Workspaces.Single(w => w.WorkspaceId == WorkspaceId).TeamAccessPolicy = WorkspaceAccessPolicy.ReadOnly;
        await db.SaveChangesAsync();
        Assert.IsEmpty((await reader.ReadAsync(WorkspaceId, "other", false, default)).Items);
        Assert.AreEqual("timeout", (await reader.ReadAsync(WorkspaceId, "owner", true, default)).Items.Single().TaskId);
    }

    [TestMethod]
    public async Task Inbox_BudgetExhaustionSurvivesReleasedAssignmentButActiveRepairStaysOut()
    {
        await using var db = await InboxDatabase();
        db.WorkspaceTasks.Add(Card("goal", WorkspaceTaskStatus.InProgress));
        var binding = new TaskGoalBindingEntity { BindingId = "b", TaskId = "goal", GoalRunId = "g",
            WorkspaceId = WorkspaceId, AgentInstanceId = "actual" };
        var goal = new GoalRunEntity { GoalRunId = "g", WorkspaceId = WorkspaceId,
            BlockedCode = GoalResumeCodes.CircuitBlockerCode, Status = GoalPhase.Active };
        db.TaskGoalBindings.Add(binding);
        db.GoalRuns.Add(goal);
        await db.SaveChangesAsync();
        Assert.IsEmpty((await InboxAsync()).Items);
        goal.Status = GoalPhase.BudgetExhausted;
        binding.Status = "terminal";
        binding.ReleasedAtUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        Assert.AreEqual("actual", (await InboxAsync()).Items.Single().Requests.Single().AgentId);
    }

    [TestMethod]
    public async Task Inbox_AcceptOnlyCurrentControlledReceiptAndExplainManualGap()
    {
        await using var db = await InboxDatabase();
        var task = Card("ready", WorkspaceTaskStatus.NeedsReview);
        db.WorkspaceTasks.Add(task);
        await db.SaveChangesAsync();
        var criteria = """[{"id":"A","requirement":"产物存在","kind":"file-evidence"}]""";
        var checks = """[{"checkId":"A","criterionId":"A","definitionHash":"hash","inputFingerprint":"v1","kind":"file-evidence"}]""";
        var reports = """[{"checkId":"A","criterionId":"A","definitionHash":"hash","runnerId":"goal-check-runner","status":"passed","evidenceRefs":["file:report.md"],"inputFingerprint":"v1"}]""";
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO task_acceptance_evidence(workspace_id,task_id,task_version,verification_id,criteria_json,checks_json,reports_json)
            VALUES ('ws-1','ready',1,'receipt',{criteria},{checks},{reports})
            """);
        var request = (await InboxAsync()).Items.Single().Requests.Single();
        Assert.AreEqual("accept", request.Kind);
        Assert.AreEqual("file:report.md", request.EvidenceRefs!.Single());
        Assert.IsEmpty((await InboxAsync("other")).Items);
        await db.Database.ExecuteSqlRawAsync("UPDATE task_acceptance_evidence SET reports_json='incomplete'");
        var incomplete = await InboxAsync();
        Assert.IsFalse(incomplete.IsComplete);
        Assert.IsEmpty(incomplete.Items);
        await db.Database.ExecuteSqlAsync($"UPDATE task_acceptance_evidence SET revoked=1, reports_json={reports}");
        Assert.IsTrue((await InboxAsync()).IsComplete);
        Assert.IsEmpty((await InboxAsync()).Items);
        await db.Database.ExecuteSqlRawAsync("UPDATE task_acceptance_evidence SET revoked=0");
        task.Version++;
        await db.SaveChangesAsync();
        Assert.IsTrue((await InboxAsync()).IsComplete);
        Assert.IsEmpty((await InboxAsync()).Items);
        task.BlockerKind = "task_completion_fact_missing";
        task.AcceptanceCriteria = "真机实测";
        await db.SaveChangesAsync();
        var gap = (await InboxAsync()).Items.Single().Requests.Single();
        Assert.AreEqual("gap", gap.Kind);
        StringAssert.Contains(gap.Reason, "真机实测");
    }

    [TestMethod]
    public async Task Inbox_OrphanedWorkflowTimeoutAndDeferredRetry()
    {
        await using var db = await InboxDatabase();
        db.WorkspaceTasks.Add(Card("stuck", creator: null));
        await db.SaveChangesAsync();
        await NodeAsync(db, "stuck", "stale", "missing", PipelineNodeLifecycleStatus.Running, actor: "system");
        var request = (await InboxAsync()).Items.Single().Requests.Single();
        Assert.AreEqual("missing", request.NodeId);
        Assert.AreEqual("decision", request.Kind);
        await db.Database.ExecuteSqlAsync($"UPDATE pipeline_node_runs SET status=8, next_eligible_at={DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds()}");
        Assert.IsEmpty((await InboxAsync()).Items);
    }

    [TestMethod]
    public async Task Inbox_ToolApprovalRequiresCurrentBindingActorAndUnresolvedRequest()
    {
        await using var db = await InboxDatabase();
        db.WorkspaceTasks.Add(Card("tool", WorkspaceTaskStatus.InProgress));
        await NodeAsync(db, "tool", "live", "toolNode", PipelineNodeLifecycleStatus.Running);
        await db.Database.ExecuteSqlRawAsync("UPDATE pipeline_node_runs SET sub_session_id='session'");
        var cmd = new ChatExecutionCommandEntity {
            CommandId = "cmd", SessionId = "session", WorkspaceId = WorkspaceId, Status = "running",
            AgentInstanceId = "agent", WorkflowNodeJson = """{"Request":{"RunId":"live","Node":{"NodeId":"toolNode"},"Attempt":1}}"""
        };
        db.ChatExecutionCommands.Add(cmd);
        var now = DateTimeOffset.UtcNow;
        ConversationEventEntity Request(int i, string user, string command, int ttl) => new()
        {
            EventId = "e" + i, Sequence = i, ConversationId = "session", WorkspaceId = WorkspaceId,
            OccurredAt = now.ToString("O"), CommittedAt = now.ToString("O"), Type = "approval.requested", CommandId = command,
            Payload = System.Text.Json.JsonSerializer.Serialize(new { actorId = user, source = "studio-cli",
                approvalId = "a" + i, description = "发布", expiresAt = now.AddMinutes(ttl) })
        };
        db.ConversationEvents.AddRange(Request(1,"owner","cmd",5), Request(2,"owner","cmd",-1),
            Request(3,"other","cmd",5), Request(4,"owner","unrelated",5));
        await db.SaveChangesAsync();
        Assert.AreEqual("a1", (await InboxAsync()).Items.Single().Requests.Single().RequestId);
        var resolved = Request(5,"owner","cmd",5);
        resolved.Type = "approval.resolved";
        resolved.Payload = """{"approvalId":"a1"}""";
        db.ConversationEvents.Add(resolved);
        await db.SaveChangesAsync();
        Assert.IsEmpty((await InboxAsync()).Items);
    }
}
