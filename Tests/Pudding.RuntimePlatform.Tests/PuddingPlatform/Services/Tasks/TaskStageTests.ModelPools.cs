using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Moq;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingPlatform.Services.Agents;
using PuddingWorkspaceIsolation;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services.Tasks;

public sealed partial class TaskStageTests
{
    private void Mixed(string mode = "reuse_then_spawn", int capacity = 2)
    {
        var pool = models.Pools[0];
        models.Pools = [pool with { AgentAcquisitionMode = mode, Members = [
            pool.Members[0] with { MaxConcurrent = capacity, Parameters = new() { ReasoningEffort = "high" } },
            new() { MemberId = "second", Priority = 2, SourceKind = "api", ProviderId = "remote", ModelId = "reason" }
        ] }];
    }

    private async Task<TaskStage> Dispatch() => await Act(0, "stage_dispatch", new());

    [TestMethod]
    public async Task ExistingTemplatesAndFrozenStepsUpgradeOnlyOnce()
    {
        await Apply("docs_lightweight");
        var template = (await Room()).PolicyTemplate;
        var legacy = StageStorage.Json(template).Replace("allowedPoolIds", "allowedTiers")
            .Replace("pool_lightweight", "lightweight").Replace("pool_reasoning", "reasoning")
            .Replace("pool_coding", "coding_cli").Replace("pool_reviewer", "reviewer_cli")
            .Replace(",\"agentAcquisitionMode\":\"inherit_pool\"", "");
        await using var db = factory.CreateDbContext();
        await db.Database.ExecuteSqlAsync($"INSERT INTO dispatch_policy_templates VALUES({Ws},{template.TemplateId},{legacy})");
        await db.Database.ExecuteSqlAsync($"UPDATE task_stages SET body=replace(replace(body,'allowedPoolIds','allowedTiers'),'pool_coding','coding_cli') WHERE kind='implement'");
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        await StageStorage.UpgradePoolsAsync(db, default);
        var room = await Room();
        CollectionAssert.AreEqual(new[] { "pool_lightweight", "pool_reasoning", "pool_coding", "pool_reviewer" },
            room.PolicyTemplate.Steps[0].AllowedPoolIds);
        Assert.AreEqual("inherit_pool", room.PolicyTemplate.Steps[0].AgentAcquisitionMode);
        Assert.AreEqual("pool_coding", room.Stages[2].AllowedPoolIds.Single());
        Assert.IsFalse(await db.Database.SqlQuery<int>($"SELECT 1 Value FROM dispatch_policy_templates WHERE instr(body,'allowedTiers')>0").AnyAsync());
    }

    [TestMethod]
    public async Task ResidentFirstThenSpawnThenOverflow()
    {
        Mixed();
        await settings.UpdateAsync(Ws, User.Id, new(Ws, MaxConcurrentResearch: 4), 1, default);
        await Apply();
        var first = await Dispatch();
        Assert.AreEqual("a", first.AgentId);
        Assert.IsFalse(first.TaskBound);
        id = await Create();
        await Apply();
        var current = (await Room()).Stages[0];
        await Act(0, "edit", new() { ExpectedVersion = current.Version, AgentAcquisitionMode = "always_spawn_task_bound" });
        var second = await Dispatch();
        Assert.IsTrue(second.TaskBound);
        Assert.AreEqual("pro", second.ModelId);
        Assert.AreEqual("high", second.ModelParameters!.ReasoningEffort);
        id = await Create();
        await Apply();
        var third = await Dispatch();
        Assert.AreEqual("api", third.SourceKind);
        Assert.AreEqual("remote", third.ProviderId);
        Assert.AreNotEqual(second.AgentId, third.AgentId);
        id = await Create();
        await Apply();
        await Fails("stage.agent_busy", async () => await Dispatch(), 409);
    }

    [TestMethod]
    public async Task OnlyResidentCannotSpawnAndUnavailableMemberOverflows()
    {
        Mixed("reuse_resident_only");
        models.Unavailable.Add("pro");
        await Apply();
        await Fails("stage.agent_busy", async () => await Dispatch(), 409);
        var current = (await Room()).Stages[0];
        await Act(0, "edit", new() { ExpectedVersion = current.Version, AgentAcquisitionMode = "reuse_then_spawn" });
        var next = await Dispatch();
        Assert.IsTrue(next.TaskBound);
        Assert.AreEqual("reason", next.ModelId);
    }

    [TestMethod]
    public async Task ProviderCeilingAndPoolWriteFlagAreIndependent()
    {
        Mixed();
        models.ProviderLimit = 1;
        await Apply();
        await Dispatch();
        id = await Create();
        await SetScopes("Source/Tasks");
        await Apply("quick_fix_fast");
        var stage = await Dispatch();
        Assert.AreEqual("remote", stage.ProviderId);
        await Deliver(0, stage.AgentId!);
        models.Pools[0] = models.Pools[0] with { AllowCodeWrite = false };
        await Fails("stage.model_tier_forbidden", () => Start(2));
    }

    [TestMethod]
    [DataRow("rate_limited")]
    [DataRow("no_output_timeout")]
    [DataRow("cli_start_failed")]
    [DataRow("insufficient_balance")]
    [DataRow("circuit_open")]
    public async Task InfrastructureFailureExchangesReservationAndEmitsTimeline(string reason)
    {
        Mixed();
        await Apply();
        var first = await Dispatch();
        Assert.IsTrue(await service.TryFailoverAsync(Ws, User.Id, first, reason, default));
        var room = await Room();
        var next = room.Stages[0];
        Assert.AreEqual(2, next.Round);
        Assert.AreEqual("reason", next.ModelId);
        Assert.AreEqual("pool_coding", next.PoolId);
        Assert.AreNotEqual(first.RunId, next.RunId);
        Assert.IsFalse(await service.TryFailoverAsync(Ws, User.Id, first, reason, default));
        var evt = room.RecentTimeline.Single(x => x.GetProperty("eventType").GetString() == "stage.model_failover");
        Assert.AreEqual(first.StageId, evt.GetProperty("stageId").GetString());
        var snapshot = evt.GetProperty("snapshot");
        Assert.AreEqual(reason, snapshot.GetProperty("reasonCode").GetString());
        Assert.AreEqual("cli", snapshot.GetProperty("fromSourceKind").GetString());
        Assert.AreEqual("api", snapshot.GetProperty("toSourceKind").GetString());
        Assert.AreEqual("reason", snapshot.GetProperty("toModelId").GetString());
        await using var db = factory.CreateDbContext();
        Assert.AreEqual(next.RunId, (await db.AgentExecutionReservations.SingleAsync(r => r.Status == "active")).ReservationId);
    }

    [TestMethod]
    public async Task ActiveCrewOnAnotherTaskCountsAgainstProviderLimit()
    {
        Mixed();
        models.ProviderLimit = 1;
        models.OtherCrew = [new("busy-crew", "other", "TaskBound", "busy", "other-task", "other-task",
            null, null, [], "coder", "codex", "other-model", null, null) { Online = true, ProviderId = "local" }];
        await Apply();
        Assert.AreEqual("remote", (await Dispatch()).ProviderId);
    }

    [TestMethod]
    public async Task OnlyImplementerResidentForcesIndependentTaskBoundReviewer()
    {
        Mixed();
        models.Residents = ["a"];
        await SetScopes("Source/Tasks");
        await Apply("quick_fix_fast");
        await Start(0);
        await Deliver(0);
        await Start(2);
        await Deliver(2);
        await Fails("stage.self_review_forbidden", () => Start(3), 403);
        var reviewer = await Act(3, "stage_dispatch", new());
        Assert.IsTrue(reviewer.TaskBound);
        Assert.AreNotEqual("a", reviewer.AgentId);
    }

    [TestMethod]
    public async Task OffPeakFilterUsesCandidateWindowsEvenBeforeAgentExists()
    {
        Mixed();
        models.Windows["reason"] = [
            new() { WindowKey = "day", StartLocalTime = "00:00", EndLocalTime = "12:00" },
            new() { WindowKey = "night", StartLocalTime = "12:00", EndLocalTime = "00:00" }
        ];
        await service.BindAsync(Ws, id, User, new() { ExpectedTaskVersion = await Version(), ExecutionWindow = "off_peak_only" }, true, default);
        Assert.AreEqual("reason", (await Dispatch()).ModelId);
    }

    [TestMethod]
    public async Task OffPeakFilterToleratesNullPriceWindowsAndRejectsCandidate()
    {
        Mixed();
        models.NullWindows.Add("reason");
        models.NullWindows.Add("pro");
        await service.BindAsync(Ws, id, User, new() { ExpectedTaskVersion = await Version(), ExecutionWindow = "off_peak_only" }, true, default);
        await Fails("stage.model_tier_forbidden", async () => await Dispatch());
    }

    [TestMethod]
    public async Task CostFirstRoutingToleratesNullPriceWindows()
    {
        Mixed();
        models.NullWindows.Add("reason");
        var pool = models.Pools[0];
        models.Pools = [pool with { RoutingStrategy = "cost_first" }];
        await Apply();
        Assert.AreEqual("pro", (await Dispatch()).ModelId);
    }

    [TestMethod]
    public async Task InvalidPoolAndModeAreRejectedByTemplateAndStepValidation()
    {
        await Apply();
        var stage = (await Room()).Stages[0];
        await Fails("stage.invalid_template", () => Act(0, "edit", new() { ExpectedVersion = stage.Version, AllowedPoolIds = [] }));
        await Fails("stage.invalid_template", () => Act(0, "edit", new() { ExpectedVersion = stage.Version, AgentAcquisitionMode = "spawn" }));
        var template = (await Room()).PolicyTemplate;
        template.Steps[1] = template.Steps[1] with { AllowedPoolIds = ["not/a/pool"] };
        await Fails("stage.invalid_template", () => settings.TemplateAsync(Ws, null, template, null, default));
    }

    [TestMethod]
    public async Task QualityRejectionAndRetryLimitNeverSwitch()
    {
        Mixed();
        await Apply();
        var stage = (await Room()).Stages[0];
        await Act(0, "edit", new() { ExpectedVersion = stage.Version, MaxRounds = 1 });
        var first = await Dispatch();
        foreach (var reason in new[] { "rejected", "stage.write_scope_conflict", "stage.checklist_incomplete", "rate_limited" })
            Assert.IsFalse(await service.TryFailoverAsync(Ws, User.Id, first, reason, default));
        Assert.AreEqual(first.RunId, (await Room()).Stages[0].RunId);
    }

    private sealed class FailingCli(bool dirty) : IStageExecutor
    {
        public string SourceKind => "cli";
        public async Task<string> RunAsync(StageTurn turn, CancellationToken ct)
        {
            if (dirty) await File.WriteAllTextAsync(Path.Combine(turn.Directory, "unexpected.txt"), "work", ct);
            throw new StageInfrastructureException("no_output_timeout");
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task TimeoutCanOnlySwitchAfterCleanWorktreeInspection(bool dirty)
    {
        var tmp = Directory.CreateTempSubdirectory("stage-failover-");
        try
        {
            var project = tmp.CreateSubdirectory("repo").FullName;
            var roots = new Mock<IWorkspaceProjectRootResolver>();
            roots.Setup(x => x.TryGetConfiguredProjectBasePath(Ws)).Returns(project);
            var trees = new TaskCrewWorktrees(PuddingDataPaths.FromRoot(tmp.FullName), new WorkspaceIsolationManager());
            await WorkflowMergeQueue.MergeRepository.ReadAsync(project, default, "init", "-b", "local");
            await WorkflowMergeQueue.MergeRepository.ReadAsync(project, default, "commit", "--allow-empty", "-m", "initial");
            Mixed();
            await Apply();
            using var worker = new StageAutonomousSchedulerWorker(factory, service,
                new StageExecution([new FailingCli(dirty)], roots.Object, trees, models, Mock.Of<IStageAgents>()),
                NullLogger<StageAutonomousSchedulerWorker>.Instance);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await worker.ScanAsync(timeout.Token);
            TaskStage stage;
            while ((stage = (await Room()).Stages[0]).Status == "running" && stage.Round == 1)
                await Task.Delay(75, timeout.Token);
            Assert.AreEqual(dirty ? "blocked" : "running", stage.Status);
            Assert.AreEqual(dirty ? "cli" : "api", stage.SourceKind);
            Assert.AreEqual(!dirty, (await Room()).RecentTimeline.Any(x => x.GetProperty("eventType").GetString() == "stage.model_failover"));
            if (dirty) Assert.AreEqual("stage.worktree_changed", stage.WaitingReason);
        }
        finally
        {
            foreach (var file in tmp.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                if (file.IsReadOnly) file.IsReadOnly = false;
            tmp.Delete(true);
        }
    }

    [TestMethod]
    public async Task ApiWriteScopeIsCheckedBeforeRuntimeAndReadOnlyHasNoWriteTool()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            await Apply();
            var stages = (await Room()).Stages;
            var runtime = new Mock<IToolInvocationService>();
            runtime.Setup(x => x.InvokeAsync(It.IsAny<ToolInvocationRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ToolInvocationResult { Success = true, ToolName = "file_write", ToolCallId = "1" });
            var turn = new StageTurn(Ws, User.Id, stages[2], root.FullName, "", ["src"], true);
            var tools = new StageApiTools(turn, runtime.Object, Mock.Of<IAgentFirewall>());
            static ToolInvocationRequest Write(string path) => new() { WorkspaceId = Ws, SessionId = "s",
                AgentInstanceId = "a", ToolCallId = "1", ToolName = "file_write",
                ArgumentsJson = JsonSerializer.Serialize(new { path, content = "safe" }) };
            foreach (var path in new[] { "src2/file", "../src/file", "src/../x", "src/.git/config", "src/x:stream", root.FullName })
                Assert.IsFalse((await tools.InvokeAsync(Write(path))).Success);
            foreach (var index in new[] { 0, 1, 3 })
            {
                var readOnly = new StageApiTools(turn with { Stage = stages[index] }, runtime.Object, Mock.Of<IAgentFirewall>());
                Assert.IsFalse(readOnly.Definitions().Any(x => x.Name is "file_write" or "file_patch" or "stage_dotnet"));
                Assert.IsFalse((await readOnly.InvokeAsync(Write("src/file"))).Success);
            }
            runtime.VerifyNoOtherCalls();
            Assert.IsTrue((await tools.InvokeAsync(Write("src/file"))).Success);
        }
        finally { root.Delete(); }
    }
}
