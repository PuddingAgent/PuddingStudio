using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PuddingAgentHub.Contracts;

namespace PuddingAgentHub;

public sealed record HubAnnouncement(long Version, string AuthorId, string Text, DateTimeOffset CreatedAt);
public sealed record HubBoardPage(long Version, bool Truncated, IReadOnlyList<HubAnnouncement> Items);

/// <summary>Public within one workspace. Only the author ID is projected, never the account or retry key.</summary>
public sealed class HubAnnouncementBoard(string directory, TimeProvider? time = null)
{
    private const int Retained = 64;
    private readonly SemaphoreSlim gate = new(1, 1);
    private sealed record BoardEntry(string Key, HubAnnouncement Post);

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private string FileFor(string workspace) => Path.Combine(directory, Hash(workspace) + ".json");
    private async Task<BoardEntry[]> LoadAsync(string workspace, CancellationToken ct)
    {
        var path = FileFor(workspace);
        if (!File.Exists(path)) return [];
        return JsonSerializer.Deserialize<BoardEntry[]>(await File.ReadAllBytesAsync(path, ct))
            ?? throw new InvalidDataException();
    }

    public async Task<HubAnnouncement> PutAsync(HubPrincipal author, string operationId, string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(operationId) || operationId.Length > 128 ||
            string.IsNullOrWhiteSpace(text) || text.Length > 512 || text.EnumerateRunes().Count() > 256 ||
            Encoding.UTF8.GetByteCount(text) > 1024 || text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
            throw new HubException(HubError.InvalidRequest);
        var key = Hash(JsonSerializer.Serialize(new { author, operationId }));
        await gate.WaitAsync(ct);
        try
        {
            var entries = await LoadAsync(author.WorkspaceId, ct);
            if (entries.FirstOrDefault(x => x.Key == key) is { } previous)
                return previous.Post.Text == text ? previous.Post : throw new HubException(HubError.OperationConflict);
            var post = new HubAnnouncement((entries.LastOrDefault()?.Post.Version ?? 0) + 1, author.AgentId,
                text, (time ?? TimeProvider.System).GetUtcNow());
            var next = entries.Append(new BoardEntry(key, post)).TakeLast(Retained).ToArray();
            await HubJsonFile.WriteAsync(FileFor(author.WorkspaceId), JsonSerializer.SerializeToUtf8Bytes(next), ct);
            return post;
        }
        finally { gate.Release(); }
    }

    public async Task<HubBoardPage> GetAsync(string workspace, long after, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var entries = await LoadAsync(workspace, ct);
            var version = entries.LastOrDefault()?.Post.Version ?? 0;
            if (after < 0 || after > version) throw new HubException(HubError.InvalidRequest);
            return new(version, entries.Length > 0 && after < entries[0].Post.Version - 1,
                entries.Where(e => e.Post.Version > after).Select(e => e.Post).ToArray());
        }
        finally { gate.Release(); }
    }
}
