using System.Text.Json;
using PuddingCode.Configuration;
using PuddingCode.Runtime;
using PuddingHarnessAudit;
using PuddingRuntime.Services;
using PuddingRuntime.Services.AgentLoop;
using PuddingRuntime.Services.Skills;

namespace PuddingRuntimeTests.Services;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class HarnessTelemetryTests
{
    private static readonly PromptPrefixSnapshot Prefix = new()
    {
        PrefixHash = "private-prefix", ToolSpecHash = "private-spec", SystemPromptHash = "private-system"
    };
    private static readonly SkillResult Success = new() { Success = true, Output = "private-output" };
    private static AgentLoopContext Context(AgentTurnTimingCollector t) => new()
    {
        SessionId = "private-session", WorkspaceId = "private-workspace", AgentInstanceId = "private-agent",
        AgentTemplateId = "private-template", UserMessage = "private-prompt", MaxRounds = 5,
        Timings = t, ProviderId = "https://private-endpoint/?token=private", ModelId = "model"
    };

    [TestMethod]
    public void PrepareSubtractsOnlyCurrentCompactionAndDisposeIsIdempotent()
    {
        var turns = new List<HarnessTurn>();
        var t = new AgentTurnTimingCollector { Audit = new("s", "p", "m", turns.Add) };
        Assert.IsNull(t.LlmPrepareMs);
        t.BeginPrepare();
        t.RegisterCompactionAttempt(70, true, false);
        t.EndPrepare(100);
        t.BeginPrepare();
        t.RegisterCompactionAttempt(null, false, true);
        t.EndPrepare(20);
        Assert.AreEqual(50L, t.ToPayload()["llmPrepareMs"]);
        t.Dispose();
        t.Dispose();
        Assert.AreEqual(50L, turns.Single().LlmPrepareMs);
        Assert.AreEqual(70L, turns.Single().CompactionMs);
    }

    [TestMethod]
    [DataRow(0, false)]
    [DataRow(1, true)]
    [DataRow(2, true)]
    [DataRow(3, false)]
    public void ReadAndCommandMatchOnlyNextTwoRequests(int gap, bool expected)
    {
        var turns = new List<HarnessTurn>();
        var audit = new HarnessTurnCollector("private-session", "p", "m", turns.Add);
        audit.Request(Prefix, 80, 10, 2);
        audit.Tool("shell", """{"command":"private-command  1"}""", Success, false);
        audit.Spill("shell", ".pudding/private-spill.txt", 40000, 8000, 8192);
        for (int i = 0; i < gap; i++) audit.Request(Prefix, 80, 10, 2);
        audit.Tool("file_read", """{"path":"other.txt"}""", Success, false);
        audit.Tool("file_read", """{"path":"C:\\root\\.pudding\\private-spill.txt"}""", Success, false);
        audit.Tool("shell", """{"command":"private-command 1","timeout":30}""", Success, false);
        audit.Finish(new());
        var spill = turns.Single().ToolSpills.Single();
        Assert.AreEqual(expected, spill.ReadBack);
        Assert.AreEqual(expected, spill.Reran);
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(turns));
    }

    [TestMethod]
    public async Task OnlyAcceptedAdviceChangesNextRequestAndNoBodyIsWritten()
    {
        var turns = new List<HarnessTurn>();
        var audit = new HarnessTurnCollector("private-session", "p", "m", turns.Add);
        var t = new AgentTurnTimingCollector { Audit = audit };
        var context = Context(t);
        var hook = new ToolGuidanceHook();
        const string args = """{"command":"Get-ChildItem && private-command","shell":"cmd"}""";
        var failure = Success with { Success = false, Error = "private-error &&" };
        audit.Request(Prefix, 40, 8, 2);
        audit.Tool("shell", args, failure, false);
        var newResult = await hook.OnToolResultTransformingAsync(context, 0, "shell", args, failure);
        Assert.AreNotEqual(failure.Output, newResult.Output);
        audit.Transform(hook, "shell", true, false);
        audit.Request(Prefix, 40, 8, 2);
        audit.Tool("shell", args, failure, false);
        audit.Transform(hook, "shell", true, true);
        t.RegisterRequestTrim(2);
        audit.Steering(1);
        audit.Retry();
        audit.Request(Prefix with { ToolSpecHash = "other", PrefixHash = "changed" }, 40, 9, 1);
        audit.Tool("search_tools", "{}", Success, false);
        t.Dispose();
        var turn = turns.Single();
        Assert.IsTrue(turn.GuardrailHits.Any(g => g.RuleId == "hook_append_budget"));
        Assert.IsTrue(turn.HookInterventions.Any(h => h.RuleId == "shell.pwsh_cmdlet_in_cmd" && h.RewroteOutput));
        Assert.DoesNotContain("hook_injection", turn.Rounds[1].Changes);
        CollectionAssert.IsSubsetOf(new[] { "pruning", "steering", "toolExposure", "hook_injection" }, turn.Rounds[2].Changes);
        Assert.IsTrue(turn.Rounds[2].PrefixChanged);
        Assert.AreEqual(1, turn.Retries);
        Assert.IsTrue(turn.Steering);
        Assert.AreEqual(2, turn.ToolFailureCount);
        Assert.AreEqual("shell_and_and", turn.Tools[0].ErrorFingerprint);
        Assert.AreEqual(1, turn.ToolExposure!.SearchCalls);
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(turn));
    }

    [TestMethod]
    public async Task DamagedArgumentsAndUnavailableDirectoryDoNotBreakLoop()
    {
        var root = Directory.CreateTempSubdirectory("harness-io-");
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "telemetry"), "existing");
            var hook = new HarnessTelemetryHook(PuddingDataPaths.FromRoot(root.FullName));
            await using (hook)
            {
                using var t = new AgentTurnTimingCollector();
                var context = Context(t);
                await hook.OnLoopStartAsync(context);
                context.Audit!.Request(Prefix, 1, 1, 0);
                context.Audit.Tool("shell", "{", Success, false);
                context.Audit.Tool("file_read", """{"path":"\uD800"}""", Success, false);
                await hook.OnCancelledAsync(context);
            }
            Assert.AreEqual(1L, hook.Dropped);
            Assert.AreEqual("existing", File.ReadAllText(Path.Combine(root.FullName, "telemetry")));
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public async Task AcrossTurnsPrefixComparisonRespectsProviderAndAccountsForInterruptedTool()
    {
        var root = Directory.CreateTempSubdirectory("harness-prefix-");
        try
        {
            await using (var hook = new HarnessTelemetryHook(PuddingDataPaths.FromRoot(root.FullName)))
            {
                for (var i = 0; i < 2; i++)
                {
                    using var timing = new AgentTurnTimingCollector();
                    var context = Context(timing);
                    await hook.OnLoopStartAsync(context);
                    var audit = context.Audit!;
                    audit.CostFeedback();
                    audit.Request(Prefix with { PrefixHash = $"private-{i}", ToolSpecHash = $"private-spec-{i}" }, 1, 1, 0);
                    if (i == 0) await hook.OnLoopCompleteAsync(context, "", AgentLoopStopReason.Done);
                    else audit.BeginTool("shell");
                }
            }
            var rows = File.ReadAllLines(root.GetFiles("harness-*.jsonl", SearchOption.AllDirectories).Single().FullName)
                .Select(line => HarnessTurn.ParseLine(line)!).ToArray();
            Assert.IsNull(rows[0].Rounds.Single().PrefixChanged);
            Assert.IsTrue(rows[1].Rounds.Single().PrefixChanged);
            Assert.Contains("toolExposure", rows[1].Rounds.Single().Changes);
            Assert.AreEqual(1, rows[1].Rounds.Single().HookCount);
            Assert.AreEqual("Failed", rows[1].StopReason);
            Assert.AreEqual("execution_interrupted", rows[1].Tools.Single().ErrorFingerprint);
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public async Task ConcurrentTurnsAreIsolatedAndCancelledTurnIsPersisted()
    {
        var root = Directory.CreateTempSubdirectory("harness-queue-");
        try
        {
            var hook = new HarnessTelemetryHook(PuddingDataPaths.FromRoot(root.FullName));
            await using (hook)
            {
                await Task.WhenAll(Enumerable.Range(0, 32).Select(async i =>
                {
                    using var t = new AgentTurnTimingCollector();
                    var context = Context(t);
                    await hook.OnLoopStartAsync(context);
                    await Task.Yield();
                    context.Audit!.Request(Prefix, i, i, 0);
                    if (i == 0) await hook.OnCancelledAsync(context);
                    else await hook.OnLoopCompleteAsync(context, "private-reply", AgentLoopStopReason.Done);
                }));
            }
            var lines = File.ReadAllLines(root.GetFiles("harness-*.jsonl", SearchOption.AllDirectories).Single().FullName);
            Assert.DoesNotContain("private-", string.Join("", lines));
            var rows = lines.Select(line => HarnessTurn.ParseLine(line)!).ToList();
            Assert.HasCount(32, rows);
            Assert.AreEqual(32, rows.Select(t => t.ToolExposure!.Available).Distinct().Count());
            Assert.AreEqual(0, rows.Single(t => t.StopReason == "Cancelled").ToolExposure!.Available);
            Assert.AreEqual(31, rows.Count(t => t.StopReason == "Done"));
        }
        finally { root.Delete(true); }
    }
}
