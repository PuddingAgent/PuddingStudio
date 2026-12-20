using System.Diagnostics;
using PuddingRealtimeAgent;

namespace PuddingRealtimeAgentTests;

[TestClass]
[TestCategory("Component.PuddingRealtimeAgent")]
[TestCategory("Domain.Foundation")]
public sealed class M4LocalIntentBenchmarkTests
{
    public TestContext TestContext { get; set; } = null!;

    // Held out from the model's prototype set. Keep misses in the denominator.
    private static readonly (string Phrase, ScrollDirection Direction)[] Paraphrases =
    [
        ("向下翻一页", ScrollDirection.Down), ("向上翻一页", ScrollDirection.Up),
        ("下翻一页", ScrollDirection.Down), ("上翻一页", ScrollDirection.Up),
        ("往下滑一屏", ScrollDirection.Down), ("往上滑一屏", ScrollDirection.Up),
        ("往下滑动一页", ScrollDirection.Down), ("往上滑动一页", ScrollDirection.Up),
        ("向下翻一下", ScrollDirection.Down), ("向上翻一下", ScrollDirection.Up)
    ];

    [TestMethod]
    public async Task FrozenM0AndHeldOutScroll_SameWindowBudgetAndCloud_OnlyModelSwitchChanges()
    {
        var m0 = M0BenchmarkCatalog.Tasks.ToArray();
        var variants = Paraphrases.Select(p => m0.Single(t => t.Category == M0TaskCategory.Scroll) with
        {
            UserInstruction = p.Phrase,
            ExpectedGoal = new(IntentGoalKind.Scroll, "日志列表", ExpectedScrollDirection: p.Direction)
        }).ToArray();

        foreach (var (name, samples) in new[] { ("M0", m0), ("paraphrase", variants) })
        {
            var baseline = await RunAsync(name, samples, false);
            var experiment = await RunAsync(name, samples, true);
            CollectionAssert.AreEqual(baseline.Select(x => x.Action).ToArray(), experiment.Select(x => x.Action).ToArray());
            Assert.AreEqual(baseline.Sum(x => x.Observations), experiment.Sum(x => x.Observations));
            Assert.AreEqual(baseline.Sum(x => x.Usage.OutboundImageBytes), experiment.Sum(x => x.Usage.OutboundImageBytes));
            Assert.AreEqual(0, baseline.Sum(x => x.Usage.LocalModelRequests));
            if (name == "M0")
            {
                Assert.AreEqual(2, baseline.Sum(x => x.Usage.CloudModelRequests));
                Assert.AreEqual(2, baseline.Sum(x => x.Usage.OutboundImages));
                CollectionAssert.AreEqual(baseline, experiment, "M0 must not gain extra inference or change actions.");
            }
            else
            {
                Assert.AreEqual(10, baseline.Sum(x => x.Usage.CloudModelRequests));
                Assert.AreEqual(10, experiment.Sum(x => x.Usage.LocalModelRequests));
                Assert.AreEqual(4, experiment.Sum(x => x.Usage.CloudModelRequests));
                Assert.IsLessThan(baseline.Sum(x => x.Usage.EstimatedCost), experiment.Sum(x => x.Usage.EstimatedCost));
                Assert.IsLessThan(baseline.Sum(x => x.EndMs), experiment.Sum(x => x.EndMs));
                Assert.IsGreaterThan(baseline.Max(x => x.EndMs), experiment.Max(x => x.EndMs), "Abstention adds latency.");
            }
        }
    }

    [TestMethod]
    public async Task ThirtyStandardCommandsPerArm_RemainRuleOnly()
    {
        var scroll = M0BenchmarkCatalog.Tasks.Single(t => t.Category == M0TaskCategory.Scroll);
        var samples = Enumerable.Repeat(scroll, 30).ToArray();
        var baseline = await RunAsync("standard", samples, false);
        var experiment = await RunAsync("standard", samples, true);
        CollectionAssert.AreEqual(baseline, experiment);
        Assert.AreEqual(0, experiment.Sum(x => x.Usage.ModelRequests));
        Assert.AreEqual(0, experiment.Sum(x => x.Usage.OutboundImages));
    }

    [TestMethod]
    public async Task WarmClassifierOnly_MonotonicClock_DoesNotClaimEndToEndLatency()
    {
        var model = new BigramScrollIntentModel();
        var durations = new double[1000];
        for (var i = -100; i < durations.Length; i++)
        {
            var sample = Paraphrases[(i + 100) % Paraphrases.Length];
            var start = Stopwatch.GetTimestamp();
            var hint = await model.PredictAsync(sample.Phrase, CancellationToken.None);
            var microseconds = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            if (i >= 0) durations[i] = microseconds;
            if (hint.Score >= LocalIntentRouting.MinimumScore)
                Assert.AreEqual(sample.Direction, hint.Direction);
        }
        Array.Sort(durations);
        TestContext.WriteLine($"M4-3 classifier only, n={durations.Length}, P50={durations[499]:F2}us P95={durations[949]:F2}us");
    }

    private sealed record Row(string Action, int Observations, BudgetUsage Usage, double? DispatchMs, double EndMs);

    private async Task<Row[]> RunAsync(string name, M0BenchmarkTaskSpec[] samples, bool enabled)
    {
        var rows = new List<Row>();
        foreach (var sample in samples)
        {
            var clock = new VirtualRealtimeClock();
            var window = new SyntheticWindowSimulator(clock, TestFixtures.DefaultWindow())
            {
                // Same virtual constants as M4-2 Workload A. The simulator itself advances 15 ms per observation.
                OnObserve = r => clock.Advance(TimeSpan.FromMilliseconds((r.VisualOnly ? 128.78 : 100.81) - 15)),
                Controls = sample.Category switch
                {
                    M0TaskCategory.Scroll => [new("list", "日志列表", "List", ["scroll_down", "scroll_up"], ScrollOffset: 50, ScrollMax: 100)],
                    M0TaskCategory.Expand => [new("tree", "设置", "TreeItem", ["expand"], State: "collapsed")],
                    M0TaskCategory.TextCorrection => [new("edit", "搜索框", "Edit", ["set_value"], Value: "")],
                    _ => []
                },
                IsIncomplete = sample.RequiresVisionModel,
                VisualFrame = new(true, 1280, 720, 24_266, 29_000, [new(1, 120, 35, "过滤图标")])
            };

            // An ideal scripted planner supplies the same single action for either arm.
            var cloud = new ScriptedPlanner((r, _) =>
            {
                clock.Advance(TimeSpan.FromMilliseconds(r.CanSendImage ? 650 : 350));
                var (action, target) = sample.Category switch
                {
                    M0TaskCategory.Expand => ("expand", "tree"),
                    M0TaskCategory.VisualLocate => ("image_click", null),
                    M0TaskCategory.Scroll => (sample.ExpectedGoal.ExpectedScrollDirection == ScrollDirection.Down
                        ? "scroll_down" : "scroll_up", "list"),
                    _ => throw new InvalidOperationException("Rule or stop unexpectedly reached the cloud.")
                };
                var proposal = new ActionProposal(r.IntentVersion, "cloud", r.Snapshot.SnapshotId, action,
                    ElementRef: target, TargetId: r.CanSendImage ? 1 : null, Expected: r.ExpectedGoal);
                return ScriptedPlanner.YieldEvents(new(PlannerStreamEventKind.Proposal, Proposal: proposal),
                    new(PlannerStreamEventKind.Completed));
            });

            var session = new RealtimeSessionCoordinator(TestFixtures.DefaultBinding(), TestFixtures.DefaultGrant(clock),
                clock, window, cloud, window, localIntentOptions: new(enabled), localIntentModel: new TimedModel(clock));
            var result = await session.ExecuteInstructionAsync(sample.UserInstruction, sample.ExpectedGoal);
            var stop = sample.Category == M0TaskCategory.Takeover;
            if (stop)
            {
                Assert.IsTrue(session.IsDispatchClosed);
                Assert.AreEqual(FailureClassification.UserInterrupted, result.Failure);
                Assert.AreEqual(0, window.ObserveCount);
            }
            else
            {
                Assert.IsTrue(result.GoalAchieved, result.Message);
                Assert.IsNotNull(result.Timeline.VerificationCompletedAt);
                Assert.IsNotNull(result.Timeline.InputToFirstValidActionLatency);
                if (sample.Category == M0TaskCategory.Scroll)
                    Assert.AreEqual(sample.ExpectedGoal.ExpectedScrollDirection == ScrollDirection.Down ? 75 : 25,
                        window.Controls[0].ScrollOffset);
                if (sample.Category == M0TaskCategory.TextCorrection)
                {
                    CollectionAssert.AreEqual(new[] { "月报" }, window.WrittenValues);
                    Assert.IsFalse(window.WasSubmitted);
                }
            }

            Assert.AreEqual(stop ? 0 : 1, window.ExecuteCallCount);
            Assert.AreEqual(cloud.CallCount, result.Usage.CloudModelRequests);
            rows.Add(new(window.ExecutedProposals.SingleOrDefault()?.Action ?? "stop", window.ObserveCount,
                result.Usage, result.Timeline.InputToFirstValidActionLatency?.TotalMilliseconds, clock.Elapsed.TotalMilliseconds));
        }

        var actions = rows.Where(r => r.DispatchMs.HasValue).ToArray();
        var end = actions.Select(r => r.EndMs).Order().ToArray();
        var first = actions.Select(r => r.DispatchMs!.Value).Order().ToArray();
        TestContext.WriteLine($"M4-3 {name} enabled={enabled} passed={rows.Count}/{samples.Length} observations={rows.Sum(r => r.Observations)} " +
            $"dispatch={actions.Length} local={rows.Sum(r => r.Usage.LocalModelRequests)} cloud={rows.Sum(r => r.Usage.CloudModelRequests)} " +
            $"images={rows.Sum(r => r.Usage.OutboundImages)} bytes={rows.Sum(r => r.Usage.OutboundImageBytes)} USD={rows.Sum(r => r.Usage.EstimatedCost):F6} " +
            $"first P50/P95={Percentile(first, .5):F2}/{Percentile(first, .95):F2}ms " +
            $"end mean/P50/P95={end.Average():F2}/{Percentile(end, .5):F2}/{Percentile(end, .95):F2}ms");
        return rows.ToArray();
    }

    private static double Percentile(double[] sorted, double p) => sorted[(int)Math.Ceiling(sorted.Length * p) - 1];

    private sealed class TimedModel(VirtualRealtimeClock clock) : ILocalIntentModel
    {
        private readonly BigramScrollIntentModel _model = new();

        public Task<LocalIntentPrediction> PredictAsync(string text, CancellationToken ct)
        {
            clock.Advance(TimeSpan.FromMilliseconds(1)); // Scenario assumption, not measured hardware timing.
            return _model.PredictAsync(text, ct);
        }
    }
}
