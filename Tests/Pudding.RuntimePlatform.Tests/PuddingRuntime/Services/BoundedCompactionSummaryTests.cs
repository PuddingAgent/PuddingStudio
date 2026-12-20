using System.Text;
using System.Text.Json;
using PuddingCode.Models;
using PuddingRuntime.Services;

namespace PuddingRuntimeTests.Services;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class BoundedCompactionSummaryTests
{
    [TestMethod]
    public void ResponsesSource_DeduplicatesOnlyVerbatimReplies_AndPreservesNativeItems()
    {
        const string text = "中文原文 \"甲\" 与路径 C:\\文件";
        var native = JsonSerializer.Serialize(new
        {
            type = "message", id = "msg-1", content = new[] { new { type = "output_text", text } },
        });
        var original = new ChatMessage(ChatRole.Assistant, text, ReasoningContent: "保留额外信息",
            ContinuationState: new("responses", [native]));
        static JsonElement Render(ChatMessage message, string protocol)
        {
            var quoted = BoundedCompactionSummary.CreateParts([message], protocol: protocol).Single()[1].Content!;
            return JsonSerializer.Deserialize<JsonElement>(quoted[(quoted.IndexOf('\n') + 1)..]);
        }

        var result = Render(original, "responses");
        Assert.AreEqual(JsonValueKind.Null, result.GetProperty("content").ValueKind);
        Assert.AreEqual(native, result.GetProperty("ContinuationState").GetProperty("OutputItemsJson")[0].GetString());
        Assert.AreEqual(original.ReasoningContent, result.GetProperty("ReasoningContent").GetString());
        Assert.AreEqual(text, original.Content);
        Assert.AreEqual(text, Render(original, "openai").GetProperty("content").GetString());
        var edited = original with { Content = text + " 更正" };
        Assert.AreEqual(edited.Content, Render(edited, "responses").GetProperty("content").GetString());
        foreach (var item in new[] { "{broken", "[]", native.Replace("output_text", "other") })
        {
            var unknown = original with { ContinuationState = new("responses", [item]) };
            Assert.AreEqual(text, Render(unknown, "responses").GetProperty("content").GetString());
        }
    }

    [TestMethod]
    public void ResponsesParts_FitEncodedBudgetWithoutExpandingChineseTwice()
    {
        var text = string.Concat(Enumerable.Repeat("中文材料\n", 12000));
        ChatMessage[] source = [new(ChatRole.User, text)];
        var ordinary = BoundedCompactionSummary.CreateParts(source);
        var compact = BoundedCompactionSummary.CreateParts(source, protocol: "responses");
        Assert.IsTrue(compact.Count < ordinary.Count);
        foreach (var part in compact)
            Assert.IsTrue(LlmRequestTextBudget.Measure(part, []) <= BoundedCompactionSummary.PartTextBytes);
        var rendered = string.Concat(compact.SelectMany(p => p.Skip(1))
            .Select(m => m.Content![(m.Content!.IndexOf('\n') + 1)..]));
        Assert.AreEqual(text, JsonSerializer.Deserialize<JsonElement>(rendered).GetProperty("content").GetString());
    }

    [TestMethod]
    public async Task CancelledTurnRetainsAcceptedSegments_ForExactSameSessionAndInputOnly()
    {
        var checkpoints = new CompactionSummaryCheckpointStore();
        ChatMessage[] source = [new(ChatRole.User, new string('x', 300_000))];
        var calls = 0;
        await Assert.ThrowsAsync<OperationCanceledException>(() => BoundedCompactionSummary.GenerateAsync(source, (_, _) =>
        {
            if (++calls == 2) throw new OperationCanceledException();
            return Task.FromResult(Success("accepted first segment"));
        }, CancellationToken.None, checkpoints: checkpoints, checkpointScope: "session/route"));
        Assert.AreEqual(2, calls);

        var resumed = await BoundedCompactionSummary.GenerateAsync(source, (_, _) => Task.FromResult(Success("complete merged checkpoint")),
            CancellationToken.None, checkpoints: checkpoints, checkpointScope: "session/route");
        Assert.IsTrue(resumed.Success);
        Assert.IsTrue(resumed.Attempts[0].ReusedCheckpoint);
        Assert.IsNull(resumed.Attempts[0].PromptTokens, "Reused text is not another provider invocation or charge.");
        Assert.IsTrue(resumed.Attempts.Skip(1).Any(a => !a.ReusedCheckpoint));

        var otherSession = await BoundedCompactionSummary.GenerateAsync(source, (_, _) => Task.FromResult(Success("other session checkpoint")),
            CancellationToken.None, checkpoints: checkpoints, checkpointScope: "other-session/route");
        Assert.IsFalse(otherSession.Attempts.Any(a => a.ReusedCheckpoint));
        var changed = await BoundedCompactionSummary.GenerateAsync([new(ChatRole.User, "changed source")],
            (_, _) => Task.FromResult(Success("changed checkpoint")), CancellationToken.None,
            checkpoints: checkpoints, checkpointScope: "session/route");
        Assert.IsFalse(changed.Attempts.Any(a => a.ReusedCheckpoint));
    }

    [TestMethod]
    public void PreparedSegmentCacheIsBoundedByEntryCountAndCharacters()
    {
        var checkpoints = new CompactionSummaryCheckpointStore(maxEntries: 2, maxCharacters: 10);
        checkpoints.Save("s", "1", "first");
        checkpoints.Save("s", "2", "next");
        Assert.AreEqual("first", checkpoints.Find("s", "1"));
        checkpoints.Save("s", "3", "third");
        Assert.IsNull(checkpoints.Find("s", "2"));
        Assert.AreEqual("first", checkpoints.Find("s", "1"));
        checkpoints.Save("s", "oversized", new string('x', 11));
        Assert.IsNull(checkpoints.Find("s", "oversized"));
        Assert.AreEqual("third", checkpoints.Find("s", "3"));
    }

    [TestMethod]
    public void PreparedSegmentCacheExpiresWithoutExtendingLifetimeOnReads()
    {
        var clock = new CheckpointClock();
        var checkpoints = new CompactionSummaryCheckpointStore(clock: clock);
        checkpoints.Save("session", "input", "complete checkpoint");
        clock.Now = clock.Now.AddMinutes(29);
        Assert.IsNotNull(checkpoints.Find("session", "input"));
        clock.Now = clock.Now.AddMinutes(1);
        Assert.IsNull(checkpoints.Find("session", "input"));
    }

    private sealed class CheckpointClock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [TestMethod]
    public async Task LargeSource_IsBounded_AndAllSegmentsAreMergedBeforeSuccess()
    {
        var source = new[] { new ChatMessage(ChatRole.User, new string('x', 1_450_000)) };
        var calls = new List<IReadOnlyList<ChatMessage>>();
        var result = await BoundedCompactionSummary.GenerateAsync(source, (messages, index) =>
        {
            calls.Add(messages);
            Assert.IsTrue(messages.Sum(m => Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(m.Content)))
                <= BoundedCompactionSummary.PartTextBytes);
            return Task.FromResult(Success($"checkpoint {index}: pending work"));
        }, CancellationToken.None);
        Assert.IsTrue(result.Success);
        Assert.IsTrue(calls.Count > 2);
        var finalInput = string.Join("\n", calls[^1].Select(m => m.Content));
        for (var i = 1; i < calls.Count; i++)
            StringAssert.Contains(finalInput, $"checkpoint {i}: pending work");
    }

    [TestMethod]
    public void SourceSplitting_PreservesUnicodeToolResultsAndImages()
    {
        var content = string.Concat(Enumerable.Repeat("中文🙂\\\"", 12000));
        var source = new ChatMessage(ChatRole.Tool, content, "call-1", "read_file",
            ContentParts: [new LlmTextPart(content), new LlmImagePart("image-1", "high")]);
        var parts = BoundedCompactionSummary.CreateParts([source]);
        Assert.IsTrue(parts.Count > 1);
        var pieces = parts.SelectMany(p => p.Skip(1)).ToArray();
        var reconstructed = string.Concat(pieces.Select(m => m.Content![(m.Content!.IndexOf('\n') + 1)..]));
        using var json = JsonDocument.Parse(reconstructed);
        Assert.AreEqual(content + "\n[attached image: image-1]", json.RootElement.GetProperty("content").GetString());
        Assert.AreEqual("call-1", json.RootElement.GetProperty("ToolCallId").GetString());
        Assert.AreEqual(1, pieces.Sum(m => ChatMessageMultimodalNormalizer.GetImageParts(m).Count));
        Assert.AreEqual("high", ChatMessageMultimodalNormalizer.GetImageParts(pieces[0]).Single().Detail);
        Assert.AreEqual(content, source.Content, "不得改动原历史");
    }

    [TestMethod]
    [DataRow("truncated")]
    [DataRow("failed")]
    [DataRow("empty")]
    public async Task AnySegmentFailure_DoesNotReturnPartialSummary(string failure)
    {
        var calls = 0;
        var result = await BoundedCompactionSummary.GenerateAsync(
            [new ChatMessage(ChatRole.User, new string('x', 500_000))], (_, _) =>
            {
                calls++;
                return Task.FromResult(calls == 1 ? Success("good first segment") : failure switch
                {
                    "failed" => AgentExecutionLlmInvocationResult.CreateFatal("upload reset"),
                    "empty" => Success(""),
                    _ => AgentExecutionLlmInvocationResult.CreateSuccess(new LlmResponse("partial", null) { FinishReason = "length" }, null),
                });
            }, CancellationToken.None);
        Assert.IsFalse(result.Success);
        Assert.IsNull(result.Response);
        if (failure == "truncated")
        {
            Assert.IsTrue(calls > 2 && calls <= BoundedCompactionSummary.MaxCalls);
            Assert.AreEqual("length", result.Attempts.Last().FinishReason);
            StringAssert.Contains(result.FailureCode!, "exhausted");
        }
        else Assert.AreEqual(2, calls);
    }

    [TestMethod]
    public async Task Cancellation_StopsBeforeCallingProvider()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => BoundedCompactionSummary.GenerateAsync(
            [new ChatMessage(ChatRole.User, "source")], (_, _) => throw new AssertFailedException("must not invoke"), cancellation.Token));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OversizedSummary_RegeneratesFromSameSourceOnce_WithoutTruncation(bool alwaysOversized)
    {
        var source = new[] { new ChatMessage(ChatRole.Assistant, "original complete source; preserve this constraint") };
        var calls = 0;
        var result = await BoundedCompactionSummary.GenerateAsync(source, (messages, _) =>
        {
            calls++;
            StringAssert.Contains(string.Join("\n", messages.Select(m => m.Content)), "original complete source");
            return Task.FromResult(Success(calls == 1 || alwaysOversized ? new string('中', 200) : "concise complete checkpoint"));
        }, CancellationToken.None, allowance: new PuddingContextPolicy.ContextSummaryAllowance(100, 120, 0));
        Assert.AreEqual(2, calls);
        Assert.AreEqual(!alwaysOversized, result.Success);
        if (alwaysOversized) Assert.IsNull(result.Response);
        else Assert.AreEqual("concise complete checkpoint", result.Response!.Content);
    }

    [TestMethod]
    public async Task TruncatedThenComplete_RegeneratesOriginalSource_AndKeepsAttemptEvidence()
    {
        var calls = 0;
        var result = await BoundedCompactionSummary.GenerateAsync(
            [new ChatMessage(ChatRole.User, "COMPLETE ORIGINAL SOURCE")], (messages, _) =>
            {
                calls++;
                var input = string.Join("\n", messages.Select(m => m.Content));
                StringAssert.Contains(input, "COMPLETE ORIGINAL SOURCE");
                Assert.IsFalse(input.Contains("DISCARDED PARTIAL"));
                return Task.FromResult(calls == 1 ? AgentExecutionLlmInvocationResult.CreateSuccess(
                    new LlmResponse("DISCARDED PARTIAL", null, Usage: new TokenUsageDto
                    { PromptTokens = 30292, CompletionTokens = 4005, ReasoningTokens = 0 }) { FinishReason = "length" }, null)
                    : Success("complete checkpoint"));
            }, CancellationToken.None, allowance: new(4005, 108734, 90533));
        Assert.IsTrue(result.Success);
        Assert.AreEqual(2, calls);
        Assert.AreEqual("output_truncated", result.Attempts[0].Decision);
        Assert.AreEqual(4005, result.Attempts[0].CompletionTokens);
        Assert.AreEqual(0, result.Attempts[0].ReasoningTokens);
        Assert.AreEqual("accepted", result.Attempts[1].Decision);
    }

    [TestMethod]
    public async Task MergeOverBudget_DoesNotRecursivelySplitAlreadySummarizedParts()
    {
        ChatMessage[] source = [new(ChatRole.User, new string('x', 160_000))];
        var progress = new List<(int Done, int Total, bool Merging)>();
        var result = await BoundedCompactionSummary.GenerateAsync(source, (messages, call) =>
        {
            Assert.IsFalse(messages[0].Content!.Contains("2500–4000"));
            return Task.FromResult(Success(call <= 2 ? $"chunk-{call}" : new string('中', 500)));
        }, CancellationToken.None, allowance: new(100, 400, 0),
            reportProgress: (done, total, merging) => progress.Add((done, total, merging)));
        Assert.IsFalse(result.Success);
        Assert.IsNull(result.Response);
        Assert.AreEqual("summary_over_budget_recovery_exhausted", result.FailureCode);
        Assert.AreEqual(4, result.Attempts.Count);
        CollectionAssert.AreEqual(new[] { (0, 2, false), (1, 2, false), (2, 2, true) }, progress);
    }

    [TestMethod]
    public async Task DenseSource_SplitsAfterTwoRejections_AndMergesEveryCompleteChild()
    {
        var calls = 0;
        var result = await BoundedCompactionSummary.GenerateAsync(
            [new ChatMessage(ChatRole.User, new string('a', 9000)), new ChatMessage(ChatRole.Tool, new string('b', 9000))], (messages, _) =>
            {
                calls++;
                var input = string.Join("\n", messages.Select(m => m.Content));
                Assert.IsFalse(input.Contains("DISCARDED"));
                if (calls <= 2) return Task.FromResult(AgentExecutionLlmInvocationResult.CreateSuccess(
                    new LlmResponse("DISCARDED", null) { FinishReason = "length" }, null));
                if (input.Contains("child-a") || input.Contains("child-b"))
                {
                    StringAssert.Contains(input, "child-a");
                    StringAssert.Contains(input, "child-b");
                    return Task.FromResult(Success("merged checkpoint"));
                }
                return Task.FromResult(Success(input.Contains("aaaa") ? "child-a" : "child-b"));
            }, CancellationToken.None, allowance: new(100, 2000, 0));
        Assert.IsTrue(result.Success);
        Assert.AreEqual("merged checkpoint", result.Response!.Content);
        Assert.AreEqual(5, calls);
        CollectionAssert.AreEqual(new[] { "map", "map", "split", "split", "merge" }, result.Attempts.Select(a => a.Stage).ToArray());
    }

    [TestMethod]
    public async Task StricterRetryCheckpoint_IsReusedOnRetryZeroInSubsequentRun()
    {
        var checkpoints = new CompactionSummaryCheckpointStore();
        var source = new[] { new ChatMessage(ChatRole.User, "source requiring stricter retry") };
        var allowance = new PuddingContextPolicy.ContextSummaryAllowance(100, 120, 0);
        var calls = 0;

        var first = await BoundedCompactionSummary.GenerateAsync(source, (_, _) =>
        {
            calls++;
            return Task.FromResult(Success(calls == 1 ? new string('中', 200) : "concise retry checkpoint"));
        }, CancellationToken.None, allowance: allowance, checkpoints: checkpoints, checkpointScope: "scope-1");

        Assert.IsTrue(first.Success);
        Assert.AreEqual(2, calls);
        Assert.AreEqual("concise retry checkpoint", first.Response!.Content);

        // Next run on the exact same source span must hit the aliased checkpoint on retry=0 with zero LLM calls.
        var second = await BoundedCompactionSummary.GenerateAsync(source, (_, _) =>
            throw new AssertFailedException("must reuse aliased retry checkpoint"),
            CancellationToken.None, allowance: allowance, checkpoints: checkpoints, checkpointScope: "scope-1");

        Assert.IsTrue(second.Success);
        Assert.AreEqual("concise retry checkpoint", second.Response!.Content);
        Assert.AreEqual(1, second.Attempts.Count);
        Assert.IsTrue(second.Attempts[0].ReusedCheckpoint);
    }

    private static AgentExecutionLlmInvocationResult Success(string text)
        => AgentExecutionLlmInvocationResult.CreateSuccess(new LlmResponse(text, null) { FinishReason = "stop" }, null);
}
