using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PuddingHarnessAudit;

namespace PuddingHarnessAuditTests;

[TestClass]
[TestCategory("Component.PuddingHarnessAudit")]
[TestCategory("Domain.Foundation")]
public sealed class HarnessAnalyzerTests
{
    private static HarnessTurn Turn(int day = 1) => new()
    {
        SchemaVersion = 1, SessionKey = "s", ProviderId = "p", ModelId = "a", HarnessVersion = "v1",
        CompletedAt = new(2026, 1, day, 12, 0, 0, TimeSpan.Zero), StopReason = "Done", Rounds = [], Tools = []
    };

    private static AuditGroup Analyze(params HarnessTurn[] turns) => HarnessAnalyzer.Analyze(turns).Groups.Single();

    [TestMethod]
    public void OnlyBclReferences()
    {
        foreach (var r in typeof(HarnessTurn).Assembly.GetReferencedAssemblies())
            Assert.IsTrue(r.Name == "netstandard" || r.Name!.StartsWith("System.", StringComparison.Ordinal), r.Name);
        Assert.IsFalse(AppDomain.CurrentDomain.GetAssemblies().Any(a =>
            a.GetName().Name is "PuddingRuntime" or "PuddingHost" or "PuddingCore" or "Microsoft.CodeAnalysis" or "Microsoft.Build"));
    }

    [TestMethod]
    public void JsonRoundTripRejectsPartialAndUnknownRecords()
    {
        var json = JsonSerializer.Serialize(Turn() with { Rounds = [new(1, 20, 0, null, [])] }, HarnessTurn.Json);
        Assert.AreEqual(0d, HarnessTurn.ParseLine(json)!.Rounds.Single().CacheHitRatio);
        foreach (var bad in new[] { "{}", "null", json[..^1], json.Replace("Version\":1", "Version\":2"),
            json.Replace("\"changes\":[]", "\"missing\":[]"),
            json.Replace("\"tools\":[]", "\"tools\":[null]"), json.Replace("\"rounds\":[", "\"rounds\":[null,") })
            Assert.IsNull(HarnessTurn.ParseLine(bad));
    }

    [TestMethod]
    public void TaxDoesNotDoubleCountNestedStagesOrIncludeTools()
    {
        var turn = Turn() with { ContextAssembleMs = 60, ContextStagesMs = new() { ["memory_recall"] = 55 },
            ModelMs = 100, CompactionMs = 30, LlmPrepareMs = 10, ToolMs = 500 };
        var group = Analyze(turn);
        Assert.AreEqual(.5, group.Metrics.HarnessTax);
        Assert.Contains("memory_recall 55", group.Findings.Single().Conclusion);
        Assert.IsEmpty(Analyze(turn with { ModelMs = 300 }).Findings);
        Assert.IsNull(Analyze(Turn()).Metrics.HarnessTax);
    }

    [TestMethod]
    public void BounceIsPerSpillAndBudget()
    {
        var result = Analyze(Turn() with
        {
            ToolSpills = [new(1, "shell", 50000, 8000, 8192, true, true),
                new(2, "shell", 50000, 8000, 8192, false, false), new(3, "shell", 50000, 16000, 16384, false, false)]
        }).Findings.Single();
        Assert.AreEqual(1, result.Hits);
        Assert.AreEqual(2, result.Samples);
        Assert.Contains("16 KiB", result.Conclusion);
    }

    [TestMethod]
    public void QuietRulesRequireDailyEvaluationAndZeroHits()
    {
        var rows = Enumerable.Range(1, 7).Select(i => Turn(i) with { EvaluatedRules = ["Hook/r", "guard"] }).ToArray();
        Assert.HasCount(2, Analyze(rows).Findings);
        Assert.IsEmpty(Analyze(rows.Where((_, i) => i != 2).ToArray()).Findings);
        rows[1] = rows[1] with { GuardrailHits = [new(1, "guard")], HookInterventions = [new(1, "Hook", "r", false, "x")] };
        Assert.IsEmpty(Analyze(rows).Findings);
    }

    [TestMethod]
    public void RepeatedFailureUsesSameToolWithinTwoRounds()
    {
        var t = Turn() with { HookInterventions = [new(1, "Hook", "r", true, "x", "syntax")],
            Tools = [new(2, "y", true), new(3, "x", false, "syntax")] };
        Assert.IsTrue(Analyze(t, t, t).Findings.Any(f => f.Detector == "DeadOrNoisyHook"));
        var late = t with { Tools = [new(4, "x", false, "syntax")] };
        Assert.IsFalse(Analyze(late, late, late).Findings.Any(f => f.Detector == "DeadOrNoisyHook"));
    }

    [TestMethod]
    public void ThrashStaysInSessionAndMissingUsageBreaksContinuity()
    {
        var high = Turn() with { Rounds = [new(1, 100, 90, null, [])] };
        var low = Turn(3) with { Rounds = [new(1, 200, 10, true, ["pruning"])] };
        var g = Analyze(low, high);
        Assert.AreEqual(100d / 300, g.Metrics.CacheHitRatio);
        Assert.AreEqual("pruning", g.Findings.Single().Subject);
        Assert.IsEmpty(Analyze(high, low with { SessionKey = "other" }).Findings);
        var unknown = Turn(2) with { Rounds = [new(1, 400, null, null, [])] };
        Assert.IsEmpty(Analyze(high, unknown, low).Findings);
        Assert.IsNull(Analyze(unknown).Metrics.CacheHitRatio);
    }

    [TestMethod]
    public void ErrorRatesUseAllCallsOfThatTool()
    {
        var t = Turn() with { Tools = [new(1, "shell", true), new(1, "shell", false, "and_and"), new(1, "x", true)] };
        var g = Analyze(t, t, t);
        Assert.AreEqual(1d / 3, g.Metrics.ToolFailureRate);
        var f = g.Findings.Single();
        Assert.AreEqual("shell/and_and", f.Subject);
        Assert.AreEqual(6, f.Samples);
        Assert.AreEqual(3, f.Hits);
    }

    [TestMethod]
    public void CompareHoldsOtherAxisAndProviderConstant()
    {
        var t = Turn();
        var groups = HarnessAnalyzer.Analyze([t, t with { ModelId = "b", Steering = true, Retries = 1 },
            t with { HarnessVersion = "v2" }, t with { ProviderId = "q", ModelId = "b" }]).Groups;
        var diff = HarnessAnalyzer.Compare(groups, true, "a", "b").Single();
        Assert.AreEqual(1d, diff.Candidate.SteeringRate);
        Assert.AreEqual(1d, diff.Candidate.RetryRate);
        Assert.IsNull(diff.Baseline.SpillRate);
        Assert.AreEqual("a", HarnessAnalyzer.Compare(groups, false, "v1", "v2").Single().B.ModelId);
    }
}
