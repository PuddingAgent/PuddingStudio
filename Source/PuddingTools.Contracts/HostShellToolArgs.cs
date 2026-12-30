namespace PuddingCode.Tools;

public sealed record HostShellToolArgs
{
    [ToolParam("Set working_directory and use paths relative to it. The cd /d prefix requires shell=cmd. Windows PowerShell 5.1 does not support && or ||. To run the next step on success, use if ($?) { ... } or check the first result before a separate call.")]
    public required string Command { get; init; }

    [ToolParam("Shell mode: auto, wsl, bash, cmd, powershell, or pwsh. auto resolves on Windows to pwsh (PowerShell 7) > Windows PowerShell 5.1 > cmd, and on other systems to bash > sh. CMD syntax requires shell=cmd; auto does not detect the command dialect.")]
    public string? Shell { get; init; }

    [ToolParam("Host working directory. Default: current runtime directory. If this points at the workspace directory, command paths should be relative to that directory or absolute, not prefixed again with the workspace path.")]
    public string? WorkingDirectory { get; init; }

    [ToolParam("Timeout in seconds, 1-600. Default: 30.")]
    public int? TimeoutSeconds { get; init; }

        [ToolParam("Reason for running this command. Required when running in agent private directories.")]
    public string? Reason { get; init; }

    [ToolParam("Return only the last N lines of output. Useful for build/test commands with large output. Default: 0 (return all).")]
    public int? TailLines { get; init; }
}
