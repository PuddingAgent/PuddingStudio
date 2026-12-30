using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using PuddingNode.Protocol.V1;

namespace PuddingNode.Agent;

internal delegate void Emit(OutputKind kind, ReadOnlyMemory<byte> bytes);

internal sealed partial class NodeExecutor(string dataDir, NodeEgressGuard guard)
{
    private sealed record Handle(ProcessGroup Process, Lease Lease, string Driver, DateTimeOffset Started)
    {
        public SemaphoreSlim Writer { get; } = new(1);
    }
    private readonly ConcurrentDictionary<string, Handle> _handles = new();

    public async Task<int> ExecuteAsync(ToolCall call, Emit emit, CancellationToken ct,
        Action<EgressDenial>? denied = null)
    {
        ct.ThrowIfCancellationRequested();
        using var json = JsonDocument.Parse(call.Arguments.Memory);
        var args = json.RootElement;
        string? Get(string name) => args.TryGetProperty(name, out var v) ? v.GetString() : null;
        string Need(string name) => Get(name) ?? throw new InvalidDataException(name);
        byte[] Data() => Get("base64") is { } encoded ? Convert.FromBase64String(encoded)
            : Encoding.UTF8.GetBytes(Need("data"));
        var space = new Workspace(dataDir, call.Lease);
        var cwd = space.Resolve(Get("cwd") ?? ".");
        await using var scoped = denied != null && call.Tool is
            "run_command" or "git" or "git.status" or "git.diff" or "git.commit" or "git.push" or "cli.start"
            ? guard.ForOperation(denied) : null;
        var proxy = scoped ?? guard;
        switch (call.Tool)
        {
            case "file.read" or "read_file":
                emit(OutputKind.Stdout, await space.ReadAsync(Need("path"), ct));
                break;
            case "file.write" or "write_file":
                await space.WriteAsync(Need("path"), Data(), ct);
                break;
            case "file.list" or "list_directory" or "file.search" or "find_files":
                var pattern = call.Tool is "file.search" or "find_files" ? Need("pattern") : null;
                emit(OutputKind.Stdout, JsonSerializer.SerializeToUtf8Bytes(space.List(Get("path") ?? ".", pattern, ct)));
                break;
            case "file.grep":
                emit(OutputKind.Stdout, await NodeGrep.SearchAsync(space, Get("path") ?? ".", Need("pattern"), ct));
                break;
            case "run_command":
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    if (args.TryGetProperty("timeoutMs", out var limit))
                        timeout.CancelAfter(Math.Clamp(limit.GetInt32(), 1, 900000));
                    var shell = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh";
                    string[] options = OperatingSystem.IsWindows() ? ["/d", "/s", "/c", Need("command")] : ["-c", Need("command")];
                    var env = args.TryGetProperty("env", out var vars)
                        ? vars.Deserialize<Dictionary<string, string>>() ?? throw new InvalidDataException() : null;
                    return await RunAsync(cwd, shell, options, emit, timeout.Token, proxy, environment: env);
                }
            case "git" or "git.status" or "git.diff" or "git.commit" or "git.push":
                var verb = call.Tool == "git" ? Need("action") : call.Tool[4..];
                string[] gitArgs = verb switch
                {
                    "status" => ["status", "--porcelain=v1"],
                    "diff" => ["diff", "--no-ext-diff", "--no-textconv"],
                    "commit" => ["commit", "-m", Need("message")],
                    "push" => await PushArgsAsync(Need("url"), Need("branch"), proxy, ct),
                    _ => throw new InvalidDataException()
                };
                var repo = space.Repository(Get("cwd") ?? ".");
                return await RunGitAsync(cwd, repo, gitArgs, emit, ct, proxy);
            case "cli.session.open" or "cli.session.send" or "cli.session.cancel" or "cli.session.close":
                await SessionAsync(call, args, cwd, emit, ct);
                break;
            case "cli.start":
                string driver = Need("driver");
                if (driver is not ("codex" or "agy")) throw new InvalidDataException();
                string[] argv = args.TryGetProperty("args", out var list)
                    ? list.EnumerateArray().Select(v => v.GetString() ?? throw new InvalidDataException()).ToArray()
                    : driver == "codex" ? ["app-server"] : [];
                return await RunAsync(cwd, driver, argv, emit, ct, proxy, call.Lease);
            case "cli.write" or "cli.stop":
                if (!_handles.TryGetValue(Need("handle"), out var handle) || !handle.Lease.Equals(call.Lease))
                    throw new InvalidDataException();
                if (call.Tool == "cli.stop") handle.Process.Stop();
                else
                {
                    var input = Data();
                    if (input.Length > 65536) throw new LimitException();
                    await handle.Writer.WaitAsync(ct);
                    try
                    {
                        await handle.Process.Input.WriteAsync(input, ct);
                        await handle.Process.Input.FlushAsync(ct);
                    }
                    finally { handle.Writer.Release(); }
                }
                break;
            default: throw new InvalidDataException();
        }
        return 0;
    }

    private async Task<int> RunGitAsync(string cwd, string repo, string[] command, Emit emit,
        CancellationToken ct, NodeEgressGuard proxy)
    {
        string gitDir = Path.Combine(repo, ".git");
        string config = Path.Combine(gitDir, "config");
        if (File.Exists(Path.Combine(gitDir, "commondir")) ||
            (File.GetAttributes(config) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new UnauthorizedAccessException();

        // Keep the config open through execution to prevent replacement on Windows.
        using var file = File.Open(config, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length > Workspace.MaxFile) throw new LimitException();

        // Git has no wildcard -c override for filter.<driver>.* or hook.<name>.*.
        // Parse only this file, from outside the slot. Never forward config names, values or diagnostics.
        using var names = new MemoryStream();
        int exit = await RunAsync(dataDir, "git",
            ["config", "--file", config, "--no-includes", "--null", "--name-only", "--list"],
            (kind, bytes) =>
            {
                if (kind != OutputKind.Stdout) return;
                if (names.Length + bytes.Length > Workspace.MaxFile) throw new LimitException();
                names.Write(bytes.Span);
            }, ct, proxy);
        if (exit != 0 || Encoding.UTF8.GetString(names.ToArray()).Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Any(key => !NodeGitCommand.AllowsKey(key)))
            throw new UnauthorizedAccessException();

        return await RunAsync(cwd, "git", command, emit, ct, proxy, repository: repo);
    }

    private static async Task<string[]> PushArgsAsync(string url, string branch, NodeEgressGuard proxy, CancellationToken ct)
    {
        if (branch.Length is 0 or > 200 || branch.StartsWith('-') ||
            branch.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('/' or '.' or '_' or '-')))
            throw new InvalidDataException();
        var uri = new Uri(url, UriKind.Absolute);
        await proxy.CheckGitRemoteAsync(uri, ct);
        return ["push", "--", uri.AbsoluteUri, "HEAD:refs/heads/" + branch];
    }

    private static (string Path, string[] Args) Locate(string name, string[] args)
    {
        if (Path.IsPathFullyQualified(name)) return (name, args);
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (!Path.IsPathFullyQualified(dir)) continue;
            var path = Path.Combine(dir, name);
            if (!OperatingSystem.IsWindows())
            {
                if (File.Exists(path)) return (path, args);
                continue;
            }
            if (File.Exists(path + ".exe")) return (path + ".exe", args);
            // npm-generated .cmd shims. Keep shell syntax out of the driver arguments.
            if (File.Exists(path + ".cmd") && !path.Any("&|<>^%!()\"".Contains) &&
                args.All(a => a.Length > 0 && a.All(c => char.IsAsciiLetterOrDigit(c) || "-./_=:+".Contains(c))))
                return (Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/d", "/c", path + ".cmd", .. args]);
        }
        throw new FileNotFoundException(name);
    }

    private async Task<int> RunAsync(string cwd, string name, string[] args, Emit emit,
        CancellationToken ct, NodeEgressGuard proxy, Lease? cli = null, string? repository = null,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        ct.ThrowIfCancellationRequested();
        var gitCommand = name == "git" ? new NodeGitCommand(args, repository, proxy.Proxy) : null;
        var command = Locate(name, gitCommand?.Arguments ?? args);
        using var group = new ProcessGroup(cwd, command.Path, command.Args, proxy, environment, gitCommand);
        var key = Guid.NewGuid().ToString("N");
        try
        {
            if (cli != null)
            {
                _handles[key] = new(group, cli, name, DateTimeOffset.UtcNow);
                emit(OutputKind.CliEvent, JsonSerializer.SerializeToUtf8Bytes(new { handle = key, driver = name }));
            }
            else group.Input.Close();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            async Task PumpAsync(Stream stream, OutputKind kind)
            {
                var buffer = new byte[16384];
                try
                {
                    int count;
                    while ((count = await stream.ReadAsync(buffer, stop.Token)) > 0)
                        emit(kind, buffer.AsMemory(0, count));
                }
                catch { await stop.CancelAsync(); throw; }
            }

            var exit = group.WaitAsync(stop.Token);
            await Task.WhenAll(PumpAsync(group.Output, OutputKind.Stdout), PumpAsync(group.Error, OutputKind.Stderr), exit);
            return await exit;
        }
        finally { _handles.TryRemove(key, out _); }
    }

    public async Task<Capability[]> ProbeAsync(CancellationToken ct)
    {
        List<Capability> facts = [];
        void Add(string key, string value) => facts.Add(new() { Key = key, Value = value });
        Add("os", OperatingSystem.IsWindows() ? "windows" : "linux");
        Add("arch", RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant());
        Add("shell", OperatingSystem.IsWindows() ? "cmd" : "sh");
        Add("egress_enforcement", "advisory");
        Add("daemon.version", NodeMetricsSampler.Version);
        // Four bounded batches leave headroom for a 40s control-plane reprobe.
        var names = NodeTools.Shells.Concat(["rg", "git", "dotnet", "node", "python", "codex", "agy"]);
        foreach (var batch in names.Chunk(3))
        {
            var results = await Task.WhenAll(batch.Select(name => ProbeToolAsync(name, ct)));
            foreach (var result in results) facts.AddRange(result);
        }
        return facts.ToArray();
    }

    private async Task<Capability[]> ProbeToolAsync(string name, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var output = new MemoryStream();
        try
        {
            ct.ThrowIfCancellationRequested();
            string[] args = name switch
            {
                "cmd" => ["/d", "/s", "/c", "exit 0"],
                "powershell" or "pwsh" => ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", "exit 0"],
                "sh" or "bash" => ["-c", "exit 0"],
                _ => ["--version"]
            };
            int code = await RunAsync(AppContext.BaseDirectory, name, args, (_, bytes) =>
            {
                lock (output)
                {
                    if (output.Length + bytes.Length > 8192) throw new LimitException();
                    output.Write(bytes.Span);
                }
            }, timeout.Token, guard);
            if (code != 0) return [];
            var key = (NodeTools.Shells.Contains(name) ? "shell." : name is "codex" or "agy" ? "cli." : "tool.") + name;
            var present = new Capability { Key = key, Value = "true" };
            if (NodeTools.Shells.Contains(name) || name == "rg") return [present];
            var version = System.Text.RegularExpressions.Regex.Match(Encoding.UTF8.GetString(output.ToArray()),
                @"\b\d+(\.\d+){1,3}").Value;
            return version.Length is > 0 and <= 64 ? [present, new() { Key = key + ".version", Value = version }] : [present];
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return []; } // missing or unusable tool
    }
}
