using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingRuntime.Services.Diagnostics;

namespace PuddingRuntimeTests.Services;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class CompactionDiagnosticJournalTests
{
    [TestMethod]
    public async Task Handoff_CapturesOnlyFirstMatchingRequestAcrossRestart_WithVerbatimTextAndToolDefinitions()
    {
        var root = TestRoot();
        var journal = Create(root);
        var command = new RequestCompactionCommand("old", "ws", "agent", ContextCompactionLevel.Full,
            "manual", "../id:one", null);
        var trace = new CompactionDiagnosticJournal.SnapshotId("ws", "old", command.CompactionId);
        await journal.RecordAsync(trace, "outcome", new { summaryMarkdown = "原文\nexample: password=sample" });
        await journal.RecordHandoffAsync(command, "new", "session_handoff", null);
        var restarted = Create(root);
        await restarted.FirstInputAsync("ws", "old", "wrong", "model", [], []);
        await restarted.FirstInputAsync("other", "new", "wrong", "model", [], []);
        ChatMessage[] input = [new(ChatRole.System, "injected-value") { ContentBeforeInjection = "{{vault:key}}" },
            ChatMessage.ContextSummary("原文"), new(ChatRole.User, "下一条\nhttps://example.org/?a=1")];
        LlmToolDefinition[] tools = [new() { Name = "run_code", Description = "工具", Parameters = new([], []) }];
        await Task.WhenAll(Enumerable.Range(0, 5).Select(i =>
            restarted.FirstInputAsync("ws", "new", "first-" + i, "model", input, tools)));
        await Create(root).FirstInputAsync("ws", "new", "wrong", "model", [], []);
        var folder = Path.Combine(root, "logs", "diagnostics", "compaction-snapshots");
        var lines = File.ReadAllLines(Directory.GetFiles(folder, "*.jsonl").Single());
        Assert.HasCount(3, lines);
        Assert.IsEmpty(Directory.GetFiles(folder, "*.pending"));
        StringAssert.Contains(lines[0], "password=sample");
        Assert.DoesNotContain("injected-value", lines[2]);
        using var first = JsonDocument.Parse(lines[2]);
        Assert.AreEqual("first_input", first.RootElement.GetProperty("kind").GetString());
        Assert.AreEqual("old", first.RootElement.GetProperty("sessionId").GetString());
        Assert.AreEqual(command.CompactionId, first.RootElement.GetProperty("compactionId").GetString());
        var detail = first.RootElement.GetProperty("detail");
        Assert.AreEqual("new", detail.GetProperty("nextSessionId").GetString());
        StringAssert.StartsWith(detail.GetProperty("invocationId").GetString()!, "first-");
        Assert.AreEqual(input[2].Content, detail.GetProperty("messages")[2].GetProperty("content").GetString());
        Assert.AreEqual("run_code", detail.GetProperty("tools")[0].GetProperty("name").GetString());

        var stages = await restarted.ReadAsync("ws", "old", command.CompactionId, default);
        CollectionAssert.AreEqual(new[] { "outcome", "handoff", "first_input" }, stages.Select(s => s.Kind).ToArray());
        Assert.AreEqual("原文\nexample: password=sample", stages[0].Detail.GetProperty("summaryMarkdown").GetString());
        Assert.AreEqual("run_code", stages[2].Detail.GetProperty("tools")[0].GetProperty("name").GetString());
    }

    [TestMethod]
    public async Task SnapshotRead_UsesExactTupleAndOnlyCompleteLines()
    {
        var root = TestRoot();
        var journal = Create(root);
        Assert.IsEmpty(await journal.ReadAsync("ws", "old", "item", default));
        await journal.RecordAsync(new("ws", "old", "item"), "summary_input", new { messages = new[] { "原文" } });
        Assert.IsEmpty(await journal.ReadAsync("other", "old", "item", default));
        Assert.IsEmpty(await journal.ReadAsync("ws", "new", "item", default));
        Assert.IsEmpty(await journal.ReadAsync("ws", "old", "other", default));
        var file = Directory.GetFiles(Path.Combine(root, "logs", "diagnostics", "compaction-snapshots")).Single();
        await File.AppendAllTextAsync(file, "{");
        Assert.HasCount(1, await journal.ReadAsync("ws", "old", "item", default));
        await File.AppendAllTextAsync(file, "\n");
        await Assert.ThrowsAsync<JsonException>(() => journal.ReadAsync("ws", "old", "item", default));
    }

    [TestMethod]
    public async Task SnapshotRead_RejectsMismatchedIdentityAndOversizedFile()
    {
        var root = TestRoot();
        var journal = Create(root);
        await journal.RecordAsync(new("ws", "old", "item"), "generated", new { summary = "example" });
        var file = Directory.GetFiles(Path.Combine(root, "logs", "diagnostics", "compaction-snapshots")).Single();
        await File.WriteAllTextAsync(file, (await File.ReadAllTextAsync(file)).Replace("old", "other"));
        await Assert.ThrowsAsync<InvalidDataException>(() => journal.ReadAsync("ws", "old", "item", default));
        using (var stream = File.OpenWrite(file)) stream.SetLength(32 * 1024 * 1024 + 1);
        await Assert.ThrowsAsync<InvalidDataException>(() => journal.ReadAsync("ws", "old", "item", default));
    }

    [TestMethod]
    public async Task SnapshotRetention_RemovesOldReceipts_AndAnInterruptedReceiptCannotCaptureTheNextTurn()
    {
        var root = TestRoot();
        var journal = Create(root);
        for (var i = 0; i <= CompactionDiagnosticJournal.MaxCases; i++)
            await journal.RecordAsync(new("ws", "src", i.ToString()), "outcome", new { applied = true }, "next");
        var folder = Path.Combine(root, "logs", "diagnostics", "compaction-snapshots");
        Assert.HasCount(CompactionDiagnosticJournal.MaxCases, Directory.GetFiles(folder, "*.jsonl"));
        var pending = Directory.GetFiles(folder, "*.pending");
        Assert.HasCount(CompactionDiagnosticJournal.MaxCases, pending);
        await File.WriteAllTextAsync(pending[0], "{");
        await journal.FirstInputAsync("ws", "next", "first", "model", [], []);
        await Create(root).FirstInputAsync("ws", "next", "later", "model", [], []);
        var lines = Directory.GetFiles(folder, "*.jsonl").SelectMany(File.ReadLines).ToArray();
        Assert.AreEqual(CompactionDiagnosticJournal.MaxCases - 1, lines.Count(line => line.Contains("first_input")));
        Assert.IsFalse(lines.Any(line => line.Contains("later")));
        Assert.IsEmpty(Directory.GetFiles(folder, "*.pending"));
    }

    [TestMethod]
    public async Task FailedHandoff_DoesNotConsumeFutureRequests_AndStorageFailuresDoNotThrow()
    {
        var root = TestRoot();
        var journal = Create(root);
        var command = new RequestCompactionCommand("old", "ws", "agent", ContextCompactionLevel.Full, "manual", "id", null);
        await journal.RecordHandoffAsync(command, null, "session_handoff", "failed");
        await journal.FirstInputAsync("ws", "old", "unrelated", "model", [], []);
        var file = Directory.GetFiles(Path.Combine(root, "logs", "diagnostics", "compaction-snapshots")).Single();
        StringAssert.Contains(File.ReadLines(file).Single(), "handoff_failed");
        await Create(file).RecordHandoffAsync(command, "new", "session_handoff", null);
    }

    [TestMethod]
    public async Task FullBodyCaptureCannotConsumeTerminalEvidenceReserve()
    {
        var root = TestRoot();
        var journal = Create(root);
        var name = await journal.BeginAsync("capacity", new { }, [], CancellationToken.None);
        Assert.IsTrue(await journal.AppendAsync(name, "request", new
        { body = new string('x', (int)CompactionDiagnosticJournal.MaxCaseBytes - 128 * 1024) }, CancellationToken.None));
        Assert.IsFalse(await journal.AppendAsync(name, "request", new { body = new string('x', 128 * 1024) }, CancellationToken.None));
        Assert.IsTrue(await journal.AppendAsync(name, "interrupted", new
        { cancellationReason = "candidate_preparation_idle_timeout", historyPreserved = true }, CancellationToken.None));
        Assert.IsTrue(await journal.AppendAsync(name, "outcome", new { applied = false }, CancellationToken.None));
        var path = Path.Combine(root, "logs", "diagnostics", "compaction", name!);
        Assert.IsTrue(new FileInfo(path).Length <= CompactionDiagnosticJournal.MaxCaseBytes);
        using var last = JsonDocument.Parse(File.ReadLines(path).Last());
        Assert.AreEqual("outcome", last.RootElement.GetProperty("kind").GetString());
    }

    [TestMethod]
    public void RequestShape_RecordsRoleTransitionWithoutExposingBodies()
    {
        ChatMessage[] messages = [new(ChatRole.User, "PRIVATE USER BODY"),
            ChatMessage.ContextSummary("PRIVATE SUMMARY BODY"),
            new(ChatRole.Assistant, null, ReasoningContent: "PRIVATE REASONING BODY",
                ContinuationState: new("responses", ["{\"type\":\"reasoning\"}"]))];
        var json = JsonSerializer.Serialize(CompactionDiagnosticJournal.DescribeRequest(messages));
        Assert.IsFalse(json.Contains("PRIVATE"));
        using var document = JsonDocument.Parse(json);
        var checkpoint = document.RootElement[1];
        Assert.AreEqual("Assistant", checkpoint.GetProperty("role").GetString());
        Assert.AreEqual("User", checkpoint.GetProperty("providerRole").GetString());
        Assert.AreEqual(1, document.RootElement[2].GetProperty("continuationItems").GetInt32());
        Assert.AreEqual(64, checkpoint.GetProperty("identity").GetString()!.Length);
    }

    [TestMethod]
    public async Task SourceAndAttemptSurviveRestart_WithSecretsRemovedAndStableHashes()
    {
        var root = TestRoot();
        var journal = Create(root);
        var name = await journal.BeginAsync("../../unsafe-compaction", new { traceId = "trace", generation = 3 },
            [new ChatMessage(ChatRole.User, "constraint PRIVATE_VAULT_VALUE"),
             new ChatMessage(ChatRole.Tool, "api_key=unregistered-value"),
             new ChatMessage(ChatRole.User, "https://example.test/path?auth=private")], CancellationToken.None);
        Assert.IsNotNull(name);
        Assert.IsTrue(await journal.AppendAsync(name, "attempt", new
        { call = 1, finishReason = "length", completionTokens = 4005, content = "unfinished summary", apiKey = "other-secret" }, CancellationToken.None));
        var lines = await File.ReadAllLinesAsync(Path.Combine(root, "logs", "diagnostics", "compaction", name));
        Assert.AreEqual(2, lines.Length);
        var all = string.Join("", lines);
        foreach (var secret in new[] { "PRIVATE_VAULT_VALUE", "unregistered-value", "auth=private", "other-secret" })
            Assert.IsFalse(all.Contains(secret), secret);
        using var attempt = JsonDocument.Parse(lines[1]);
        Assert.AreEqual(4005, attempt.RootElement.GetProperty("detail").GetProperty("completionTokens").GetInt32());
        StringAssert.Contains(all, "identity");
        StringAssert.Contains(all, "unfinished summary");
        // Fresh writer can append after restart without rewriting the preserved plan.
        Assert.IsTrue(await Create(root).AppendAsync(name, "outcome", new { historyPreserved = true }, CancellationToken.None));
        Assert.AreEqual(3, File.ReadAllLines(Path.Combine(root, "logs", "diagnostics", "compaction", name)).Length);
    }

    [TestMethod]
    public async Task OversizedCaptureIsExplicit_AndRetentionIsBounded()
    {
        var root = TestRoot();
        var journal = Create(root);
        var name = await journal.BeginAsync("case", new { }, [], CancellationToken.None);
        Assert.IsFalse(await journal.AppendAsync(name, "attempt", new { content = new string('x', (int)CompactionDiagnosticJournal.MaxCaseBytes) }, CancellationToken.None));
        var path = Path.Combine(root, "logs", "diagnostics", "compaction", name!);
        Assert.IsTrue(new FileInfo(path).Length < CompactionDiagnosticJournal.MaxCaseBytes);
        StringAssert.Contains(await File.ReadAllTextAsync(path), "capture_limit");
        for (var i = 0; i < CompactionDiagnosticJournal.MaxCases + 2; i++)
            Assert.IsNotNull(await journal.BeginAsync("case-" + i, new { }, [], CancellationToken.None));
        Assert.AreEqual(CompactionDiagnosticJournal.MaxCases, Directory.GetFiles(Path.GetDirectoryName(path)!).Length);
    }

    [TestMethod]
    public async Task WriteOrRedactionFailure_DoesNotEscapeOrWriteRawContent()
    {
        var root = TestRoot();
        var vault = new Mock<IKeyVaultService>();
        vault.Setup(v => v.StripAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("unavailable"));
        var journal = new CompactionDiagnosticJournal(new PuddingDataPaths { DataRoot = root }, vault.Object,
            NullLogger<CompactionDiagnosticJournal>.Instance);
        Assert.IsNull(await journal.BeginAsync("case", new { }, [new ChatMessage(ChatRole.User, "SECRET")], CancellationToken.None));
        Assert.IsFalse(Directory.Exists(Path.Combine(root, "logs")));
        var file = Path.Combine(root, "blocked");
        await File.WriteAllTextAsync(file, "existing");
        Assert.IsNull(await Create(file).BeginAsync("case", new { }, [], CancellationToken.None));
    }

    private static string TestRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "pudding-compaction-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }
    private static CompactionDiagnosticJournal Create(string root)
    {
        var vault = new Mock<IKeyVaultService>();
        vault.Setup(v => v.StripAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string text, CancellationToken _) => text.Replace("PRIVATE_VAULT_VALUE", "{{vault:known}}"));
        return new(new PuddingDataPaths { DataRoot = root }, vault.Object, NullLogger<CompactionDiagnosticJournal>.Instance);
    }
}
