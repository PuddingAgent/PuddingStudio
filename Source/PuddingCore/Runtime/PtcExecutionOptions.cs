namespace PuddingCode.Runtime;

/// <summary>Instance-local selection. The workspace root and the active identity are resolved by the host.</summary>
public sealed record AgentCodeAccess
{
    public string[] Directories { get; init; } = [];
    public bool TextSearch { get; init; } = true;
    public bool FileSearch { get; init; } = true;
    public int MaxParallelSubCalls { get; init; } = 4;

    public PtcExecutionOptions ForAgent(string id, string template, string root)
    {
        List<string> names = ["list_dir", "file_read"];
        if (TextSearch) names.Add("search_grep");
        if (FileSearch) names.Add("file_search");
        return new()
        {
            Enabled = true, AllowedAgentIds = [id], AllowedTemplateIds = [template],
            AllowedBindings = names.ToArray(), PreloadBindings = names.ToArray(),
            CodeWorkspaceRoot = root, CodeDirectories = Directories, MaxParallelSubCalls = MaxParallelSubCalls
        };
    }
}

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
