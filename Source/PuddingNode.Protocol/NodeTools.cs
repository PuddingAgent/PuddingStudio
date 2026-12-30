namespace PuddingNode.Protocol.V1;

public static class NodeTools
{
    public const uint Version = 1;
    public static IReadOnlyList<string> Baseline { get; } = Array.AsReadOnly<string>(
        ["file.read", "file.write", "file.list", "file.search", "run_command",
         "git.status", "git.diff", "git.commit", "git.push"]);

    // The session protocol predates explicit tool declarations.
    public static IReadOnlyList<string> Cli { get; } = Array.AsReadOnly<string>(
        ["cli.session.open", "cli.session.send", "cli.session.cancel", "cli.session.close",
         "cli.start", "cli.write", "cli.stop"]);

    public static IReadOnlyList<string> Shells { get; } = Array.AsReadOnly<string>(
        ["sh", "bash", "powershell", "cmd", "pwsh"]);
}
