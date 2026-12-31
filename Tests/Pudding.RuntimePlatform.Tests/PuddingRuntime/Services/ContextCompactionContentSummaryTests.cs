using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingMemoryEngine.Data;
using PuddingMemoryEngine.Entities;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingRuntime.Services;
using PuddingRuntime.Services.Diagnostics;

namespace PuddingRuntimeTests.Services;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class ContextCompactionContentSummaryTests
{
    [TestMethod]
    public void PreparedCandidateStatusKeepsStartTimeAndCannotBeClearedByOlderWorker()
    {
        var factory = new Moq.Mock<IDbContextFactory<MemoryDbContext>>();
        var generator = new Moq.Mock<IContextCompactionSummaryGenerator>();
        var service = new ContextCompactionService(new ConversationMemoryFactory(factory.Object), generator.Object, NullLogger<ContextCompactionService>.Instance);
        Assert.IsTrue(service.TryBeginPreparedCompaction("s", "one", true));
        Assert.IsFalse(service.TryBeginPreparedCompaction("s", "two", true));
        service.ReportPreparedProgress("s", "one", 12, 25, false);
        var started = service.GetActiveCompaction("s")!.StartedAt;
        service.UpdatePreparedCompaction("s", "one", "waiting", false);
        Assert.AreEqual(started, service.GetActiveCompaction("s")!.StartedAt);
        Assert.AreEqual("waiting", service.GetActiveCompaction("s")!.Stage);
        Assert.IsFalse(service.GetActiveCompaction("s")!.Background);
        Assert.AreEqual(12, service.GetActiveCompaction("s")!.CompletedParts);
        Assert.AreEqual(25, service.GetActiveCompaction("s")!.TotalParts);
        service.EndPreparedCompaction("s", "one");
        Assert.IsTrue(service.TryBeginPreparedCompaction("s", "two", true));
        service.UpdatePreparedCompaction("s", "two", "prepared", true);
        service.ReportPreparedProgress("s", "one", 25, 25, true);
        service.UpdatePreparedCompaction("s", "one", "waiting", false);
        Assert.AreEqual("prepared", service.GetActiveCompaction("s")!.Stage);
        Assert.AreEqual(0, service.GetActiveCompaction("s")!.CompletedParts);
        service.EndPreparedCompaction("s", "one");
        Assert.AreEqual("two", service.GetActiveCompaction("s")!.CompactionId);
        service.EndPreparedCompaction("s", "two");
        Assert.IsNull(service.GetActiveCompaction("s"));
    }

    [TestMethod]
    public async Task RunningSnapshot_OnlyAdmittedWork_AndCancellationClearsIdentity()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var events = new List<string>();
        var emitter = new Moq.Mock<ISessionCompactionEventEmitter>();
        emitter.Setup(e => e.EmitAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<string>(),
            Moq.It.IsAny<string>(), Moq.It.IsAny<object>(), Moq.It.IsAny<string?>(), Moq.It.IsAny<CancellationToken>()))
            .Callback<string, string, string, object, string?, CancellationToken>((_, _, type, _, _, _) => events.Add(type))
            .Returns(Task.CompletedTask);
        ContextCompactionService? service = null;
        var generator = new Moq.Mock<IContextCompactionSummaryGenerator>();
        generator.Setup(g => g.GenerateSummaryAsync(Moq.It.IsAny<ContextCompactionSummaryRequest>(), Moq.It.IsAny<CancellationToken>()))
            .Returns((ContextCompactionSummaryRequest _, CancellationToken _) =>
            {
                Assert.AreEqual("admitted-1", service!.GetActiveCompaction("session-1")!.CompactionId);
                Assert.IsTrue(service.IsCompactionRunning("session-1"));
                Assert.AreEqual(1, events.Count(e => e == "context.compaction.started"));
                throw new OperationCanceledException("synthetic cancellation");
            });
        service = new ContextCompactionService(new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            generator.Object, NullLogger<ContextCompactionService>.Instance, compactionEventEmitter: emitter.Object);
        var request = new ContextCompactionRequest("workspace-1", "session-1", "agent-1",
            ContextCompactionMode.Manual, ContextCompactionLevel.Full, "test", CompactionId: "admitted-1");
        var skipped = await service.CompactAsync(request);
        Assert.AreEqual(ContextCompactionOutcome.SkippedNoCandidate, skipped.Outcome);
        Assert.IsNull(service.GetActiveCompaction("session-1"));
        Assert.IsFalse(events.Contains("context.compaction.started"));
        await SeedMessagesAsync(db, "session-1", messageCount: 10);
        await Assert.ThrowsAsync<OperationCanceledException>(() => service.CompactAsync(request));
        Assert.IsNull(service.GetActiveCompaction("session-1"));
        Assert.IsFalse(service.IsCompactionRunning("session-1"));
    }

    [TestMethod]
    public async Task FullCompactAsync_WritesAgentContentSummary_WhenAgentIdIsPresent()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-1", messageCount: 10);

        using var temp = new TempDataRoot();
        var journal = new CompactionDiagnosticJournal(temp.Paths, NoOpKeyVaultService.Instance,
            NullLogger<CompactionDiagnosticJournal>.Instance);
        var contentSummary = new AgentContentSummaryService(temp.Paths, new ThrowingTextProcessingService());
        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            new FixedSummaryGenerator("## 用户目标\n保留早期关键决策。"),
            NullLogger<ContextCompactionService>.Instance,
            contentSummary, dataPaths: temp.Paths, journal: journal);

        var result = await service.CompactAsync(new ContextCompactionRequest(
            WorkspaceId: "workspace-1",
            SessionId: "session-1",
            AgentId: "agent-1",
            Mode: ContextCompactionMode.Manual,
            Level: ContextCompactionLevel.Full,
            Reason: "manual slash command"));

        Assert.AreEqual(4, result.CompactedMessageCount);
        await journal.FirstInputAsync("workspace-1", "session-1", "first", "model",
            [ChatMessage.ContextSummary(result.SummaryMarkdown), new(ChatRole.User, "continue")], []);
        var path = Directory.GetFiles(Path.Combine(temp.Paths.DiagnosticsLogsRoot, "compaction-snapshots"), "*.jsonl").Single();
        var records = File.ReadLines(path).Select(line => System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(line)).ToArray();
        CollectionAssert.AreEqual(new[] { "started", "summary_input", "generated", "outcome", "first_input" },
            records.Select(e => e.GetProperty("kind").GetString()).ToArray());
        Assert.AreEqual(result.SummaryMarkdown, records[3].GetProperty("detail").GetProperty("summaryMarkdown").GetString());
        Assert.AreEqual(result.SummaryMessageId, records[3].GetProperty("detail").GetProperty("summaryMessageId").GetString());
        StringAssert.Contains(result.SummaryMarkdown, "保留早期关键决策");
        Assert.IsNotNull(result.Diagnostics);
        Assert.IsTrue(Guid.TryParse(result.Diagnostics.CompactionId, out _));
        StringAssert.Contains(result.SummaryMarkdown, CompactionEvidenceLocator.Build("session-1", result.Diagnostics.CompactionId));
        var evidence = await new CompactionEvidenceReader(new TestMemoryDbContextFactory(options)).ReadSourcesAsync(
            new CompactionEvidenceQuery("workspace-1", "session-1", result.Diagnostics.CompactionId, "agent-1"));
        Assert.AreEqual("ok", evidence.Status);
        Assert.AreEqual(result.CompactedMessageCount, evidence.TotalSources);
        Assert.IsTrue(evidence.Sources.All(s => s.Availability != "missing"));
        Assert.AreEqual("session-1", result.Diagnostics.PreviousSessionId);
        Assert.AreEqual("msg-10", result.Diagnostics.PreviousLastMessageId);
        Assert.AreEqual(10, result.Diagnostics.ActiveMessageCountBefore);
        Assert.AreEqual(4, result.Diagnostics.CompactedMessageCount);
        Assert.AreEqual(result.SummaryMessageId, result.Diagnostics.SummaryMessageId);
        Assert.IsTrue(result.Diagnostics.SummaryCharacterCount > 0);
        Assert.IsTrue(result.Diagnostics.SummaryEstimatedTokens > 0);
        Assert.IsTrue(result.Diagnostics.DurationMs >= 0);
        Assert.IsFalse(string.IsNullOrWhiteSpace(result.Diagnostics.CompletedAtUtc));
        var contentPath = temp.Paths.AgentInstanceContentSummaryFile("agent-1");
        Assert.IsTrue(File.Exists(contentPath));
        StringAssert.Contains(await File.ReadAllTextAsync(contentPath), "保留早期关键决策");
        var metadata = await contentSummary.ReadMetadataAsync("agent-1");
        Assert.IsNotNull(metadata);
        Assert.AreEqual("session-1", metadata.LastSessionId);
    }

    [TestMethod]
    public async Task FullCompactAsync_AppendsKeyFactsSection_ToSummary()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-1", messageCount: 10);

        using var temp = new TempDataRoot();
        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            new FixedSummaryGenerator("用户目标：保留早期关键决策。"),
            NullLogger<ContextCompactionService>.Instance,
            new AgentContentSummaryService(temp.Paths, new ThrowingTextProcessingService()));

        var result = await service.CompactAsync(new ContextCompactionRequest(
            WorkspaceId: "workspace-1",
            SessionId: "session-1",
            AgentId: "agent-1",
            Mode: ContextCompactionMode.Manual,
            Level: ContextCompactionLevel.Full,
            Reason: "manual slash command",
            PreCompactionFacts:
            [
                "项目路径：E:/github/AgentNetworkPlan/PuddingAgent",
                "用户偏好：每个原子任务 commit 后立即 push",
            ]));

        StringAssert.Contains(result.SummaryMarkdown, "## 关键事实（自动提取，须长期保留）");
        StringAssert.Contains(result.SummaryMarkdown, "- 项目路径：E:/github/AgentNetworkPlan/PuddingAgent");
        StringAssert.Contains(result.SummaryMarkdown, "- 用户偏好：每个原子任务 commit 后立即 push");
        StringAssert.StartsWith(result.SummaryMarkdown, "用户目标：保留早期关键决策。");
    }

    [TestMethod]
    public async Task FullCompactAsync_MergesPreCompactionFacts_IntoMemoryNotes()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-1", messageCount: 10);

        using var temp = new TempDataRoot();
        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            new FixedSummaryGenerator("用户目标：保留早期关键决策。"),
            NullLogger<ContextCompactionService>.Instance,
            new AgentContentSummaryService(temp.Paths, new ThrowingTextProcessingService()));

        var result = await service.CompactAsync(new ContextCompactionRequest(
            WorkspaceId: "workspace-1",
            SessionId: "session-1",
            AgentId: "agent-1",
            Mode: ContextCompactionMode.Manual,
            Level: ContextCompactionLevel.Full,
            Reason: "manual slash command",
            PreCompactionFacts:
            [
                "项目路径：E:/github/AgentNetworkPlan/PuddingAgent",
                "用户偏好：每个原子任务 commit 后立即 push",
            ]));

        Assert.IsNotNull(result.MemoryNotes);
        Assert.IsTrue(result.MemoryNotes!.Count >= 2);
        Assert.AreEqual("项目路径：E:/github/AgentNetworkPlan/PuddingAgent", result.MemoryNotes[0]);
        Assert.AreEqual("用户偏好：每个原子任务 commit 后立即 push", result.MemoryNotes[1]);
    }

    [TestMethod]
    public async Task FullCompactAsync_PublishesSessionCompressedHook()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-hook", messageCount: 10);

        var hookPublisher = new RecordingHookPublisher();
        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            new FixedSummaryGenerator("## 摘要\nHook 系统需要知道压缩完成。"),
            NullLogger<ContextCompactionService>.Instance,
            hookPublisher: hookPublisher);

        var result = await service.CompactAsync(new ContextCompactionRequest(
            WorkspaceId: "workspace-1",
            SessionId: "session-hook",
            AgentId: "agent-1",
            Mode: ContextCompactionMode.Auto,
            Level: ContextCompactionLevel.Full,
            Reason: "auto threshold",
            CompactionId: "cmp-hook-1",
            AgentTemplateId: "template-1"));

        Assert.AreEqual(4, result.CompactedMessageCount);
        Assert.AreEqual(1, hookPublisher.Published.Count);

        var published = hookPublisher.Published.Single();
        Assert.AreEqual(HookEventNames.SessionCompressed, published.Name);
        var payload = Assert.IsInstanceOfType<SessionCompressedHookPayload>(published.Payload);
        Assert.AreEqual("workspace-1", payload.WorkspaceId);
        Assert.AreEqual("session-hook", payload.OriginalSessionId);
        Assert.AreEqual("agent-1", payload.AgentId);
        Assert.AreEqual("template-1", payload.AgentTemplateId);
        Assert.AreEqual("cmp-hook-1", payload.CompactionId);
        Assert.AreEqual("Auto", payload.Mode);
        Assert.AreEqual("Full", payload.Level);
        Assert.AreEqual("auto threshold", payload.Reason);
        Assert.AreEqual(10, payload.OriginalMessageCount);
        Assert.AreEqual(4, payload.DroppedMessageCount);
        Assert.IsFalse(string.IsNullOrWhiteSpace(payload.SummaryPreview));
        Assert.AreEqual("workspace-1", published.Options?.WorkspaceId);
        Assert.AreEqual("session-hook", published.Options?.SessionId);
        Assert.AreEqual("agent-1", published.Options?.AgentId);
        Assert.AreEqual("context_compaction", published.Options?.SourceId);
        Assert.AreEqual("context_compaction:cmp-hook-1", published.Options?.IdempotencyKey);
    }

    [TestMethod]
    public async Task FullCompactAsync_ReturnsNoOp_WhenNoMessagesAreEligibleForCompaction()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-small", messageCount: 4);

        using var temp = new TempDataRoot();
        var contentSummary = new AgentContentSummaryService(temp.Paths, new ThrowingTextProcessingService());
        var generator = new RecordingSummaryGenerator("## 当前会话摘要\n当前会话正在排查手动压缩没有写入 content.md 的问题。");
        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            generator,
            NullLogger<ContextCompactionService>.Instance,
            contentSummary);

        var result = await service.CompactAsync(new ContextCompactionRequest(
            WorkspaceId: "workspace-1",
            SessionId: "session-small",
            AgentId: "agent-1",
            Mode: ContextCompactionMode.Manual,
            Level: ContextCompactionLevel.Full,
            Reason: "manual slash command"));

        Assert.AreEqual(0, result.CompactedMessageCount);
        Assert.IsTrue(string.IsNullOrWhiteSpace(result.SummaryMessageId));
        Assert.IsTrue(string.IsNullOrWhiteSpace(result.SummaryMarkdown));
        Assert.AreEqual(0, generator.Invocations.Count);
        Assert.IsNotNull(result.Diagnostics);
        Assert.AreEqual(0, result.Diagnostics.CompactedMessageCount);
        Assert.AreEqual(4, result.Diagnostics.KeptRecentMessageCount);
        Assert.AreEqual(0, result.Diagnostics.SummaryInputMessageCount);
        Assert.AreEqual(0, result.Diagnostics.SummaryCharacterCount);
        Assert.AreEqual(0, result.Diagnostics.SummaryEstimatedTokens);

        await using var verifyDb = new MemoryDbContext(options);
        Assert.AreEqual(0, await verifyDb.Messages.CountAsync(m =>
            m.SessionId == "session-small" && m.ContentType == "compact_summary"));
        Assert.AreEqual(0, await verifyDb.Messages.CountAsync(m =>
            m.SessionId == "session-small" && m.CompactedBy != null));

        var contentPath = temp.Paths.AgentInstanceContentSummaryFile("agent-1");
        Assert.IsFalse(File.Exists(contentPath));
        var metadata = await contentSummary.ReadMetadataAsync("agent-1");
        Assert.IsNull(metadata);
    }

    [TestMethod]
    public async Task FullCompactAsync_ImportsOnlyCurrentSessionTranscript_WhenMemoryDbIsEmpty()
    {
        await using var memoryConnection = new SqliteConnection("Data Source=:memory:");
        await memoryConnection.OpenAsync();
        var memoryOptions = CreateOptions(memoryConnection);
        await using (var memoryDb = new MemoryDbContext(memoryOptions))
        {
            await memoryDb.Database.EnsureCreatedAsync();
        }

        await using var platformConnection = new SqliteConnection("Data Source=:memory:");
        await platformConnection.OpenAsync();
        var platformOptions = CreatePlatformOptions(platformConnection);
        await using (var platformDb = new PlatformDbContext(platformOptions))
        {
            await platformDb.Database.EnsureCreatedAsync();
            SeedTranscript(platformDb, "session-from-chat", "agent-1", messageCount: 10);
            SeedTranscript(platformDb, "other-session", "agent-1", messageCount: 3);
            await platformDb.SaveChangesAsync();
        }

        using var temp = new TempDataRoot();
        var contentSummary = new AgentContentSummaryService(temp.Paths, new ThrowingTextProcessingService());
        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(memoryOptions)),
            new FixedSummaryGenerator("## 用户目标\n只压缩当前 session 窗口。"),
            NullLogger<ContextCompactionService>.Instance,
            contentSummary,
            messageStore: new ChatMessageRepository(new TestPlatformDbContextFactory(platformOptions)));

        var result = await service.CompactAsync(new ContextCompactionRequest(
            WorkspaceId: "workspace-1",
            SessionId: "session-from-chat",
            AgentId: "agent-1",
            Mode: ContextCompactionMode.Manual,
            Level: ContextCompactionLevel.Full,
            Reason: "manual slash command"));

        Assert.AreEqual(4, result.CompactedMessageCount);
        var contentPath = temp.Paths.AgentInstanceContentSummaryFile("agent-1");
        Assert.IsTrue(File.Exists(contentPath));
        StringAssert.Contains(await File.ReadAllTextAsync(contentPath), "只压缩当前 session 窗口。");

        await using var verifyDb = new MemoryDbContext(memoryOptions);
        Assert.AreEqual(11, await verifyDb.Messages.CountAsync(m => m.SessionId == "session-from-chat"));
        Assert.AreEqual(0, await verifyDb.Messages.CountAsync(m => m.SessionId == "other-session"));
        Assert.AreEqual(1, await verifyDb.Messages.CountAsync(m =>
            m.SessionId == "session-from-chat" && m.ContentType == "compact_summary"));
        Assert.AreEqual(4, await verifyDb.Messages.CountAsync(m =>
            m.SessionId == "session-from-chat" && m.CompactedBy != null));
    }

    [TestMethod]
    public async Task FullCompactAsync_IncrementallyImportsTranscript_WhenMemoryDbAlreadyHasActiveMessages()
    {
        await using var memoryConnection = new SqliteConnection("Data Source=:memory:");
        await memoryConnection.OpenAsync();
        var memoryOptions = CreateOptions(memoryConnection);
        await using (var memoryDb = new MemoryDbContext(memoryOptions))
        {
            await memoryDb.Database.EnsureCreatedAsync();
        }

        await using var platformConnection = new SqliteConnection("Data Source=:memory:");
        await platformConnection.OpenAsync();
        var platformOptions = CreatePlatformOptions(platformConnection);
        await using (var platformDb = new PlatformDbContext(platformOptions))
        {
            await platformDb.Database.EnsureCreatedAsync();
            SeedTranscript(platformDb, "session-incremental", "agent-1", messageCount: 270);
            await platformDb.SaveChangesAsync();
        }

        var generator = new RecordingSummaryGenerator("## 摘要\nincremental import");
        var messageStore = new TrackingCompactionChatMessageStore(
            new ChatMessageRepository(new TestPlatformDbContextFactory(platformOptions)));
        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(memoryOptions)),
            generator,
            NullLogger<ContextCompactionService>.Instance,
            messageStore: messageStore);
        var request = new ContextCompactionRequest(
            WorkspaceId: "workspace-1",
            SessionId: "session-incremental",
            AgentId: "agent-1",
            Mode: ContextCompactionMode.Manual,
            Level: ContextCompactionLevel.Full,
            Reason: "manual slash command");

        var firstResult = await service.CompactAsync(request);
        Assert.IsTrue(firstResult.CompactedMessageCount > 0);
        CollectionAssert.AreEqual(
            new[]
            {
                new TranscriptPageRequest(0, 256),
                new TranscriptPageRequest(256, 256),
            },
            messageStore.PageRequests.ToArray());

        await using (var platformDb = new PlatformDbContext(platformOptions))
        {
            SeedTranscript(platformDb, "session-incremental", "agent-1", messageCount: 8, startAt: 271);
            await platformDb.SaveChangesAsync();
        }

        // Simulate a later compaction attempt without inheriting the first service instance's cooldown.
        var laterService = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(memoryOptions)),
            generator,
            NullLogger<ContextCompactionService>.Instance,
            messageStore: messageStore);
        var secondResult = await laterService.CompactAsync(request);

        Assert.IsTrue(secondResult.CompactedMessageCount > 0);
        CollectionAssert.AreEqual(
            new[]
            {
                new TranscriptPageRequest(0, 256),
                new TranscriptPageRequest(256, 256),
                new TranscriptPageRequest(270, 256),
            },
            messageStore.PageRequests.ToArray());
        await using var verifyDb = new MemoryDbContext(memoryOptions);
        Assert.AreEqual(278, await verifyDb.Messages.CountAsync(m =>
            m.SessionId == "session-incremental" && m.Source == "chat_transcript"));
        Assert.AreEqual(1, await verifyDb.Messages.CountAsync(m =>
            m.SessionId == "session-incremental" && m.Content == "session-incremental message 278"));
    }

    [TestMethod]
    public async Task FullCompactAsync_ReturnsNoOp_WhenOnlyPreviousSummaryWouldBeCompacted()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-summary-only", messageCount: 6);
        db.Messages.Add(new MessageEntity
        {
            MessageId = "previous-summary",
            SessionId = "session-summary-only",
            Sequence = 0,
            Role = "system",
            ContentType = "compact_summary",
            Content = "previous compact summary",
            Source = "context_compaction",
            CreatedAt = 0,
        });
        await db.SaveChangesAsync();

        var generator = new RecordingSummaryGenerator("must not be generated");
        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            generator,
            NullLogger<ContextCompactionService>.Instance);

        var result = await service.CompactAsync(new ContextCompactionRequest(
            WorkspaceId: "workspace-1",
            SessionId: "session-summary-only",
            AgentId: "agent-1",
            Mode: ContextCompactionMode.Auto,
            Level: ContextCompactionLevel.Full,
            Reason: "automatic threshold"));

        Assert.AreEqual(0, result.CompactedMessageCount);
        Assert.IsTrue(string.IsNullOrWhiteSpace(result.SummaryMessageId));
        Assert.AreEqual(0, generator.Invocations.Count);
        Assert.IsNotNull(result.Diagnostics);
        Assert.AreEqual(0, result.Diagnostics.CompactedMessageCount);
        await using var verifyDb = new MemoryDbContext(options);
        Assert.AreEqual(1, await verifyDb.Messages.CountAsync(m =>
            m.SessionId == "session-summary-only" && m.ContentType == "compact_summary"));
    }

    [TestMethod]
    public async Task FullCompactAsync_ReturnsNoOp_WhenOnlyOversizedPreviousSummaryRemains()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        const string sessionId = "session-oversized-summary-only";
        var oversizedSummary = new string('s', 20_000);

        await using (var db = new MemoryDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            db.Sessions.Add(new SessionEntity
            {
                SessionId = sessionId,
                WorkspaceId = "workspace-1",
                AgentId = "agent-1",
                Status = "active",
                CreatedAt = 1,
                LastActivityAt = 1,
                MessageCount = 1,
            });
            db.Messages.Add(new MessageEntity
            {
                MessageId = "oversized-previous-summary",
                SessionId = sessionId,
                Sequence = 1,
                Role = "system",
                ContentType = "compact_summary",
                Content = oversizedSummary,
                Source = "context_compaction",
                CreatedAt = 1,
            });
            await db.SaveChangesAsync();
        }

        var generator = new RecordingSummaryGenerator("must not be generated");
        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            generator,
            NullLogger<ContextCompactionService>.Instance);

        var result = await service.CompactAsync(new ContextCompactionRequest(
            WorkspaceId: "workspace-1",
            SessionId: sessionId,
            AgentId: "agent-1",
            Mode: ContextCompactionMode.Manual,
            Level: ContextCompactionLevel.Full,
            Reason: "manual slash command"));

        Assert.AreEqual(0, result.CompactedMessageCount);
        Assert.IsTrue(string.IsNullOrWhiteSpace(result.SummaryMessageId));
        Assert.AreEqual(0, generator.Invocations.Count);
        Assert.IsNotNull(result.Diagnostics);
        Assert.AreEqual(0, result.Diagnostics.CompactedMessageCount);

        await using var verifyDb = new MemoryDbContext(options);
        var storedSummary = await verifyDb.Messages.SingleAsync(m => m.SessionId == sessionId);
        Assert.AreEqual(oversizedSummary, storedSummary.Content);
        Assert.IsNull(storedSummary.CompactedBy);
        Assert.AreEqual(0, await verifyDb.CompactionCoverageManifests.CountAsync());
    }

    [TestMethod]
    public async Task GetHealthAsync_UsesCanonicalTranscript_WhenRuntimeUsageIsUnavailable()
    {
        await using var memoryConnection = new SqliteConnection("Data Source=:memory:");
        await memoryConnection.OpenAsync();
        var memoryOptions = CreateOptions(memoryConnection);
        await using (var memoryDb = new MemoryDbContext(memoryOptions))
        {
            await memoryDb.Database.EnsureCreatedAsync();
        }

        await using var platformConnection = new SqliteConnection("Data Source=:memory:");
        await platformConnection.OpenAsync();
        var platformOptions = CreatePlatformOptions(platformConnection);
        await using (var platformDb = new PlatformDbContext(platformOptions))
        {
            await platformDb.Database.EnsureCreatedAsync();
            SeedTranscript(platformDb, "session-health", "agent-1", messageCount: 8);
            await platformDb.SaveChangesAsync();
        }

        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(memoryOptions)),
            new FixedSummaryGenerator("unused"),
            NullLogger<ContextCompactionService>.Instance,
            messageStore: new ChatMessageRepository(new TestPlatformDbContextFactory(platformOptions)));

        var health = await service.GetHealthAsync(
            "session-health",
            contextWindowTokens: 100_000,
            maxOutputTokens: 4_096);

        Assert.IsTrue(health.UsedTokens > 0);
        Assert.AreEqual(8, health.MessageCount);
        Assert.AreEqual("canonical_chat_transcript", health.UsageSource);
        Assert.AreEqual("estimated", health.UsageConfidence);
    }

    [TestMethod]
    public async Task FullCompactAsync_MapsEveryMessageBeforeMarkingItCompacted()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-max", messageCount: 100);

        var generator = new RecordingSummaryGenerator("## 摘要\nmax window");
        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            generator,
            NullLogger<ContextCompactionService>.Instance);

        var result = await service.CompactAsync(new ContextCompactionRequest(
            WorkspaceId: "workspace-1",
            SessionId: "session-max",
            AgentId: "agent-1",
            Mode: ContextCompactionMode.Manual,
            Level: ContextCompactionLevel.Full,
            Reason: "manual slash command"));

        Assert.AreEqual(94, result.CompactedMessageCount);
        Assert.AreEqual(3, generator.Invocations.Count, "94 messages require two map calls and one reduce call.");
        var mapSequences = generator.Invocations
            .Take(2)
            .SelectMany(messages => messages)
            .Select(message => message.Sequence)
            .OrderBy(sequence => sequence)
            .ToList();
        CollectionAssert.AreEqual(Enumerable.Range(1, 94).Select(i => (long)i).ToList(), mapSequences);

        await using var verifyDb = new MemoryDbContext(options);
        var summary = await verifyDb.Messages.SingleAsync(message =>
            message.SessionId == "session-max" && message.ContentType == "compact_summary");
        StringAssert.Contains(summary.Metadata!, "\"coverageComplete\":true");
        StringAssert.Contains(summary.Metadata!, "\"coverageMessageCount\":94");
        StringAssert.Contains(summary.Metadata!, "\"summaryMapChunkCount\":2");
    }

    [TestMethod]
    public async Task FullCompactAsync_LoadsPastDatabasePageAndMapsEveryCompactedMessage()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-over-page", messageCount: 600);

        var generator = new RecordingSummaryGenerator("## 摘要\nall pages");
        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            generator,
            NullLogger<ContextCompactionService>.Instance);

        var result = await service.CompactAsync(new ContextCompactionRequest(
            WorkspaceId: "workspace-1",
            SessionId: "session-over-page",
            AgentId: "agent-1",
            Mode: ContextCompactionMode.Manual,
            Level: ContextCompactionLevel.Full,
            Reason: "manual slash command"));

        Assert.AreEqual(594, result.CompactedMessageCount);
        Assert.AreEqual(9, generator.Invocations.Count, "594 messages require eight map calls and one reduce call.");
        var mapSequences = generator.Invocations
            .Take(8)
            .SelectMany(messages => messages)
            .Select(message => message.Sequence)
            .OrderBy(sequence => sequence)
            .ToList();
        CollectionAssert.AreEqual(Enumerable.Range(1, 594).Select(i => (long)i).ToList(), mapSequences);

        await using var verifyDb = new MemoryDbContext(options);
        Assert.AreEqual(594, await verifyDb.Messages.CountAsync(message =>
            message.SessionId == "session-over-page" && message.CompactedBy != null));
    }

    [TestMethod]
    public async Task FullCompactAsync_BackfillsEarlierWindow_WhenSummaryInputIsBelowMin()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-min", messageCount: 30);
        db.Messages.Add(new MessageEntity
        {
            MessageId = "previous-summary",
            SessionId = "session-min",
            Sequence = 31,
            Role = "system",
            ContentType = "compact_summary",
            Content = "previous compact summary",
            Source = "context_compaction",
            CreatedAt = 31,
        });
        await db.SaveChangesAsync();

        var previouslyCompacted = await db.Messages
            .Where(m => m.SessionId == "session-min" && m.Sequence <= 20)
            .ToListAsync();
        foreach (var message in previouslyCompacted)
            message.CompactedBy = "previous-summary";
        await db.SaveChangesAsync();

        var generator = new RecordingSummaryGenerator("## 摘要\nmin window");
        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            generator,
            NullLogger<ContextCompactionService>.Instance);

        var result = await service.CompactAsync(new ContextCompactionRequest(
            WorkspaceId: "workspace-1",
            SessionId: "session-min",
            AgentId: "agent-1",
            Mode: ContextCompactionMode.Manual,
            Level: ContextCompactionLevel.Full,
            Reason: "manual slash command"));

        // 滚动摘要链：旧代 compact_summary（Sequence 31）进入候选后，候选数 10→11，
        // 压缩对象相应 21-24 变为 21-25（旧摘要 Sequence 最高，落在 keep-6 保留窗口内不被吸收）；
        // 已被上一代摘要覆盖的 Sequence 1-20 不得作为原文回流；本轮只摘要新 active 原文 21-25。
        Assert.AreEqual(5, result.CompactedMessageCount);
        Assert.AreEqual(5, generator.LastMessages.Count);
        Assert.AreEqual(21, generator.LastMessages[0].Sequence);
        Assert.AreEqual(25, generator.LastMessages[^1].Sequence);
        Assert.IsFalse(result.SummaryMarkdown.Contains("不足 MIN=20", StringComparison.Ordinal));

        await using var verifyDb = new MemoryDbContext(options);
        var previousSummaryRow = await verifyDb.Messages.SingleAsync(m => m.MessageId == "previous-summary");
        Assert.IsNull(previousSummaryRow.CompactedBy,
            "A summary inside the keep-recent window must stay active (absorption happens only when it falls out).");
    }

    private static async Task SeedMessagesAsync(MemoryDbContext db, string sessionId, int messageCount)
    {
        db.Sessions.Add(new SessionEntity
        {
            SessionId = sessionId,
            WorkspaceId = "workspace-1",
            AgentId = "agent-1",
            Status = "Active",
            CreatedAt = 1,
            LastActivityAt = 1,
        });

        for (var i = 1; i <= messageCount; i++)
        {
            db.Messages.Add(new MessageEntity
            {
                MessageId = $"msg-{i}",
                SessionId = sessionId,
                Sequence = i,
                Role = i % 2 == 0 ? "agent" : "user",
                ContentType = "text",
                Content = $"message {i}",
                CreatedAt = i,
            });
        }

        await db.SaveChangesAsync();
    }

    private static void SeedTranscript(
        PlatformDbContext db,
        string sessionId,
        string agentId,
        int messageCount,
        int startAt = 1)
    {
        for (var i = startAt; i < startAt + messageCount; i++)
        {
            db.ChatMessages.Add(new ChatMessageEntity
            {
                MessageId = $"{sessionId}-message-{i}",
                SessionId = sessionId,
                WorkspaceId = "workspace-1",
                AgentInstanceId = agentId,
                AgentTemplateId = "template-1",
                Role = i % 2 == 0 ? "agent" : "user",
                Content = $"{sessionId} message {i}",
                CreatedAt = i,
            });
        }
    }

    private static DbContextOptions<MemoryDbContext> CreateOptions(SqliteConnection connection) =>
        new DbContextOptionsBuilder<MemoryDbContext>()
            .UseSqlite(connection)
            .Options;

    private static DbContextOptions<PlatformDbContext> CreatePlatformOptions(SqliteConnection connection) =>
        new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite(connection)
            .Options;

    private sealed class TestMemoryDbContextFactory(DbContextOptions<MemoryDbContext> options) : IDbContextFactory<MemoryDbContext>
    {
        public MemoryDbContext CreateDbContext() => new(options);

        public Task<MemoryDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    private sealed class TestPlatformDbContextFactory(DbContextOptions<PlatformDbContext> options) : IDbContextFactory<PlatformDbContext>
    {
        public PlatformDbContext CreateDbContext() => new(options);

        public Task<PlatformDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    private sealed record TranscriptPageRequest(long AfterId, int Limit);

    private sealed class TrackingCompactionChatMessageStore(ICompactionChatMessageStore inner)
        : ICompactionChatMessageStore
    {
        public List<TranscriptPageRequest> PageRequests { get; } = [];

        public Task<IReadOnlyList<ChatMessageRow>> GetForSessionAfterIdAsync(
            string sessionId,
            long afterId,
            int limit,
            CancellationToken ct = default)
        {
            PageRequests.Add(new TranscriptPageRequest(afterId, limit));
            return inner.GetForSessionAfterIdAsync(sessionId, afterId, limit, ct);
        }

        public Task<IReadOnlyList<ChatMessageRow>> GetRecentForSessionAsync(
            string sessionId,
            int limit,
            CancellationToken ct = default) =>
            inner.GetRecentForSessionAsync(sessionId, limit, ct);

        public Task<int> GetCountForSessionAsync(
            string sessionId,
            CancellationToken ct = default) =>
            inner.GetCountForSessionAsync(sessionId, ct);
    }

    private sealed class FixedSummaryGenerator(string summary) : IContextCompactionSummaryGenerator
    {
        public Task<string> GenerateSummaryAsync(
            ContextCompactionSummaryRequest request,
            CancellationToken ct = default) =>
            Task.FromResult(summary);
    }

    private sealed class RecordingSummaryGenerator(string summary) : IContextCompactionSummaryGenerator
    {
        public IReadOnlyList<ContextCompactionMessage> LastMessages => Invocations.LastOrDefault() ?? [];

        public ConcurrentQueue<IReadOnlyList<ContextCompactionMessage>> Invocations { get; } = new();

        public Task<string> GenerateSummaryAsync(
            ContextCompactionSummaryRequest request,
            CancellationToken ct = default)
        {
            Invocations.Enqueue(request.Messages.ToArray());
            return Task.FromResult(summary);
        }
    }

    private sealed class RecordingHookPublisher : IHookPublisher
    {
        public List<PublishedHook> Published { get; } = [];

        public Task<string> PublishAsync<TPayload>(
            HookEventName name,
            TPayload payload,
            HookPublishOptions? options = null,
            CancellationToken ct = default)
        {
            Published.Add(new PublishedHook(name, payload, options));
            return Task.FromResult(Guid.NewGuid().ToString("N"));
        }
    }

    private sealed record PublishedHook(HookEventName Name, object? Payload, HookPublishOptions? Options);

    private sealed class ThrowingTextProcessingService : ISubconsciousTextProcessingService
    {
        public Task<string> SummarizeDailyLogAsync(DailyLogSummaryRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<string> SummarizeCurrentSessionAsync(CurrentSessionSummaryRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<string> CompressConversationAsync(ConversationCompressionRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class TempDataRoot : IDisposable
    {
        public TempDataRoot()
        {
            Root = Path.Combine(Path.GetTempPath(), "pudding-context-compaction-tests", Guid.NewGuid().ToString("N"));
            Paths = PuddingDataPaths.FromRoot(Root);
        }

        public string Root { get; }
        public PuddingDataPaths Paths { get; }

        public void Dispose()
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
    }
}
