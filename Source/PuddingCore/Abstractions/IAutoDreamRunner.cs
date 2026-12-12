using PuddingCode.Platform;

namespace PuddingCode.Abstractions;

public sealed record DreamEvidence(string MessageId, string? TurnId, string Text);

/// <summary>Read-only source. The runner receives no tools or access to the host.</summary>
public interface IDreamEvidenceSource
{
    Task<IReadOnlyList<DreamEvidence>> ReadAsync(ConsolidationJob job, CancellationToken ct);
}

public interface IAutoDreamRunner
{
    Task<AutoDreamReport> RunAsync(ConsolidationJob job, string requestKey, MemoryLlmConfig? config, CancellationToken ct);
}
