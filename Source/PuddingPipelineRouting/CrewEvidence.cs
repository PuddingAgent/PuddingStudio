using System.Text.Json;

namespace PuddingPipelineRouting;

public sealed record CrewEvidence(string Author, string Commit, string Bundle, string[] Criteria)
{
    private sealed record Verdict(string Commit, string Bundle, bool Approved, string[] Supported);

    // Signer comes from the authenticated command, never from the model's text.
    public bool Accept(string signer, string reply)
    {
        if (string.IsNullOrWhiteSpace(signer) || signer == Author || Criteria.Length == 0) return false;
        try
        {
            var verdict = JsonSerializer.Deserialize<Verdict>(reply, JsonSerializerOptions.Web);
            return verdict is { Approved: true, Supported: not null } && verdict.Commit == Commit &&
                verdict.Bundle == Bundle && verdict.Supported.Length == Criteria.Length &&
                Criteria.ToHashSet(StringComparer.Ordinal).SetEquals(verdict.Supported);
        }
        catch (JsonException) { return false; }
    }
}

public sealed class SerialMergeQueue
{
    private readonly SemaphoreSlim _slot = new(1, 1);

    public async Task RunAsync(Func<CancellationToken, Task> merge, CancellationToken ct)
    {
        await _slot.WaitAsync(ct);
        try { await merge(ct); }
        finally { _slot.Release(); }
    }
}
