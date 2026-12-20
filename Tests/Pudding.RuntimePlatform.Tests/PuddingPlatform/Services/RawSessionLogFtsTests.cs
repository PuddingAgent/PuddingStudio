using Lucene.Net.Analysis.Standard;
using Lucene.Net.Util;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingFullTextIndex;
using PuddingFullTextIndex.Contracts;
using PuddingFullTextIndex.Infrastructure.Search;
using PuddingFullTextIndex.Infrastructure.Text;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;

namespace PuddingPlatformTests.Services;

public sealed partial class RawSessionLogServiceTests
{
    [TestMethod]
    public async Task Fts_FiltersWorkspaceSessionAndDayBeforeLimiting()
    {
        await using var db = await CreateScopeAsync();
        using var files = new FtsFiles();
        db.Db.ConversationCatalogs.AddRange(
            new ConversationCatalogEntity { ConversationId = "mine", WorkspaceId = "ws", AgentId = "agent" },
            new ConversationCatalogEntity { ConversationId = "foreign", WorkspaceId = "other", AgentId = "agent" });
        await db.Db.SaveChangesAsync();
        files.Write("2026-09-14", "mine", "needle current evidence");
        files.Write("2026-09-14", "foreign", string.Join('\n', Enumerable.Repeat("needle", 50)));
        files.Write("2026-09-13", "mine", "needle old day");
        var service = new RawSessionLogService(db.Factory, files.Engine, files.Paths);
        var result = await service.GrepFtsAsync(FtsRequest() with { Limit = 1, SessionId = "mine" });
        Assert.AreEqual("ok", result.Status);
        Assert.AreEqual(1, result.Matches.Count);
        Assert.AreEqual("mine", result.Matches[0].SessionId);
        Assert.AreEqual("2026-09-14", result.Matches[0].Day);
        Assert.IsFalse(result.HasMore, "Foreign and older hits must not distort scoped hit count.");
        Assert.AreEqual("markdown_line", result.Matches[0].EventType);
        Assert.IsFalse(files.Engine.HasIndex(Path.GetDirectoryName(files.File("2026-09-13", "mine"))!));
    }

    [TestMethod]
    public async Task Fts_RefreshesExistingShard_AndBoundsSnippet()
    {
        await using var db = await CreateScopeAsync();
        using var files = new FtsFiles();
        db.Db.ConversationCatalogs.Add(new ConversationCatalogEntity { ConversationId = "mine", WorkspaceId = "ws", AgentId = "agent" });
        await db.Db.SaveChangesAsync();
        files.Write("2026-09-14", "mine", "needle oldline");
        var service = new RawSessionLogService(db.Factory, files.Engine, files.Paths);
        Assert.AreEqual(1, (await service.GrepFtsAsync(FtsRequest())).Matches.Count);
        files.Write("2026-09-14", "mine", "needle replacement " + new string('x', 20000));
        System.IO.File.SetLastWriteTimeUtc(files.File("2026-09-14", "mine"), DateTime.UtcNow.AddSeconds(1));
        var updated = await service.GrepFtsAsync(FtsRequest());
        Assert.AreEqual("ok", updated.Status);
        Assert.IsTrue(updated.Matches.Single().Snippet.Contains("replacement"));
        Assert.IsLessThanOrEqualTo(322, updated.Matches.Single().Snippet.Length);
        Assert.IsNull(updated.Matches.Single().FullContent);
    }

    [TestMethod]
    [DataRow("2026-02-30", null, null)]
    [DataRow(null, "2026-01-01", "2026-09-14")]
    [DataRow("2026-09-14", "2026-09-13", null)]
    [DataRow(null, "2026-09-14", "2026-09-13")]
    public async Task Fts_RejectsInvalidOrOversizedDates(string? day, string? from, string? to)
    {
        await using var db = await CreateScopeAsync();
        var service = new RawSessionLogService(db.Factory);
        var result = await service.GrepFtsAsync(FtsRequest() with { Day = day, FromDay = from, ToDay = to });
        Assert.AreEqual("contract_error", result.Status);
    }

    [TestMethod]
    public async Task Fts_UnavailableIsNotNoMatch_AndCancellationPropagates()
    {
        await using var db = await CreateScopeAsync();
        var service = new RawSessionLogService(db.Factory);
        Assert.AreEqual("unavailable", (await service.GrepFtsAsync(FtsRequest())).Status);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => service.GrepFtsAsync(FtsRequest(), cancelled.Token));
    }

    [TestMethod]
    public async Task Fts_IndexFailureReturnsDiagnostic_NotEmptySuccess()
    {
        await using var db = await CreateScopeAsync();
        using var files = new FtsFiles();
        db.Db.ConversationCatalogs.Add(new ConversationCatalogEntity { ConversationId = "mine", WorkspaceId = "ws", AgentId = "agent" });
        await db.Db.SaveChangesAsync();
        files.Write("2026-09-14", "mine", "needle");
        var service = new RawSessionLogService(db.Factory, new FailingIndex(), files.Paths);
        var result = await service.GrepFtsAsync(FtsRequest());
        Assert.AreEqual("unavailable", result.Status);
        Assert.AreEqual("index unavailable", result.Error);
        Assert.AreEqual("partial", result.Coverage);
    }

    [TestMethod]
    public async Task Fts_IndexesCanonicalChatMessages_EvenWithoutLegacyMarkdownOrMessageAgentId()
    {
        await using var db = await CreateScopeAsync();
        using var files = new FtsFiles();
        db.Db.ConversationCatalogs.AddRange(
            new ConversationCatalogEntity { ConversationId = "mine", WorkspaceId = "ws", AgentId = "agent" },
            new ConversationCatalogEntity { ConversationId = "foreign", WorkspaceId = "other", AgentId = "agent" });
        var ts = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        db.Db.ChatMessages.AddRange(
            new ChatMessageEntity
            {
                MessageId = "m-user-1",
                SessionId = "mine",
                WorkspaceId = "ws",
                AgentInstanceId = string.Empty,
                Role = "user",
                Content = "needle canonical user evidence",
                CreatedAt = ts,
            },
            new ChatMessageEntity
            {
                MessageId = "m-foreign-1",
                SessionId = "foreign",
                WorkspaceId = "other",
                AgentInstanceId = string.Empty,
                Role = "agent",
                Content = "needle foreign workspace leak",
                CreatedAt = ts + 1000,
            });
        await db.Db.SaveChangesAsync();

        var service = new RawSessionLogService(db.Factory, files.Engine, files.Paths);
        var hit = await service.GrepFtsAsync(FtsRequest() with { Day = "2026-11-27" });
        Assert.AreEqual("ok", hit.Status);
        Assert.AreEqual("indexed_canonical", hit.Coverage);
        Assert.IsNull(hit.Error);
        Assert.AreEqual(1, hit.Matches.Count);
        Assert.AreEqual("mine", hit.Matches[0].SessionId);
        Assert.AreEqual("2026-11-27", hit.Matches[0].Day);
        Assert.AreEqual("canonical_transcript_line", hit.Matches[0].EventType);
        StringAssert.StartsWith(hit.Matches[0].EvidenceRef, "session-log-fts:canonical:2026-11-27:mine:");
        StringAssert.Contains(hit.Matches[0].Snippet, "needle canonical user evidence");
        Assert.IsNull(hit.Matches[0].FullContent);

        var miss = await service.GrepFtsAsync(FtsRequest() with { Day = "2026-11-27", Query = "absent_term_xyz" });
        Assert.AreEqual("no_match", miss.Status);
        Assert.AreEqual("indexed_canonical", miss.Coverage);
        Assert.IsNull(miss.Error);
        Assert.AreEqual(0, miss.Matches.Count);
    }

    [TestMethod]
    public async Task Fts_CanonicalShard_IncrementallyRefreshes_WhenNewMessagesArrive()
    {
        await using var db = await CreateScopeAsync();
        using var files = new FtsFiles();
        db.Db.ConversationCatalogs.Add(new ConversationCatalogEntity { ConversationId = "mine", WorkspaceId = "ws", AgentId = "agent" });
        var ts = new DateTimeOffset(2026, 11, 27, 11, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        db.Db.ChatMessages.Add(new ChatMessageEntity
        {
            MessageId = "m-1",
            SessionId = "mine",
            WorkspaceId = "ws",
            AgentInstanceId = "agent",
            Role = "agent",
            Content = "first message before update",
            CreatedAt = ts,
        });
        await db.Db.SaveChangesAsync();

        var service = new RawSessionLogService(db.Factory, files.Engine, files.Paths);
        var before = await service.GrepFtsAsync(FtsRequest() with { Day = "2026-11-27", Query = "second_wave" });
        Assert.AreEqual("no_match", before.Status);
        Assert.AreEqual("indexed_canonical", before.Coverage);

        db.Db.ChatMessages.Add(new ChatMessageEntity
        {
            MessageId = "m-2",
            SessionId = "mine",
            WorkspaceId = "ws",
            AgentInstanceId = "agent",
            Role = "agent",
            Content = "second_wave arrived right after",
            CreatedAt = ts + 5000,
            TurnId = "turn-2",
        });
        await db.Db.SaveChangesAsync();

        var after = await service.GrepFtsAsync(FtsRequest() with { Day = "2026-11-27", Query = "second_wave" });
        Assert.AreEqual("ok", after.Status);
        Assert.AreEqual("indexed_canonical", after.Coverage);
        Assert.AreEqual(1, after.Matches.Count);
        StringAssert.Contains(after.Matches[0].Snippet, "second_wave");
    }

    [TestMethod]
    public async Task Fts_NoCorpusInDateRange_ReturnsNoCorpus_NotSilentNoMatch()
    {
        await using var db = await CreateScopeAsync();
        using var files = new FtsFiles();
        db.Db.ConversationCatalogs.Add(new ConversationCatalogEntity { ConversationId = "mine", WorkspaceId = "ws", AgentId = "agent" });
        await db.Db.SaveChangesAsync();
        files.Write("2026-09-14", "mine", "needle old day");

        var service = new RawSessionLogService(db.Factory, files.Engine, files.Paths);
        var result = await service.GrepFtsAsync(FtsRequest() with { Day = "2026-11-27" });
        Assert.AreEqual("no_corpus", result.Status);
        Assert.AreEqual("no_corpus", result.Coverage);
        Assert.AreEqual(0, result.Matches.Count);
        Assert.IsNotNull(result.Error);
        StringAssert.Contains(result.Error, "2026-11-27");
    }

    [TestMethod]
    public async Task Fts_CombinesCanonicalAndLegacyOnlySessions_WithoutDuplicateHits()
    {
        await using var db = await CreateScopeAsync();
        using var files = new FtsFiles();
        db.Db.ConversationCatalogs.AddRange(
            new ConversationCatalogEntity { ConversationId = "canon-s", WorkspaceId = "ws", AgentId = "agent" },
            new ConversationCatalogEntity { ConversationId = "legacy-s", WorkspaceId = "ws", AgentId = "agent" });
        var ts = new DateTimeOffset(2026, 9, 21, 9, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        db.Db.ChatMessages.Add(new ChatMessageEntity
        {
            MessageId = "m-canon-1",
            SessionId = "canon-s",
            WorkspaceId = "ws",
            AgentInstanceId = "agent",
            Role = "agent",
            Content = "needle canonical authority",
            CreatedAt = ts,
        });
        await db.Db.SaveChangesAsync();
        files.Write("2026-09-21", "canon-s", "needle legacy duplicate must not double count");
        files.Write("2026-09-21", "legacy-s", "needle legacy only evidence");

        var service = new RawSessionLogService(db.Factory, files.Engine, files.Paths);
        var result = await service.GrepFtsAsync(FtsRequest() with { Day = "2026-09-21" });
        Assert.AreEqual("ok", result.Status);
        Assert.AreEqual("indexed_canonical_and_markdown", result.Coverage);
        Assert.AreEqual(2, result.Matches.Count);
        var canonHit = result.Matches.Single(m => m.SessionId == "canon-s");
        var legacyHit = result.Matches.Single(m => m.SessionId == "legacy-s");
        Assert.AreEqual("canonical_transcript_line", canonHit.EventType);
        StringAssert.Contains(canonHit.Snippet, "canonical authority");
        Assert.AreEqual("markdown_line", legacyHit.EventType);
        StringAssert.Contains(legacyHit.Snippet, "legacy only evidence");
    }

    [TestMethod]
    public async Task Fts_CanonicalMessages_WithJiebaEngine_MatchesChineseMultiTermQuery()
    {
        await using var db = await CreateScopeAsync();
        var root = Path.Combine(Path.GetTempPath(), "pudding-history-jieba-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = PuddingDataPaths.FromRoot(root);
            using var engine = new LuceneSearchEngine(new FullTextIndexOptions { IndexRootDirectory = Path.Combine(root, "index") });
            db.Db.ConversationCatalogs.Add(new ConversationCatalogEntity { ConversationId = "mine", WorkspaceId = "ws", AgentId = "agent" });
            var ts = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
            db.Db.ChatMessages.Add(new ChatMessageEntity
            {
                MessageId = "m-zh-1",
                SessionId = "mine",
                WorkspaceId = "ws",
                AgentInstanceId = "agent",
                Role = "agent",
                Content = "会话转录的 Agent 归属丢失与 FTS 语料修复已完成验收",
                CreatedAt = ts,
            });
            await db.Db.SaveChangesAsync();

            var service = new RawSessionLogService(db.Factory, engine, paths);
            var result = await service.GrepFtsAsync(FtsRequest() with { Day = "2026-11-27", Query = "会话转录 语料修复" });
            Assert.AreEqual("ok", result.Status);
            Assert.AreEqual("indexed_canonical", result.Coverage);
            Assert.AreEqual(1, result.Matches.Count);
            StringAssert.Contains(result.Matches[0].Snippet, "会话转录");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static RawSessionLogSearchRequest FtsRequest() => new()
    { WorkspaceId = "ws", AgentInstanceId = "agent", Query = "needle", Day = "2026-09-14" };

    private sealed class FailingIndex : IFullTextSearchEngine
    {
        public bool HasIndex(string directoryPath) => true;
        public bool RemoveIndex(string directoryPath) => throw new NotSupportedException();
        public Task<FullTextIndexResult> BuildIndexAsync(string directoryPath, string? filePatterns = null, CancellationToken ct = default)
            => Task.FromResult(new FullTextIndexResult(false, 0, 0, 0, "index unavailable"));
        public Task<FullTextSearchResult> SearchAsync(string query, string directoryPath, int maxResults = 30,
            string? fileExtensionFilter = null, string? subDirectoryFilter = null, CancellationToken ct = default, FullTextSearchScope? scope = null)
            => throw new AssertFailedException("Must not search after refresh failure.");
    }

    private sealed class FtsFiles : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "pudding-history-fts-" + Guid.NewGuid().ToString("N"));
        public PuddingDataPaths Paths { get; }
        public LuceneSearchEngine Engine { get; }
        public FtsFiles()
        {
            Paths = PuddingDataPaths.FromRoot(_root);
            Engine = new LuceneSearchEngine(new FullTextIndexOptions { IndexRootDirectory = Path.Combine(_root, "index") },
                new StandardAnalyzer(LuceneVersion.LUCENE_48), [new PlainTextExtractor()]);
        }
        public string File(string day, string session) => Path.Combine(Paths.AgentInstanceMessageLogsRoot("agent"), day, session + ".md");
        public void Write(string day, string session, string text)
        {
            var path = File(day, session);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllText(path, text);
        }
        public void Dispose()
        {
            Engine.Dispose();
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }
}
