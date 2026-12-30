namespace PuddingCode.Tools;

public sealed record FileReadArgs
{
    [ToolParam("Absolute or relative file path inside the host workspace.")]
    public required string Path { get; init; }

    [ToolParam("Optional maximum characters for this read window. Omit and use line pagination for progressive reads.")]
    public int? MaxChars { get; init; }

    [ToolParam("Read the first N lines. Highest priority pagination option.")]
    public int? HeadLines { get; init; }

    [ToolParam("Read the last N lines.")]
    public int? TailLines { get; init; }

    [ToolParam("0-based line offset to start reading from. Without LimitLines the read continues to the end of the file.")]
    public int? OffsetLines { get; init; }

    [ToolParam("Maximum lines to read. Alone it reads the first N lines; with OffsetLines it reads N lines from that offset.")]
    public int? LimitLines { get; init; }

    [ToolParam("Read as many lines as fit in one call (skips the default 400-line window). The 8 KiB inline byte budget still applies, so oversized results are truncated with a continuation offset.")]
    public bool? FullFile { get; init; }
}

public sealed record FileWriteArgs
{
    [ToolParam("Absolute or relative file path inside the host workspace.")]
    public required string Path { get; init; }

    [ToolParam("Text content to write.")]
    public required string Content { get; init; }

    [ToolParam("Reason for writing this file. Required when writing to agent private directory.")]
    public string? Reason { get; init; }

    [ToolParam("Append content to end of file instead of overwriting.")]
    public bool? Append { get; init; }
}

public sealed record ListDirectoryArgs
{
    [ToolParam("Directory path relative to the host workspace. Default: current workspace root.")]
    public string? Path { get; init; }

    [ToolParam("When true, recursively list child directories. Default: false.")]
    public bool? Recursive { get; init; }

    [ToolParam("Maximum entries to return. Default: 100, max: 2000.")]
    public int? MaxEntries { get; init; }

    [ToolParam("When true, include hidden files and directories. Default: false.")]
    public bool? IncludeHidden { get; init; }

    [ToolParam("When true, also return entries under noise directories (bin, obj, node_modules, .git, dist, ...). Default: false — same contract as ls vs ls -a. Use it when you must prove what actually exists under a build or output directory.")]
    public bool? IncludeNoiseDirs { get; init; }

    [ToolParam("Optional glob-like pattern for file names or relative paths. Directories are still returned so recursive results retain structure.")]
    public string? Pattern { get; init; }
}
