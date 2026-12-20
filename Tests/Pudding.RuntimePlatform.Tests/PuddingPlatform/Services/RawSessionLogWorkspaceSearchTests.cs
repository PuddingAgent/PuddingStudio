using Microsoft.EntityFrameworkCore;
using PuddingCode.Abstractions;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;

namespace PuddingPlatformTests.Services;

public sealed partial class RawSessionLogServiceTests
{
    private static ChatMessageEntity SearchRow(string content, long time, string workspace = "ws") => new()
    {
        WorkspaceId = workspace, SessionId = "same-session", MessageId = Guid.NewGuid().ToString("N"),
        Content = content, CreatedAt = time, TurnId = "test-turn"
    };

    [TestMethod]
    public async Task WorkspaceSearch_FiltersBeforeLimit_AndReturnsStableMessageCoordinates()
    {
        await using var scope = await CreateScopeAsync();
        var expected = SearchRow("prefix PUDDING_100%\\记忆 suffix", 100);
        scope.Db.ChatMessages.AddRange(
            SearchRow("pudding_100%\\记忆", 100), expected,
            SearchRow("pudding_100%\\记忆", 200, "other"),
            SearchRow("pudding-100x\\记忆", 201));
        await scope.Db.SaveChangesAsync();
        await ChatMessageSchemaBootstrapper.EnsureCreatedAsync(scope.Db);
        using var files = new FtsFiles();
        var service = new RawSessionLogService(scope.Factory, files.Engine, files.Paths);
        var hit = await service.GrepMessagesAsync(new RawSessionLogSearchRequest
        {
            WorkspaceId = "ws", Query = "pudding_100%\\记忆", Limit = 1
        });
        Assert.IsTrue(hit.HasMore);
        var row = hit.Matches.Single();
        Assert.AreEqual(expected.Id, row.SequenceNum);
        Assert.AreEqual(expected.Content, row.FullContent);
        Assert.AreEqual(expected.TurnId, row.TurnId);
        Assert.AreEqual($"session-message:1970-01-01:same-session:{expected.Id}", row.EvidenceRef);
    }

    [TestMethod]
    public async Task WorkspaceSearch_IncludesOlderMatches_WithoutEnumeratingEvents()
    {
        await using var scope = await CreateScopeAsync();
        scope.Db.ChatMessages.Add(SearchRow("老记录", 1));
        await scope.Db.SaveChangesAsync();
        await scope.Db.Database.ExecuteSqlRawAsync("""
            WITH RECURSIVE numbers(n) AS (VALUES(2) UNION ALL SELECT n+1 FROM numbers WHERE n < 10002)
            INSERT INTO ChatMessages (message_id, SessionId, WorkspaceId, AgentInstanceId, AgentTemplateId, Role, Content, CreatedAt)
            SELECT 'm'||n, 'same-session', 'ws', 'a', '', 'user', 'recent', n FROM numbers
            """);
        await ChatMessageSchemaBootstrapper.EnsureCreatedAsync(scope.Db);
        using var files = new FtsFiles();
        var service = new RawSessionLogService(scope.Factory, files.Engine, files.Paths);
        var hit = await service.GrepMessagesAsync(new RawSessionLogSearchRequest { WorkspaceId = "ws", Query = "记录" });
        Assert.AreEqual("老记录", hit.Matches.Single().FullContent);
        Assert.IsFalse(hit.HasMore);
    }

    [TestMethod]
    public async Task WorkspaceSearch_AppliesUtcDayBounds_AndSupportsDateOnlyAndUnicode()
    {
        await using var scope = await CreateScopeAsync();
        scope.Db.ChatMessages.AddRange(SearchRow("École", -1), SearchRow("ÉCOLE", 0),
            SearchRow("after", 86_399_999), SearchRow("École", 86_400_000));
        await scope.Db.SaveChangesAsync();
        await ChatMessageSchemaBootstrapper.EnsureCreatedAsync(scope.Db);
        using var files = new FtsFiles();
        var service = new RawSessionLogService(scope.Factory, files.Engine, files.Paths);
        var request = new RawSessionLogSearchRequest { WorkspaceId = "ws", Query = "école", Day = "1970-01-01" };
        Assert.AreEqual("ÉCOLE", (await service.GrepMessagesAsync(request)).Matches.Single().FullContent);
        var day = await service.GrepMessagesAsync(request with { Query = "" });
        CollectionAssert.AreEqual(new[] { "after", "ÉCOLE" }, day.Matches.Select(m => m.FullContent).ToArray());
        Assert.AreEqual("contract_error", (await service.GrepMessagesAsync(request with { Day = "bad" })).Status);
        Assert.IsEmpty((await service.GrepMessagesAsync(request with { Query = "", Day = null })).Matches);
    }

    [TestMethod]
    public async Task WorkspaceSearch_TracksInsertsEditsMovesAndDeletes()
    {
        await using var scope = await CreateScopeAsync();
        await ChatMessageSchemaBootstrapper.EnsureCreatedAsync(scope.Db);
        using var files = new FtsFiles();
        var service = new RawSessionLogService(scope.Factory, files.Engine, files.Paths);
        var request = new RawSessionLogSearchRequest { WorkspaceId = "ws", Query = "原文" };
        var row = SearchRow("原文", 100);
        scope.Db.ChatMessages.Add(row);
        await scope.Db.SaveChangesAsync();
        var first = await service.GrepMessagesAsync(request);
        Assert.AreEqual("lucene", first.Coverage);
        Assert.HasCount(1, first.Matches);
        row.Content = "更新了的正文";
        await scope.Db.SaveChangesAsync();
        Assert.IsEmpty((await service.GrepMessagesAsync(request)).Matches);
        request = request with { Query = "更新 正文" };
        Assert.HasCount(1, (await service.GrepMessagesAsync(request)).Matches);
        row.WorkspaceId = "other";
        await scope.Db.SaveChangesAsync();
        Assert.IsEmpty((await service.GrepMessagesAsync(request)).Matches);
        request = request with { WorkspaceId = "other" };
        Assert.HasCount(1, (await service.GrepMessagesAsync(request)).Matches);
        scope.Db.ChatMessages.Remove(row);
        await scope.Db.SaveChangesAsync();
        Assert.IsEmpty((await service.GrepMessagesAsync(request)).Matches);
    }

    [TestMethod]
    public async Task WorkspaceSearch_IndexCanBeRecreatedForExistingDatabases()
    {
        await using var scope = await CreateScopeAsync();
        await scope.Db.Database.ExecuteSqlRawAsync("DROP INDEX IX_ChatMessages_WorkspaceId_CreatedAt");
        await ChatMessageSchemaBootstrapper.EnsureCreatedAsync(scope.Db);
        await ChatMessageSchemaBootstrapper.EnsureCreatedAsync(scope.Db);
        var columns = await scope.Db.Database.SqlQueryRaw<string>(
            "SELECT name AS Value FROM pragma_index_info('IX_ChatMessages_WorkspaceId_CreatedAt') ORDER BY seqno").ToListAsync();
        CollectionAssert.AreEqual(new[] { "WorkspaceId", "CreatedAt" }, columns);
    }
}
