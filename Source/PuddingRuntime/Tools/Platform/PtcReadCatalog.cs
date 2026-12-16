using Pudding.Ptc;

namespace PuddingRuntime.Services;

/// <summary>Only operator-selected, fully preloaded combinations can become a program SDK.</summary>
internal static class PtcReadCatalog
{
    private static readonly PtcBinding List = new("list_dir",
        PtcType.Object(new("path", PtcType.Text), new("pattern", PtcType.Text, true), new("max_entries", PtcType.Integer)),
        PtcType.Object(new("entries", PtcType.List(PtcType.Object(new("path", PtcType.Text),
            new("type", PtcType.Text)))), new("truncated", PtcType.Boolean)));
    private static readonly PtcBinding Read = new("file_read",
        PtcType.Object(new("path", PtcType.Text), new("head_lines", PtcType.Integer, true),
            new("offset_lines", PtcType.Integer, true), new("limit_lines", PtcType.Integer, true)),
        PtcType.Object(new("text", PtcType.Text), new("completeness", PtcType.Text)), CanOverlap: true);
    private static readonly PtcBinding Grep = new("search_grep",
        PtcType.Object(new("directory", PtcType.Text), new("query", PtcType.Text),
            new("pattern", PtcType.Text, true), new("max_results", PtcType.Integer)),
        PtcType.Object(new("matches", PtcType.List(PtcType.Object(new("path", PtcType.Text),
            new("line", PtcType.Integer), new("text", PtcType.Text), new("clipped", PtcType.Boolean)))),
            new("truncated", PtcType.Boolean)));
    private static readonly PtcBinding Find = new("file_search",
        PtcType.Object(new("directory", PtcType.Text), new("pattern", PtcType.Text), new("max_results", PtcType.Integer)),
        PtcType.Object(new("paths", PtcType.List(PtcType.Text)), new("truncated", PtcType.Boolean)));

    internal static readonly PtcCatalog Basic = new([List, Read]);
    internal static readonly IReadOnlyList<PtcCatalog> All =
        [Basic, new([List, Read, Grep]), new([List, Read, Find]), new([List, Read, Grep, Find])];

    internal static PtcCatalog? Select(string[]? allowed, string[]? preload) =>
        All.FirstOrDefault(c => Matches(c, allowed) && Matches(c, preload));

    private static bool Matches(PtcCatalog catalog, string[]? names) =>
        names?.Length == catalog.Names.Length && catalog.Names.All(n => names.Contains(n, StringComparer.Ordinal));
}
