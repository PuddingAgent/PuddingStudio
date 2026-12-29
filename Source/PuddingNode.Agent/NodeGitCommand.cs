using System.Diagnostics;

namespace PuddingNode.Agent;

/// <summary>Git arguments and child-only settings for repository commands, config inspection and probing.</summary>
internal sealed class NodeGitCommand
{
    private static readonly string[] Settings =
    [
        "core.hooksPath=/dev/null", "core.fsmonitor=false", "core.pager=cat", "core.editor=false",
        "core.sshCommand=false", "core.askPass=", "credential.helper=", "protocol.allow=never",
        "commit.gpgSign=false", "push.gpgSign=false", "submodule.recurse=false", "maintenance.auto=false", "gc.auto=0"
    ];

    // Fixed keys can be overridden. Named filters, hooks, includes, worktree config, URL rewrites
    // and scoped proxy/credential overrides have no wildcard -c reset and must not pass inspection.
    private static readonly HashSet<string> AllowedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "core.repositoryformatversion", "core.filemode", "core.bare", "core.logallrefupdates",
        "core.symlinks", "core.ignorecase", "core.precomposeunicode", "core.longpaths",
        "core.autocrlf", "core.eol", "core.safecrlf", "core.protectntfs", "core.protecthfs",
        "user.name", "user.email", "user.signingkey", "user.useconfigonly",
        "extensions.objectformat", "extensions.refstorage", "extensions.relativeworktrees", "http.proxy"
    };

    static NodeGitCommand()
    {
        foreach (string setting in Settings) AllowedKeys.Add(setting[..setting.IndexOf('=')]);
    }

    private readonly bool _push;
    public string[] Arguments { get; }

    public NodeGitCommand(string[] command, string? repository, string proxy)
    {
        _push = command[0] == "push";
        string[] location = repository == null ? [] :
            ["--git-dir=" + Path.Combine(repository, ".git"), "--work-tree=" + repository];
        Arguments = [
            "--no-pager", .. location, .. Settings.SelectMany(setting => new[] { "-c", setting }),
            "-c", "http.proxy=" + proxy, .. command
        ];
    }

    public void ApplyEnvironment(ProcessStartInfo info)
    {
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_CONFIG_SYSTEM"] = info.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        info.Environment["GIT_ATTR_NOSYSTEM"] = "1";
        info.Environment["GIT_NO_LAZY_FETCH"] = "1";
        info.Environment["GIT_ALLOW_PROTOCOL"] = _push ? "https" : "";
    }

    public static bool AllowsKey(string key)
    {
        if (AllowedKeys.Contains(key)) return true;

        // Keep normal clone/tracking metadata. A remote name must not match an explicit push URL.
        var name = key.ToLowerInvariant();
        int last = name.LastIndexOf('.');
        if (name.StartsWith("remote.", StringComparison.Ordinal) && last > "remote.".Length && !name.Contains(':'))
            return name[(last + 1)..] is "url" or "fetch" or "pushurl" or "tagopt";
        return name.StartsWith("branch.", StringComparison.Ordinal) && last > "branch.".Length &&
            name[(last + 1)..] is "remote" or "merge" or "rebase" or "pushremote";
    }
}
