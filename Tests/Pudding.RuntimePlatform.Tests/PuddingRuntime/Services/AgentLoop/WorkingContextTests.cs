using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingContextHandoff;
using PuddingRuntime.Services.AgentLoop;
using PuddingRuntime.Services.Skills;

namespace PuddingRuntimeTests.Services.AgentLoop;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class WorkingContextTests
{
    private static AgentLoopContext Context(string session = "s", bool restored = false) => new()
    {
        WorkspaceId = "w", AgentInstanceId = "a", SessionId = session, AgentTemplateId = "template",
        UserMessage = "go", MaxRounds = 8, HistoryRestored = restored, EffectiveInputLimit = 64000
    };

    private static readonly RuntimeDispatchRequest Request = new()
        { SessionId = "s", WorkspaceId = "w", AgentTemplateId = "template", MessageText = "go" };
    private static SkillResult Success(string text) => new() { Success = true, Output = text };
    private static SkillResult Goal(string next = "test") => Success(JsonSerializer.Serialize(new
    {
        status = "ok", goal_run = "authoritative", iterations_started = 3, max_iterations = 7, aggregate_version = 42,
        content = "# 目标\nship code\n必须先审批\n" + string.Join('\n', Enumerable.Repeat("old log entry", 300))
            + "\n## 阻塞\npermission\n## 下一步\n" + next
    }));

    [TestMethod]
    public void GoalPreservesAuthorityConstraintsAndRecoveryPath()
    {
        var original = Goal();
        var projected = GoalNoteProjection.Project("{}", original, out var version, out var count);
        Assert.IsTrue(projected.Output.Length < original.Output.Length / 2);
        using var doc = JsonDocument.Parse(projected.Output);
        var root = doc.RootElement;
        Assert.AreEqual(42, root.GetProperty("aggregate_version").GetInt32());
        Assert.AreEqual("authoritative", root.GetProperty("goal_run").GetString());
        var content = root.GetProperty("content").GetString();
        foreach (var keyword in new[] { "必须先审批", "permission", "test" }) StringAssert.Contains(content!, keyword);
        Assert.AreEqual("3/7", count);
        var dense = Goal("follow-up").Output;
        var note = System.Text.Json.Nodes.JsonNode.Parse(dense)!;
        note["content"] = note["content"]!.GetValue<string>().Replace("必须先审批", "必须先审批" + new string('x', 1000));
        StringAssert.Contains(GoalNoteProjection.Project("{}", Success(note.ToJsonString()), out _, out _).Output, "follow-up");
        GoalNoteProjection.Project("{}", Goal("deploy"), out var changed, out _);
        Assert.AreNotEqual(version, changed);
        Assert.AreSame(original, GoalNoteProjection.Project("""{"full":true}""", original, out _, out _));
        var broken = Success("{");
        Assert.AreSame(broken, GoalNoteProjection.Project("{}", broken, out _, out _));
    }

    [TestMethod]
    public async Task RecoveryIsScopedAndWritesNoArgumentsOrToolOutput()
    {
        var paths = new PuddingDataPaths { DataRoot = Path.Combine(Path.GetTempPath(), "checkpoint-" + Guid.NewGuid()) };
        var hook = new ModelCostFeedbackHook(NullLogger<ModelCostFeedbackHook>.Instance, paths: paths);
        try
        {
            var first = Context();
            await hook.OnLoopStartAsync(first);
            await hook.OnToolResultTransformingAsync(first, 1, "goal_read", "{}", Goal());
            await hook.OnToolResultTransformingAsync(first, 2, "shell", "private-command", Success("private-result"));
            var file = Directory.GetFiles(Path.Combine(paths.RuntimeRoot, "context-checkpoints")).Single();
            Assert.IsFalse(File.ReadAllText(file).Contains("private-"));
            await new HandoffStore(Path.Combine(paths.RuntimeRoot, "context-handoffs"))
                .SaveAsync(new("w", "s", "a"), "user correction 724, next verify");
            foreach (var ctx in new[] { Context(restored: true), Context("other", true), Context() })
            {
                await hook.OnLoopStartAsync(ctx);
                var raw = new ChatMessage(ChatRole.User, "go");
                var m = ctx.CostFeedback!.Prepare([raw], [], null, null, Request)[^1].Content!;
                var show = ctx.HistoryRestored && ctx.SessionId == "s";
                Assert.AreEqual(show, m.Contains("correction 724"));
                Assert.AreEqual(show, m.Contains("3/7"));
                Assert.AreEqual("go", raw.Content);
                ctx.CostFeedback.CompleteRound(TimeSpan.Zero, null, () => 10);
                m = ctx.CostFeedback.Prepare([ChatMessage.ContextSummary("checkpoint"), raw], [], null, null, Request)[^1].Content!;
                Assert.AreEqual(ctx.SessionId == "s", m.Contains("correction 724"));
            }
        }
        finally { if (Directory.Exists(paths.DataRoot)) Directory.Delete(paths.DataRoot, true); }
    }

    [TestMethod]
    public async Task ReportsDeltaCacheAndFailuresWithoutInventingUnknowns()
    {
        var ctx = Context();
        var hook = new ModelCostFeedbackHook(NullLogger<ModelCostFeedbackHook>.Instance);
        await hook.OnLoopStartAsync(ctx);
        var f = ctx.CostFeedback!;
        string Next(int input) => f.Prepare([new(ChatRole.User, "hi")], [], null,
            new ContextUsageSnapshot { UsedTokens = input }, Request)[^1].Content!;
        Assert.IsFalse(Next(8000).Contains("前轮缓存"));
        f.CompleteRound(TimeSpan.Zero, new() { PromptTokens = 8000, PromptCacheHitTokens = 7920 }, () => 1);
        await hook.OnToolResultTransformingAsync(ctx, 1, "goal_read", "{}", Goal());
        var second = Next(9000);
        foreach (var text in new[] { "前轮缓存99%", "R2", "目标3/7", "+" }) StringAssert.Contains(second, text);
        f.CompleteRound(TimeSpan.Zero, new() { PromptTokens = 9000, PromptCacheHitTokens = 900 }, () => 1);
        for (var i = 0; i < 2; i++)
            await hook.OnToolResultTransformingAsync(ctx, 2, "file_read", "{}", Success("x") with { Success = false });
        var third = Next(20000);
        foreach (var text in new[] { "↓检查前缀", "增长快", "连败2" }) StringAssert.Contains(third, text);
        Assert.AreEqual(third, Next(20000));
    }

    [TestMethod]
    public async Task OnlyReferencesVisibleSuccessfulReadsAndRetainsOriginalOnRetryOrEviction()
    {
        var ctx = Context();
        await new ModelCostFeedbackHook(NullLogger<ModelCostFeedbackHook>.Instance).OnLoopStartAsync(ctx);
        var raw = "✅ Tool 'file_read' succeeded (exit=0):\n" +
            string.Join('\n', Enumerable.Range(1, 100).Select(i => "data line " + i));
        var history = new List<ChatMessage>();
        string Add(string id, string text, string args = "{}")
        {
            history.Add(new(ChatRole.Assistant, "", ToolCalls: [new(id, "file_read", args)]));
            history.Add(new(ChatRole.Tool, text, ToolCallId: id));
            return ctx.CostFeedback!.Prepare(history, [], null, null, Request)[^1].Content!;
        }
        StringAssert.Contains(Add("a", raw), "data line 70");
        StringAssert.Contains(Add("b", raw), "复读");
        StringAssert.Contains(Add("c", raw), "data line 70");
        var delta = Add("d", raw.Replace("data line 49", "changed"));
        StringAssert.Contains(delta, "changed");
        StringAssert.Contains(delta, "第 49 行");
        Assert.IsFalse(delta.Contains("data line 70"));
        Assert.AreEqual(raw, history[3].Content);
        StringAssert.Contains(Add("e", raw), "data line 70");
        StringAssert.Contains(Add("f", raw, """{"page":2}"""), "data line 70");
        history.Clear();
        StringAssert.Contains(Add("g", raw), "data line 70");
        StringAssert.Contains(Add("h", "failed " + raw), "data line 70");
    }
}
