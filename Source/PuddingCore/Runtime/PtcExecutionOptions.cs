namespace PuddingCode.Runtime;

/// <summary>Operator policy. Choose either pinned samples or explicitly shared source subtrees.</summary>
public sealed record PtcExecutionOptions
{
    public bool Enabled { get; init; }
    public string[] AllowedTemplateIds { get; init; } = [];
    public string[] AllowedAgentIds { get; init; } = [];
    public string[] AllowedBindings { get; init; } = ["list_dir", "file_read"];
    public string[] PreloadBindings { get; init; } = ["list_dir", "file_read"];
    public string SampleRoot { get; init; } = "";
    public Dictionary<string, string> SampleSha256 { get; init; } = new(StringComparer.Ordinal);
    public string CodeWorkspaceRoot { get; init; } = "";
    public string[] CodeDirectories { get; init; } = [];
    public int MaxParallelSubCalls { get; init; } = 4;
    public int MaxSubCalls { get; init; } = 32;
    public int TimeoutMs { get; init; } = 30_000;
    public int MaxProgramBytes { get; init; } = 16_384;
    public int MaxValueBytes { get; init; } = 65_536;
    public int MaxTotalValueBytes { get; init; } = 524_288;
    public int MaxInspectBytes { get; init; } = 6_144;
}
