using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Abstractions;
using PuddingFullTextIndex.Contracts;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services;

public sealed partial class RawSessionLogService
{
    private const int MaxFtsDays = 31;
    private const int MaxFtsFilesPerDay = 512;
    private const int MaxFtsResultChars = 6000;
    private static readonly SemaphoreSlim[] CanonicalShardLocks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    /// <summary>Explicit, bounded historical evidence search. Never supplies a current decision.</summary>
    public async Task<RawSessionLogSearchResult> GrepFtsAsync(
        RawSessionLogSearchRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(request.WorkspaceId) || string.IsNullOrWhiteSpace(request.AgentInstanceId)
            || string.IsNullOrWhiteSpace(request.Query) || request.Query.Length > 2048 || request.Regex)
            return new([], false, "contract_error", "FTS requires workspace, agent and a plain-text query of at most 2048 characters; use regex grep separately.");
        if (!TryGetFtsDays(request, out var from, out var to))
            return new([], false, "contract_error", "Use day or from_day/to_day in yyyy-MM-dd format, with a range of at most 31 days.");
        var fromText = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var toText = to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var canonicalFilesSearched = 0;
        var legacyFilesSearched = 0;

        string ResolveCoverage(bool partial)
        {
            if (partial) return "partial";
            return (canonicalFilesSearched > 0, legacyFilesSearched > 0) switch
            {
                (true, true) => "indexed_canonical_and_markdown",
                (true, false) => "indexed_canonical",
                (false, true) => "indexed_markdown",
                (false, false) => "no_corpus",
            };
        }

        RawSessionLogSearchResult Result(List<RawSessionLogMatch> matches, bool more = false,
            string? status = null, string? error = null, string? coverageOverride = null)
        {
            var effectiveStatus = status ?? (matches.Count == 0
                ? (canonicalFilesSearched == 0 && legacyFilesSearched == 0 && !more ? "no_corpus" : "no_match")
                : "ok");
            var effectiveError = error ?? (effectiveStatus == "no_corpus"
                ? $"No indexed transcript corpus found for {fromText}..{toText} (neither canonical ChatMessages nor legacy markdown logs)."
                : null);
            return new(matches, more, effectiveStatus, effectiveError,
                coverageOverride ?? ResolveCoverage(more), fromText, toText);
        }

        if (_ftsEngine is null || _dataPaths is null)
            return Result([], status: "unavailable", error: "Full-text search is not configured.", coverageOverride: "none");
        if (!IsSafePathSegment(request.AgentInstanceId))
            return Result([], status: "contract_error", error: "Invalid agent identity.", coverageOverride: "none");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var matches = new List<RawSessionLogMatch>();
        try
        {
            // Use the catalog, not a distinct scan over GB of event payloads, to constrain ownership.
            await using var db = await _dbFactory.CreateDbContextAsync(token);
            var sessions = db.ConversationCatalogs.AsNoTracking().Where(c =>
                c.WorkspaceId == request.WorkspaceId && c.AgentId == request.AgentInstanceId);
            if (!string.IsNullOrWhiteSpace(request.SessionId))
                sessions = sessions.Where(c => c.ConversationId == request.SessionId);
            var ids = await sessions.Select(c => c.ConversationId).Take(MaxFtsFilesPerDay + 1).ToListAsync(token);
            if (ids.Count > MaxFtsFilesPerDay)
                return Result([], status: "contract_error", error: "Too many conversations; specify session_id.", coverageOverride: "none");
            if (ids.Count == 0)
                return Result([], status: "unavailable", error: "No conversation catalog entry matches this workspace/agent/session; no corpus was searched.", coverageOverride: "none");
            var allowed = ids.ToHashSet(StringComparer.Ordinal);
            var canonicalByDay = await LoadCanonicalWatermarksByDayAsync(db, allowed, from, to, token);
            var legacyRoot = _dataPaths.AgentInstanceMessageLogsRoot(request.AgentInstanceId);
            var limit = Math.Clamp(request.Limit, 1, 20);
            var resultChars = 0;

            for (var day = to; day >= from; day = day.AddDays(-1))
            {
                token.ThrowIfCancellationRequested();
                var dayText = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                canonicalByDay.TryGetValue(dayText, out var canonicalSessions);

                // Legacy private markdown logs remain searchable for sessions that have no canonical ChatMessages on this day.
                var legacyDir = Path.Combine(legacyRoot, dayText);
                var legacyPaths = new List<string>();
                if (Directory.Exists(legacyDir))
                {
                    var scannedFiles = 0;
                    foreach (var file in Directory.EnumerateFiles(legacyDir, "*.md", SearchOption.TopDirectoryOnly))
                    {
                        token.ThrowIfCancellationRequested();
                        if (++scannedFiles > MaxFtsFilesPerDay)
                            return Result(matches, true, "scope_too_large", "Daily index exceeds 512 files; use canonical message search for this scope.");
                        var sessionId = Path.GetFileNameWithoutExtension(file);
                        if (allowed.Contains(sessionId) && (canonicalSessions is null || !canonicalSessions.ContainsKey(sessionId)))
                            legacyPaths.Add(file);
                    }
                }

                if (canonicalSessions is { Count: > 0 })
                {
                    if (canonicalSessions.Count > MaxFtsFilesPerDay)
                        return Result(matches, true, "scope_too_large", "Daily canonical transcript shard exceeds 512 sessions; specify session_id.");
                    var canonicalDayDir = GetCanonicalCorpusDayDirectory(
                        _dataPaths.DataRoot, request.WorkspaceId, request.AgentInstanceId, dayText);
                    var canonicalPaths = await SyncCanonicalDayShardAsync(
                        db, canonicalDayDir, day, canonicalSessions, token);
                    if (canonicalPaths.Count > 0)
                    {
                        canonicalFilesSearched += canonicalPaths.Count;
                        var outcome = await SearchIndexedShardAsync(
                            canonicalDayDir, canonicalPaths, dayText, request,
                            isCanonical: true, hasMoreSourcesAfter: legacyPaths.Count > 0 || day > from,
                            limit, matches, resultChars, Result, token);
                        resultChars = outcome.ResultChars;
                        if (outcome.EarlyResult is not null) return outcome.EarlyResult;
                        if (outcome.LimitReachedCleanly) break;
                    }
                }

                if (legacyPaths.Count > 0)
                {
                    legacyFilesSearched += legacyPaths.Count;
                    var outcome = await SearchIndexedShardAsync(
                        legacyDir, legacyPaths, dayText, request,
                        isCanonical: false, hasMoreSourcesAfter: day > from,
                        limit, matches, resultChars, Result, token);
                    resultChars = outcome.ResultChars;
                    if (outcome.EarlyResult is not null) return outcome.EarlyResult;
                    if (outcome.LimitReachedCleanly) break;
                }
            }

            return Result(matches);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        { return Result(matches, true, "timeout", "History search exceeded its 10-second cooperative budget; narrow the range."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return Result(matches, true, "unavailable", "History index or files could not be read: " + ex.Message); }
    }

    private sealed record CanonicalShardWatermark(int Count, long MinId, long MaxId)
    {
        public string Token => $"v1:{Count}:{MinId}:{MaxId}";
    }

    private sealed record ShardSearchOutcome(
        RawSessionLogSearchResult? EarlyResult,
        bool LimitReachedCleanly,
        int ResultChars);

    private async Task<ShardSearchOutcome> SearchIndexedShardAsync(
        string directory,
        List<string> paths,
        string dayText,
        RawSessionLogSearchRequest request,
        bool isCanonical,
        bool hasMoreSourcesAfter,
        int limit,
        List<RawSessionLogMatch> matches,
        int resultChars,
        Func<List<RawSessionLogMatch>, bool, string?, string?, string?, RawSessionLogSearchResult> resultFactory,
        CancellationToken token)
    {
        // Refresh only selected day shards, never rebuild the agent's entire history.
        var indexed = await _ftsEngine!.BuildIndexAsync(directory, "*.md", token);
        token.ThrowIfCancellationRequested();
        if (!indexed.Success)
            return new(resultFactory(matches, true, "unavailable", indexed.Error ?? "Index refresh failed.", null), false, resultChars);
        if (!_ftsEngine.HasIndex(directory))
            return new(null, false, resultChars);

        var found = await _ftsEngine.SearchAsync(request.Query, directory,
            limit - matches.Count + 1, ct: token,
            scope: new FullTextSearchScope(paths, LiteralQuery: true));
        token.ThrowIfCancellationRequested();
        if (!found.Success)
            return new(resultFactory(matches, true, "unavailable", found.Error ?? "Index search failed.", null), false, resultChars);

        var eventType = isCanonical ? "canonical_transcript_line" : "markdown_line";
        var refPrefix = isCanonical ? "session-log-fts:canonical" : "session-log-fts";
        foreach (var hit in found.Matches)
        {
            if (matches.Count == limit)
                return new(resultFactory(matches, true, null, null, null), false, resultChars);
            var sessionId = Path.GetFileNameWithoutExtension(hit.FilePath);
            var start = Math.Max(0, hit.LineText.IndexOf(request.Query, StringComparison.OrdinalIgnoreCase) - 100);
            var snippet = hit.LineText.Substring(start, Math.Min(320, hit.LineText.Length - start));
            if (start > 0) snippet = "…" + snippet;
            if (start + 320 < hit.LineText.Length) snippet += "…";
            var match = new RawSessionLogMatch(sessionId, request.WorkspaceId, dayText,
                hit.LineNumber, eventType, dayText, snippet,
                $"{refPrefix}:{dayText}:{sessionId}:{hit.LineNumber}");
            var chars = JsonSerializer.Serialize(match).Length;
            if (resultChars + chars > MaxFtsResultChars)
                return new(resultFactory(matches, true, null, null, null), false, resultChars);
            matches.Add(match);
            resultChars += chars;
        }

        if (matches.Count == limit)
        {
            if (found.TotalMatches > found.Matches.Count || hasMoreSourcesAfter)
                return new(resultFactory(matches, true, null, null, null), false, resultChars);
            return new(null, true, resultChars);
        }

        return new(null, false, resultChars);
    }

    private static async Task<Dictionary<string, Dictionary<string, CanonicalShardWatermark>>> LoadCanonicalWatermarksByDayAsync(
        PlatformDbContext db,
        HashSet<string> allowedSessions,
        DateOnly from,
        DateOnly to,
        CancellationToken token)
    {
        var fromStartMs = UtcDayStartMillis(from);
        var toEndMs = UtcDayStartMillis(to.AddDays(1));
        var rows = await db.ChatMessages
            .AsNoTracking()
            .Where(m => allowedSessions.Contains(m.SessionId)
                && m.CreatedAt >= fromStartMs
                && m.CreatedAt < toEndMs
                && m.Content != "")
            .Select(m => new { m.Id, m.SessionId, m.CreatedAt })
            .ToListAsync(token);

        var result = new Dictionary<string, Dictionary<string, CanonicalShardWatermark>>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (!IsSafePathSegment(row.SessionId))
                continue;
            var dayText = DateTimeOffset.FromUnixTimeMilliseconds(row.CreatedAt)
                .UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (!result.TryGetValue(dayText, out var bySession))
            {
                bySession = new Dictionary<string, CanonicalShardWatermark>(StringComparer.Ordinal);
                result[dayText] = bySession;
            }
            if (bySession.TryGetValue(row.SessionId, out var existing))
            {
                bySession[row.SessionId] = new CanonicalShardWatermark(
                    existing.Count + 1,
                    Math.Min(existing.MinId, row.Id),
                    Math.Max(existing.MaxId, row.Id));
            }
            else
            {
                bySession[row.SessionId] = new CanonicalShardWatermark(1, row.Id, row.Id);
            }
        }
        return result;
    }

    private static async Task<List<string>> SyncCanonicalDayShardAsync(
        PlatformDbContext db,
        string canonicalDayDir,
        DateOnly day,
        Dictionary<string, CanonicalShardWatermark> watermarks,
        CancellationToken token)
    {
        var shardLock = CanonicalShardLocks[(StringComparer.OrdinalIgnoreCase.GetHashCode(canonicalDayDir) & int.MaxValue) % CanonicalShardLocks.Length];
        await shardLock.WaitAsync(token);
        try
        {
            Directory.CreateDirectory(canonicalDayDir);
            var staleSessions = new List<string>();
            var paths = new List<string>(watermarks.Count);

            foreach (var (sessionId, watermark) in watermarks)
            {
                token.ThrowIfCancellationRequested();
                var mdPath = Path.Combine(canonicalDayDir, sessionId + ".md");
                var stampPath = Path.Combine(canonicalDayDir, sessionId + ".stamp");
                if (File.Exists(mdPath) && File.Exists(stampPath))
                {
                    var currentStamp = (await File.ReadAllTextAsync(stampPath, token)).Trim();
                    if (string.Equals(currentStamp, watermark.Token, StringComparison.Ordinal))
                    {
                        paths.Add(mdPath);
                        continue;
                    }
                }
                staleSessions.Add(sessionId);
            }

            if (staleSessions.Count == 0)
                return paths;

            var dayStartMs = UtcDayStartMillis(day);
            var dayEndMs = UtcDayStartMillis(day.AddDays(1));
            var messages = await db.ChatMessages
                .AsNoTracking()
                .Where(m => staleSessions.Contains(m.SessionId)
                    && m.CreatedAt >= dayStartMs
                    && m.CreatedAt < dayEndMs
                    && m.Content != "")
                .OrderBy(m => m.CreatedAt)
                .ThenBy(m => m.Id)
                .Select(m => new { m.Id, m.SessionId, m.Role, m.Content, m.CreatedAt, m.TurnId })
                .ToListAsync(token);

            var grouped = messages
                .GroupBy(m => m.SessionId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

            foreach (var sessionId in staleSessions)
            {
                token.ThrowIfCancellationRequested();
                if (!grouped.TryGetValue(sessionId, out var sessionMessages))
                    continue;

                var sb = new StringBuilder();
                var writtenMessages = 0;
                foreach (var msg in sessionMessages)
                {
                    if (string.IsNullOrWhiteSpace(msg.Content))
                        continue;
                    if (writtenMessages == 0)
                        sb.Append("# Canonical Session Transcript\n\n## ").Append(sessionId).Append("\n\n");
                    var iso = DateTimeOffset.FromUnixTimeMilliseconds(msg.CreatedAt)
                        .UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
                    sb.Append('[').Append(msg.Role).Append(" @ ").Append(iso).Append("; id=").Append(msg.Id);
                    if (!string.IsNullOrWhiteSpace(msg.TurnId))
                        sb.Append("; turn_id=").Append(msg.TurnId);
                    sb.Append("]\n").Append(msg.Content).Append("\n\n");
                    writtenMessages++;
                }

                if (writtenMessages == 0)
                    continue;

                var mdPath = Path.Combine(canonicalDayDir, sessionId + ".md");
                var stampPath = Path.Combine(canonicalDayDir, sessionId + ".stamp");
                var hadExisting = File.Exists(mdPath);
                var previousMtime = hadExisting ? File.GetLastWriteTimeUtc(mdPath) : DateTime.MinValue;

                await AtomicWriteUtf8Async(mdPath, sb.ToString(), token);
                // Ensure incremental Lucene refresh detects rapid sub-second updates to the same day shard.
                if (hadExisting && File.GetLastWriteTimeUtc(mdPath) <= previousMtime)
                    File.SetLastWriteTimeUtc(mdPath, previousMtime.AddMilliseconds(50));

                await AtomicWriteUtf8Async(stampPath, watermarks[sessionId].Token, token);
                paths.Add(mdPath);
            }

            return paths;
        }
        finally
        {
            shardLock.Release();
        }
    }

    private static async Task AtomicWriteUtf8Async(string targetPath, string content, CancellationToken token)
    {
        var tmpPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(tmpPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), token);
            File.Move(tmpPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { /* best-effort cleanup */ }
            }
        }
    }

    private static string GetCanonicalCorpusDayDirectory(
        string dataRoot, string workspaceId, string agentInstanceId, string dayText)
    {
        var scopeHash = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes($"{workspaceId}\0{agentInstanceId}")))[..16].ToLowerInvariant();
        return Path.Combine(dataRoot, "fulltext-index", "canonical-session-corpus", scopeHash, dayText);
    }

    private static long UtcDayStartMillis(DateOnly day)
        => new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    private static bool IsSafePathSegment(string value)
        => !string.IsNullOrWhiteSpace(value)
            && value is not ("." or "..")
            && value.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) < 0;

    private static bool TryGetFtsDays(RawSessionLogSearchRequest request, out DateOnly from, out DateOnly to)
    {
        to = DateOnly.FromDateTime(DateTime.Now);
        from = to.AddDays(-6);
        static bool Parse(string value, out DateOnly date) => DateOnly.TryParseExact(
            value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
        if (!string.IsNullOrWhiteSpace(request.Day))
        {
            if (!string.IsNullOrWhiteSpace(request.FromDay) || !string.IsNullOrWhiteSpace(request.ToDay)
                || !Parse(request.Day, out to)) return false;
            from = to;
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(request.ToDay) && !Parse(request.ToDay, out to)) return false;
            from = DateOnly.FromDayNumber(Math.Max(1, to.DayNumber - 6));
            if (!string.IsNullOrWhiteSpace(request.FromDay) && !Parse(request.FromDay, out from)) return false;
        }
        return from.DayNumber > 0 && to >= from && to.DayNumber - from.DayNumber < MaxFtsDays;
    }
}
