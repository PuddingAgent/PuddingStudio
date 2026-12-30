namespace PuddingCode.Tools;

public interface IComputerInput
{
    ComputerInputResult Execute(ComputerInputArgs args, ComputerInputOwner context, CancellationToken ct);
}

public readonly record struct ComputerInputOwner(string WorkspaceId, string SessionId, string AgentInstanceId);

public sealed record ComputerInputResult
{
    public required bool Success { get; init; }
    public required string Output { get; init; }
    public string? Error { get; init; }
    public int ExitCode { get; init; }
    public string? Status { get; init; }

    public static ComputerInputResult Ok(string output) => new() { Success = true, Output = output };
}

public sealed record ComputerInputArgs
{
    [ToolParam("launch | windows | focus | window | resolve | key | type | mouse_move | click | right_click | double_click | clipboard_text | clipboard_files | clipboard_read")]
    public string? Action { get; init; }
    [ToolParam("launch only: calculator or character_map. Starts a new system window. No paths or arguments.")]
    public string? App { get; init; }
    public string? Text { get; init; }
    public string[]? FilePaths { get; init; }
    [ToolParam("Key chord, e.g. Ctrl+V or Tab. Unicode type does not require keys.")]
    public string? Keys { get; init; }
    [ToolParam("Hold one click/right_click or one scan-code key for 1..1000 ms. A lone Shift (e.g. 90 ms for IME toggle), Ctrl or Alt is allowed. No held chords or Win/Meta. Focused SDL_app defaults to 80 ms for single clicks and non-modifier keys. Verify the result before continuing.")]
    public int HoldMs { get; init; }
    [ToolParam("unicode (default) or paste (clipboard + keys, default Ctrl+V)")]
    public string? InputMode { get; init; }
    [ToolParam("Physical screen pixel X for raw mouse actions; prefer observationId + targetId.")]
    public int? X { get; init; }
    public int? Y { get; init; }
    public string? WindowTitle { get; init; }
    [ToolParam("Top-level handle from launch or windows. Omit for launch and observation_id clicks.")]
    public long? Handle { get; init; }
    public int? ClientX { get; init; }
    public int? ClientY { get; init; }
    public bool Click { get; init; }
    public int Steps { get; init; } = 12;
    [ToolParam("ID from computer_observe. Single-use; do not reuse after mutation or geometry/content changes.")]
    public string? ObservationId { get; init; }
    [ToolParam("Candidate number in that exact observation; not a semantic/UIA element identity.")]
    public int? TargetId { get; init; }
    [ToolParam("Alternative corrected point in pixels of that exact observation image; mutually exclusive with targetId.")]
    public double? ImageX { get; init; }
    public double? ImageY { get; init; }
    [ToolParam("focus only: request a task switch to the target, or repair native focus in a foreground window. Does not establish DOM editor focus.")]
    public bool RepairNativeFocus { get; init; }
}
