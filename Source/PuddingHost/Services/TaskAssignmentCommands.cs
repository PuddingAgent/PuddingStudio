using System.Text.RegularExpressions;

namespace PuddingHost.Services;

// This check protects the assignment, it does not grant approval. Review the
// original command as a whole in AgentFirewall after checking each literal stage.
internal static class TaskAssignmentCommands
{
    private const string Invalid = "无法核实这条命令的操作范围，请使用明确的命令和项目路径。";
    private const string Dangerous = "本次派单禁止推送、破坏性操作或绕过工作目录的命令。";
    private const string ReadOnly = "本轮仅限只读，请使用查询命令。";
    private const RegexOptions Rules = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Tokens = new(
        """[ \t]+|[\r\n;]+|&&|\|\|?|\d?>&1|\d?>>?|'(?:[^'\r\n]|'')*'|"[^"\r\n$`]*"|\(Get-Location\)\.Path|[^\s'";|&<>$`(){}]+""", Rules);

    // Never duplicate free-form parameters, paths, user text or credentials in the decision log.
    internal static string? Summary(string? command)
    {
        if (command == null) return null;
        var match = Regex.Match(command.TrimStart(),
            @"^(?:git (?:status|add|commit|diff|push|branch|log|rev-parse|show|ls-files)|dotnet (?:build|test|restore)|(?:pnpm|npm) (?:run|test|build)|(?:git|rg|dotnet|npm|pnpm|node|python3?|py|Get-Location|Get-Content|Get-Command|Get-ChildItem|Select-String|Test-Path|Remove-Item))\b", Rules);
        return match.Success ? match.Value : "other";
    }

    internal static string? Check(string? raw, bool writable, bool scoped, Func<string?, bool, bool, string?> inspect)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 16384 || raw.Contains('\0')) return Invalid;
        var words = new List<string>();
        var offset = 0;
        var redirect = false;
        var adjacent = false;
        var seen = false;
        foreach (Match token in Tokens.Matches(raw))
        {
            // Unparsed characters include dynamic expansion, call operators and nested shells.
            if (token.Index != offset) return Invalid;
            offset += token.Length;
            var value = token.Value;
            if (value[0] is ' ' or '\t') { adjacent = false; continue; }
            if (value[0] is ';' or '\r' or '\n' or '|' or '&')
            {
                if (redirect) return Invalid;
                if (words.Count != 0)
                {
                    if (CheckStage(words, writable, scoped, inspect) is { } reason) return reason;
                    seen = true;
                    words.Clear();
                }
                adjacent = false;
                continue;
            }
            if (value.Contains('>') && value[0] is not ('\'' or '"'))
            {
                if (redirect || words.Count == 0) return Invalid;
                redirect = !value.EndsWith(">&1", StringComparison.Ordinal);
                adjacent = false;
                continue;
            }
            if (adjacent) return Invalid; // e.g. g'it', or a trailing literal after a quoted path
            adjacent = true;
            if (value[0] is '\'' or '"')
            {
                if (words.Count == 0 || value.EndsWith("\\\"", StringComparison.Ordinal)) return Invalid;
                value = value[1..^1].Replace("''", "'");
            }
            if (redirect)
            {
                if (!Regex.IsMatch(value, @"^(?:\.[\\/])?(?:\.work|temp)[\\/].+\.(?:log|txt|trx|json|xml)$", Rules))
                    return Invalid;
                if (inspect(value, true, false) is { } reason) return reason;
                redirect = false;
            }
            else words.Add(value);
        }
        if (offset != raw.Length || redirect) return Invalid;
        return words.Count > 0 ? CheckStage(words, writable, scoped, inspect) : seen ? null : Invalid;
    }

    private static readonly Regex Blocked = new(
        @"^(?:rm|del|erase|rd|rmdir|ri|remove-item|clear-content|clear-item|format|diskpart|shutdown|restart-computer|stop-computer|reg|bcdedit|taskkill|tskill|kill|pkill|killall|stop-process|start-process|invoke-expression|iex|invoke-command|sudo|runas|cmd|powershell|pwsh|wsl|bash|sh|zsh|ssh|scp|curl|wget|invoke-restmethod|invoke-webrequest|iwr|irm|set-location|push-location|pop-location|cd|chdir|pushd|popd|set-alias|set-item|set-content|add-content|out-file|tee-object|tee|copy-item|move-item|rename-item|cp|mv|copy|move|ln|mklink|chmod|chown|icacls|takeown)$", Rules);
    private static readonly Regex Query = new(
        @"^(?:rg|grep|findstr|select-string|sls|get-content|gc|cat|type|head|tail|ls|dir|gci|get-childitem|get-item|test-path|get-location|\(Get-Location\)\.Path|pwd|get-command|where|which|get-date|get-filehash|select-object|select|measure-object|sort-object|group-object|format-list|format-table|out-string|out-null|convertfrom-json|convertto-json|write-output|echo|tree|wc)$", Rules);

    private static string? CheckStage(List<string> words, bool writable, bool scoped,
        Func<string?, bool, bool, string?> inspect)
    {
        var op = Regex.Replace(words[0].ToLowerInvariant(), @"\.exe$", "");
        if (Blocked.IsMatch(op) || !Regex.IsMatch(op, @"^(?:[\w-]+|\(get-location\)\.path)$", Rules))
            return Dangerous;
        var args = words.Skip(1).ToArray();
        var verb = args.FirstOrDefault()?.ToLowerInvariant();
        if (op == "git") return CheckGit(args, writable, inspect);
        if (op == "py" && verb != null && Regex.IsMatch(verb, @"^-3(?:\.?\d{1,2})?$", Rules))
        {
            args = args[1..];
            verb = args.FirstOrDefault()?.ToLowerInvariant();
        }
        if (op is "py" or "python" or "python3" && args is ["-X", "utf8", ..])
        {
            args = args[2..];
            verb = args.FirstOrDefault()?.ToLowerInvariant();
        }
        if (op is "python" or "py" or "python3" or "node" or "dotnet" or "pnpm" or "npm" && args is ["--version"])
            return null;
        var query = Query.IsMatch(op);
        if (!query && !writable) return ReadOnly;
        if (op is "mkdir" or "md" or "new-item")
        {
            var paths = args.ToList();
            if (op == "new-item")
            {
                var type = paths.FindIndex(a => a.Equals("-ItemType", StringComparison.OrdinalIgnoreCase));
                if (type < 0 || type + 1 >= paths.Count ||
                    !paths[type + 1].Equals("Directory", StringComparison.OrdinalIgnoreCase)) return Invalid;
                paths.RemoveRange(type, 2);
                paths.RemoveAll(a => Regex.IsMatch(a, @"^-(?:path|force)$", Rules));
            }
            if (paths.Count != 1 || paths[0].StartsWith('-')) return Invalid;
            return inspect(paths[0], true, true);
        }
        if (op is "npm" or "pnpm" or "yarn")
        {
            var script = verb is "run" or "run-script" ? args.ElementAtOrDefault(1) : verb;
            if (script == null || !Regex.IsMatch(script, @"^(?:(?:test|build|lint|check|typecheck|tsc|format:check)(?::[\w.-]+)?|--version|-v)$", Rules))
                return Dangerous;
        }
        else if (op == "dotnet")
        {
            if (verb is not ("build" or "test" or "restore" or "--version" or "--info" or "--list-sdks" or "--list-runtimes"))
                return Dangerous;
            if (verb != "test" && args.Any(a => a.StartsWith("--filter", StringComparison.OrdinalIgnoreCase))) return Invalid;
        }
        else if (op is "python" or "python3" or "py" or "node")
        {
            if (verb is null or "-" || verb.StartsWith('-') && verb is not ("--test" or "--version" or "-v" or "-m" or "--check"))
                return Dangerous;
            if (args.Any(a => a is "-c" or "-e" or "-p" or "-r" or "--eval" or "--print")) return Dangerous;
            if (verb == "-m" && args.ElementAtOrDefault(1) is not ("pytest" or "unittest" or "compileall")) return Dangerous;
        }
        else if (!query && scoped) return Invalid;
        return CheckArguments(op, args, inspect);
    }

    private static string? CheckGit(string[] args, bool writable, Func<string?, bool, bool, string?> inspect)
    {
        // Git has its own aliases, helpers and alternate worktree/config switches.
        var i = 0;
        while (i < args.Length && args[i] is "--no-pager" or "--no-optional-locks") i++;
        if (i == args.Length) return Invalid;
        var verb = args[i++];
        if (verb == "commit")
            return writable && args[i..] is ["-m" or "--message", { Length: > 0 }] ? null : Dangerous;
        if (verb == "add")
        {
            if (!writable) return ReadOnly;
            if (i < args.Length && args[i] == "--") i++;
            if (i == args.Length) return Invalid;
            foreach (var file in args[i..])
            {
                if (file.StartsWith('-') || file.StartsWith(':')) return Invalid;
                if (inspect(file, true, false) is { } error) return error;
            }
            return null;
        }
        if (verb == "branch") return args[i..] is [] or ["--show-current" or "--list" or "-a" or "-v"] ? null : Dangerous;
        if (verb is not ("diff" or "log" or "status" or "show" or "rev-parse" or "ls-files" or "blame" or "grep" or "describe" or "--version"))
            return Dangerous;
        var files = false;
        foreach (var arg in args[i..])
        {
            if (arg == "--") { files = true; continue; }
            if (!files && arg.StartsWith('-'))
            {
                if (Regex.IsMatch(arg, @"^--(?:out|ext|textconv|exec|open|pathspec-from|config|upload-pack)|^-[Oo]", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking))
                    return Dangerous;
                if (arg.Contains('/') || arg.Contains('\\') || arg.Contains(':')) return Invalid;
                continue;
            }
            var path = arg;
            if (!files && verb == "show" && Regex.IsMatch(path, @"^(?:HEAD[~^0-9]*|[a-f0-9]{4,40}):", Rules))
                path = path[(path.IndexOf(':') + 1)..];
            if (inspect(path, false, true) is { } error) return error;
        }
        return null;
    }

    private static string? CheckArguments(string op, string[] args, Func<string?, bool, bool, string?> inspect)
    {
        var search = op is "rg" or "grep" or "findstr" or "select-string" or "sls";
        var pattern = search && !args.Contains("--files") && !args.Contains("-Pattern", StringComparer.OrdinalIgnoreCase);
        var pathsOnly = false;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!pathsOnly && arg == "--") { pathsOnly = true; continue; }
            if (!pathsOnly && arg.StartsWith('-'))
            {
                if (search && arg.Equals("-Pattern", StringComparison.OrdinalIgnoreCase))
                {
                    if (++i == args.Length) return Invalid;
                    continue;
                }
                // Options that load programs, redirect output, follow links or change the execution root.
                if (Regex.IsMatch(arg, @"^--?(?:pre|pre-glob|follow|hidden|no-ignore|ignore-file|files-from|config|prefix|cwd|dir|exec|eval|require|import|loader|plugin|script-shell|userconfig|globalconfig|output|logger|settings|source|runtimeconfig|workingdirectory|outvariable|stream|literaloutput|encodedcommand|command)(?:=|:|$)", Rules))
                    return Dangerous;
                if (op is "rg" or "grep")
                {
                    if (arg == "--file" || arg.StartsWith("--file=", StringComparison.Ordinal) ||
                        Regex.IsMatch(arg, @"^-[a-zA-Z]*[Luf]", RegexOptions.CultureInvariant)) return Dangerous;
                    if (arg is "-g" or "--glob" or "--iglob" or "-t" or "--type" or "-T" or "--type-not" or
                        "-C" or "-A" or "-B" or "-m" or "--max-count" or "--max-depth")
                    {
                        if (++i == args.Length) return Invalid;
                        continue;
                    }
                    if (arg is "-e" or "--regexp") pattern = true;
                }
                if (op == "dotnet" && (arg is "-o" or "-s" or "-l" || arg.StartsWith("-p:", StringComparison.OrdinalIgnoreCase)))
                    return Dangerous;
                if (op == "dotnet" && arg == "--filter")
                {
                    if (++i == args.Length || !Regex.IsMatch(args[i], @"^[\w.~=!|&()+, -]+$", Rules)) return Invalid;
                    continue;
                }
                if (arg is "--artifacts-path" or "--results-directory")
                {
                    if (++i == args.Length) return Invalid;
                    if (inspect(args[i], true, true) is { } error) return error;
                    continue;
                }
                if (arg.Contains('/') || arg.Contains('\\') || arg.Contains(':')) return Invalid;
                continue;
            }
            if (pattern) { pattern = false; continue; }
            foreach (var path in arg.Split(',', StringSplitOptions.RemoveEmptyEntries))
                if (inspect(path, false, true) is { } error) return error;
        }
        return null;
    }
}
