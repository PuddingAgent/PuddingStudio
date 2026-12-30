using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using PuddingCode.Diagnostics;
using PuddingCode.Security;
using PuddingNode.Protocol.V1;

namespace PuddingNode.Agent.Tests;

[CollectionDefinition("process", DisableParallelization = true)]
public sealed class ProcessCollection;

[Collection("process")]
[Trait("Component", "PuddingNode.Agent")]
public sealed class ExecutionTests : IAsyncLifetime
{
    private readonly string _dir = Directory.CreateTempSubdirectory("node-runtime-").FullName;
    private readonly NodeEgressGuard _guard = new(new OutboundPolicyRuntime
    {
        LocalUnicastAddresses = () => new HashSet<IPAddress>(),
        DnsResolver = (host, _) => ValueTask.FromResult<IPAddress[]>(host == "public.test"
            ? [IPAddress.Parse("8.8.8.8")] : [IPAddress.Parse("8.8.8.8"), IPAddress.Parse("169.254.169.254")])
    });
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync()
    {
        await _guard.DisposeAsync();
        _timeout.Dispose();
        if (OperatingSystem.IsWindows())
            foreach (var file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_dir, true);
    }

    [Theory]
    [InlineData("https://169.254.169.254/")]
    [InlineData("https://100.100.100.200/")]
    [InlineData("https://[::ffff:169.254.169.254]/")]
    [InlineData("https://[fd00:ec2::254]/")]
    [InlineData("https://mixed.test/")]
    [InlineData("https://public.test:8199/")]
    [InlineData("https://10.0.0.1/")]
    [InlineData("https://localhost/")]
    [InlineData("http://public.test/")]
    public async Task GuardRejectsForbiddenTargets(string url) =>
        await Assert.ThrowsAsync<OutboundAddressBlockedException>(() => _guard.ResolveAsync(new(url), default));

    [Fact]
    public async Task AllowedPublicDnsAndChildProxyAreConsistent()
    {
        Assert.Equal(IPAddress.Parse("8.8.8.8"), Assert.Single(await _guard.ResolveAsync(new("https://public.test"), default)));
        var info = new ProcessStartInfo();
        _guard.Apply(info);
        Assert.Equal(_guard.Proxy, info.Environment["HTTP_PROXY"]);
        Assert.Equal(_guard.Proxy, info.Environment["https_proxy"]);
        Assert.Equal("", info.Environment["NO_PROXY"]);
        using var http = new HttpClient(new SocketsHttpHandler { Proxy = new WebProxy(_guard.Proxy) });
        // The .test domain resolves only inside the fixture. No external address is contacted.
        using var response = await http.GetAsync("http://mixed.test", _timeout.Token);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync("https://mixed.test", _timeout.Token));
        Assert.Contains("403", error.Message);
    }

    [Fact]
    public async Task HttpModelPostWithBodyIsRejectedWithoutWaitingForTimeoutOrContactingModel()
    {
        using var model = new TcpListener(IPAddress.Loopback, 0);
        model.Start();
        var denials = new List<EgressDenial>();
        await using var operation = _guard.ForOperation(denials.Add);
        var proxy = new Uri(operation.Proxy);
        using var client = new TcpClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        await client.ConnectAsync(proxy.Host, proxy.Port, deadline.Token);
        using var stream = client.GetStream();
        var request = $"POST http://{model.LocalEndpoint}/v1/responses HTTP/1.1\r\n" +
            $"Host: {model.LocalEndpoint}\r\nContent-Length: 2\r\n\r\n{{}}";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), deadline.Token);
        using var reader = new StreamReader(stream);
        Assert.Equal("HTTP/1.1 403 Forbidden", await reader.ReadLineAsync(deadline.Token));
        Assert.False(model.Pending());
        var denial = Assert.Single(denials);
        Assert.Equal("proxy_connect_required", denial.Rule);
        Assert.Equal((uint)((IPEndPoint)model.LocalEndpoint).Port, denial.Port);
    }

    [Fact]
    public async Task ConcurrentProxyListenersKeepTunnelPolicyAndHttpRejectionsSeparate()
    {
        var first = new List<EgressDenial>();
        var second = new List<EgressDenial>();
        await using var connect = _guard.ForOperation(first.Add);
        await using var plain = _guard.ForOperation(second.Add);
        using var https = new HttpClient(new SocketsHttpHandler { Proxy = new WebProxy(connect.Proxy) });
        using var http = new HttpClient(new SocketsHttpHandler { Proxy = new WebProxy(plain.Proxy) });
        var tunnel = Assert.ThrowsAsync<HttpRequestException>(() => https.GetAsync("https://mixed.test", _timeout.Token));
        using var response = await http.GetAsync("http://mixed.test/marker?private=yes", _timeout.Token);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("403", (await tunnel).Message);
        var policy = Assert.Single(first);
        var protocol = Assert.Single(second);
        Assert.Equal("cloud_metadata_blocked", policy.Rule);
        Assert.Equal("proxy_connect_required", protocol.Rule);
        Assert.Equal((443u, 80u), (policy.Port, protocol.Port));
        Assert.Equal(policy.HostFingerprint, protocol.HostFingerprint);
        Assert.DoesNotContain("marker", protocol.ToString());
    }

    [Fact]
    public async Task ShellDefaultsToMinimalEnvironmentAndRejectsExternalOverrides()
    {
        var executor = new NodeExecutor(_dir, _guard);
        const string key = "PUDDING_SECRET_TEST";
        var previous = Environment.GetEnvironmentVariable(key);
        string command = OperatingSystem.IsWindows() ? "if defined PUDDING_SECRET_TEST (exit /b 9) else (echo ok)" :
            "test -z \"$PUDDING_SECRET_TEST\" && echo ok";
        try
        {
            Environment.SetEnvironmentVariable(key, "fixture");
            using var output = new MemoryStream();
            Assert.Equal(0, await executor.ExecuteAsync(Calls.Call("run_command", new { command }),
                (_, bytes) => output.Write(bytes.Span), _timeout.Token));
            Assert.Equal("ok", Encoding.UTF8.GetString(output.ToArray()).Trim());
            await Assert.ThrowsAsync<InvalidDataException>(() => executor.ExecuteAsync(
                Calls.Call("run_command", new { command, env = new { PATH = "invalid" } }), (_, _) => { }, default));
        }
        finally { Environment.SetEnvironmentVariable(key, previous); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DetachedChildIsReapedOnStopAndNormalExit(bool stop)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var group = new ProcessGroup(_dir, "/bin/sh",
            ["-c", "setsid /bin/sh -c 'echo $$; exec sleep 30' & " + (stop ? "wait" : "sleep 0.3")], _guard);
        using var reader = new StreamReader(group.Output);
        var pid = int.Parse((await reader.ReadLineAsync(_timeout.Token))!);
        if (stop) group.Stop();
        else await group.WaitAsync(_timeout.Token);
        Assert.False(Directory.Exists($"/proc/{pid}"));
    }

    [Fact]
    public async Task StopReapsGrandchild()
    {
        if (OperatingSystem.IsWindows())
        {
            // The grandchild holds the inherited stdout handle for up to a minute.
            using var tree = new ProcessGroup(_dir, Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                ["/d", "/c", "ping -n 60 127.0.0.1"], _guard);
            using var pipe = new StreamReader(tree.Output);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Assert.Contains("127.0.0.1", await ReadHeader());
            tree.Stop();
            await pipe.ReadToEndAsync(deadline.Token);
            return;

            async Task<string> ReadHeader()
            {
                while (await pipe.ReadLineAsync(deadline.Token) is { } line)
                    if (line.Contains("127.0.0.1")) return line;
                throw new EndOfStreamException();
            }
        }
        using var group = new ProcessGroup(_dir, "/bin/sh", ["-c", "sleep 60 & echo $!; wait"], _guard);
        group.Input.Close();
        using var reader = new StreamReader(group.Output);
        int pid = int.Parse((await reader.ReadLineAsync(_timeout.Token))!);
        using var grandchild = Process.GetProcessById(pid);
        Assert.False(grandchild.HasExited);
        group.Stop();
        await grandchild.WaitForExitAsync(_timeout.Token);
        Assert.True(grandchild.HasExited);
    }

    private async Task<string> CreateRepositoryAsync()
    {
        var cwd = new Workspace(_dir, Calls.Lease).Resolve(".");
        async Task Git(params string[] args)
        {
            var info = new ProcessStartInfo("git") { WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true };
            foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
                info.Environment.Remove(key);
            info.Environment["GIT_CONFIG_GLOBAL"] = info.Environment["GIT_CONFIG_SYSTEM"] = "/dev/null";
            foreach (var arg in args) info.ArgumentList.Add(arg);
            using var p = Process.Start(info)!;
            await p.WaitForExitAsync(_timeout.Token);
            Assert.Equal(0, p.ExitCode);
        }
        await Git("init", "--quiet");
        await Git("config", "user.name", "Test");
        await Git("config", "user.email", "test@example.invalid");
        await Git("config", "commit.gpgSign", "false");
        var path = Path.Combine(cwd, "one.txt");
        File.WriteAllText(path, "before\n");
        await Git("add", "one.txt");
        return cwd;
    }

    private async Task<string> InvokeGitAsync(string tool, string? action = null)
    {
        var exec = new NodeExecutor(_dir, _guard);
        using var output = new MemoryStream();
        int code = await exec.ExecuteAsync(Calls.Call(tool, new { action, message = "node fixture" }),
            (_, bytes) => { lock (output) output.Write(bytes.Span); }, _timeout.Token);
        var text = System.Text.Encoding.UTF8.GetString(output.ToArray());
        Assert.True(code == 0, text);
        return text;
    }

    [Fact]
    public async Task GitStatusDiffAndCommitInIsolatedRepository()
    {
        var cwd = await CreateRepositoryAsync();
        File.AppendAllText(Path.Combine(cwd, ".git", "config"),
            "\n[remote \"origin\"]\n url = https://public.test/repo\n fetch = +refs/heads/*:refs/remotes/origin/*\n" +
            "[branch \"test.1\"]\n remote = origin\n merge = refs/heads/test.1\n");
        Assert.Contains("one.txt", await InvokeGitAsync("git.status"));
        await InvokeGitAsync("git.commit");
        File.WriteAllText(Path.Combine(cwd, "one.txt"), "after\n");
        Assert.Contains("+after", await InvokeGitAsync("git.diff"));
    }

    [Theory]
    [InlineData("status", "")]
    [InlineData("diff", "")]
    [InlineData("commit", "")]
    [InlineData("push", "https")]
    [InlineData("config", "")]
    [InlineData("--version", "")]
    public void GitCommandsPinSettingsAndLimitProtocols(string command, string protocols)
    {
        var git = new NodeGitCommand([command], _dir, _guard.Proxy);
        var info = new ProcessStartInfo();
        _guard.Apply(info);
        git.ApplyEnvironment(info);
        Assert.Equal("/dev/null", info.Environment["GIT_CONFIG_GLOBAL"]);
        Assert.Equal("/dev/null", info.Environment["GIT_CONFIG_SYSTEM"]);
        Assert.Equal("0", info.Environment["GIT_TERMINAL_PROMPT"]);
        Assert.Equal(protocols, info.Environment["GIT_ALLOW_PROTOCOL"]);
        Assert.Equal("--no-pager", git.Arguments[0]);
        Assert.Equal(command, git.Arguments[^1]);
        foreach (string setting in new[] { "core.hooksPath=/dev/null", "core.fsmonitor=false", "core.pager=cat",
            "core.sshCommand=false", "credential.helper=", "core.askPass=", "http.proxy=" + _guard.Proxy })
        {
            int index = Array.IndexOf(git.Arguments, setting);
            Assert.True(index > 0 && git.Arguments[index - 1] == "-c", setting);
        }
    }

    [Fact]
    public async Task GitRebindStatusAndCommitDoNotRunRepositoryMonitorOrHooks()
    {
        var git = Path.Combine(await CreateRepositoryAsync(), ".git");
        Directory.CreateDirectory(Path.Combine(git, "hooks"));
        foreach (string name in new[] { "monitor", "post-index-change", "pre-commit" })
        {
            var path = Path.Combine(git, "hooks", name);
            File.WriteAllText(path, $"#!/bin/sh\necho called > .git/{name}.called\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        File.AppendAllText(Path.Combine(git, "config"),
            "\n[core]\n fsmonitor = .git/hooks/monitor\n hooksPath = .git/hooks\n");

        // RemoteNode.GitCleanAsync calls the generic action, not the git.status alias.
        Assert.Contains("one.txt", await InvokeGitAsync("git", "status"));
        Assert.Empty(Directory.GetFiles(git, "*.called"));
        await InvokeGitAsync("git.commit");
        Assert.Empty(Directory.GetFiles(git, "*.called"));
        Assert.Empty(await InvokeGitAsync("git", "status"));
    }

    [Theory]
    [InlineData("git.status", "[FiLtEr \"custom.driver\"]\n ClEaN = false")]
    [InlineData("git.diff", "[filter \"custom\"]\n smudge = false")]
    [InlineData("git.commit", "[filter \"custom\"]\n process = false")]
    [InlineData("git.status", "[include]\n path = extra.config")]
    [InlineData("git.status", "[includeIf \"gitdir:**\"]\n path = extra.config")]
    [InlineData("git.status", "[hook \"custom\"]\n command = false")]
    [InlineData("git.status", "[extensions]\n worktreeConfig = true")]
    [InlineData("git.status", "[credential \"https://public.test\"]\n helper = false")]
    [InlineData("git.status", "[http \"https://public.test\"]\n proxy = ")]
    [InlineData("git.status", "[url \"https://mirror.invalid/\"]\n insteadOf = https://public.test/")]
    [InlineData("git.status", "[unterminated")]
    public async Task GitRefusesUnsafeOrUnreadableConfigBeforeEmittingOutput(string tool, string config)
    {
        var cwd = await CreateRepositoryAsync();
        File.AppendAllText(Path.Combine(cwd, ".git", "config"), "\n" + config + "\n");
        var call = Calls.Call(tool, new { message = "node fixture" });
        var exec = new NodeExecutor(_dir, _guard);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => exec.ExecuteAsync(call,
            (_, _) => Assert.Fail("Repository configuration must stay private"), _timeout.Token));
    }

    [Fact]
    public async Task GitPushChecksLocalConfigAfterValidatingHttpsRemote()
    {
        var cwd = await CreateRepositoryAsync();
        File.AppendAllText(Path.Combine(cwd, ".git", "config"), "\n[url \"https://mirror.invalid/\"]\n pushInsteadOf = https://public.test/\n");
        var call = Calls.Call("git", new { action = "push", url = "https://public.test/repo", branch = "agent/test" });
        var exec = new NodeExecutor(_dir, _guard);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => exec.ExecuteAsync(call, (_, _) => { }, _timeout.Token));
    }

    [Fact]
    public async Task GitRejectsRedirectedCommonDirectory()
    {
        var cwd = await CreateRepositoryAsync();
        File.WriteAllText(Path.Combine(cwd, ".git", "commondir"), ".\n");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => InvokeGitAsync("git", "status"));
    }

    [Fact]
    public async Task GitIgnoresInheritedConfigAndIndex()
    {
        var cwd = await CreateRepositoryAsync();
        string invalid = Path.Combine(_dir, "invalid.config");
        File.WriteAllText(invalid, "[unterminated\n");
        var variables = new Dictionary<string, string>
        {
            ["GIT_CONFIG_GLOBAL"] = invalid, ["GIT_CONFIG_SYSTEM"] = invalid,
            ["GIT_INDEX_FILE"] = Path.Combine(cwd, ".git", "other-index"),
            ["GIT_CONFIG_COUNT"] = "invalid"
        };
        var original = variables.Keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var (key, value) in variables) Environment.SetEnvironmentVariable(key, value);
            Assert.Contains("A  one.txt", await InvokeGitAsync("git.status"));
            foreach (var (key, value) in variables) Assert.Equal(value, Environment.GetEnvironmentVariable(key));
        }
        finally
        {
            foreach (var (key, value) in original) Environment.SetEnvironmentVariable(key, value);
        }
    }

    [Theory]
    [InlineData("http://public.test:443/repo")]
    [InlineData("ssh://public.test:443/repo")]
    [InlineData("https://user@public.test/repo")]
    [InlineData("https://public.test:8443/repo")]
    [InlineData("https://public.test/repo?query")]
    [InlineData("https://public.test/repo#fragment")]
    public async Task GitPushRejectsUnsupportedRemoteBeforeOutboundPolicy(string url)
    {
        var exec = new NodeExecutor(_dir, _guard);
        var call = Calls.Call("git.push", new { url, branch = "agent/test" });
        var denials = new List<EgressDenial>();
        var error = await Assert.ThrowsAsync<OutboundAddressBlockedException>(() =>
            exec.ExecuteAsync(call, (_, _) => { }, _timeout.Token, denials.Add));
        Assert.Equal("Unsupported remote", error.Message);
        var denial = Assert.Single(denials);
        Assert.Equal("git_remote_format", denial.Rule);
        Assert.False(denial.Proxy);
    }

    [Fact]
    public async Task ResidentCliHasVersionAndHandleWithDuplexStdio()
    {
        string? old = Environment.GetEnvironmentVariable("PATH");
        string fake = Path.Combine(_dir, OperatingSystem.IsWindows() ? "codex.cmd" : "codex");
        if (OperatingSystem.IsWindows())
            File.WriteAllText(fake, "@echo off\r\nif \"%1\"==\"--version\" (echo codex 1.2.3& exit /b 0)\r\n:loop\r\nset /p msg=\r\necho %msg%\r\ngoto loop\r\n");
        else
        {
            File.WriteAllText(fake, "#!/bin/sh\nif [ \"$1\" = --version ]; then echo codex 1.2.3; exit; fi\nwhile read msg; do echo \"$msg\"; done\n");
            File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_timeout.Token);
        var executor = new NodeExecutor(_dir, _guard);
        var frames = Channel.CreateUnbounded<(OutputKind Kind, byte[] Bytes)>();
        void Emit(OutputKind kind, ReadOnlyMemory<byte> bytes) => frames.Writer.TryWrite((kind, bytes.ToArray()));
        try
        {
            Environment.SetEnvironmentVariable("PATH", _dir + Path.PathSeparator + old);
            var facts = await executor.ProbeAsync(cancel.Token);
            Assert.Contains(facts, c => c.Key == "cli.codex.version" && c.Value == "1.2.3");
            Assert.Contains(facts, c => c.Key == "arch" && c.Value == "x64");
            var live = executor.ExecuteAsync(Calls.Call("cli.start", new { driver = "codex" }), Emit, cancel.Token);
            try
            {
                var announced = await frames.Reader.ReadAsync(cancel.Token);
                Assert.Equal(OutputKind.CliEvent, announced.Kind);
                var handle = JsonSerializer.Deserialize<JsonElement>(announced.Bytes).GetProperty("handle").GetString();
                var wrong = Calls.Call("cli.write", new { handle, data = "no\n" });
                wrong.Lease.LeaseId = "wrong";
                await Assert.ThrowsAsync<InvalidDataException>(() => executor.ExecuteAsync(wrong, Emit, cancel.Token));
                foreach (string text in new[] { "one", "two" })
                {
                    Assert.Equal(0, await executor.ExecuteAsync(Calls.Call("cli.write", new { handle, data = text + "\n" }), Emit, cancel.Token));
                    var reply = await frames.Reader.ReadAsync(cancel.Token);
                    Assert.Equal(OutputKind.Stdout, reply.Kind);
                    Assert.Equal(text, System.Text.Encoding.UTF8.GetString(reply.Bytes).Trim());
                }
                await executor.ExecuteAsync(Calls.Call("cli.stop", new { handle }), Emit, cancel.Token);
                await live;
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    executor.ExecuteAsync(Calls.Call("cli.stop", new { handle }), Emit, cancel.Token));
            }
            finally
            {
                await cancel.CancelAsync();
                try { await live; } catch (OperationCanceledException) { }
            }
        }
        finally { Environment.SetEnvironmentVariable("PATH", old); }
    }

    [Fact]
    public void DistinctServiceNamesLocksAndLogs()
    {
        using var a = new NodeHome(Path.Combine(_dir, "a"));
        using var b = new NodeHome(Path.Combine(_dir, "b"));
        Assert.Throws<IOException>(() => new NodeHome(a.Root));
        Assert.NotEqual(a.ServiceName, b.ServiceName);
        a.Log("connected");
        Assert.Single(Directory.GetFiles(a.Root, "*.log"));
        Assert.Empty(Directory.GetFiles(b.Root, "*.log"));
    }

    [Fact]
    public void AgentIsHostFree()
    {
        var names = typeof(NodeEngine).Assembly.GetReferencedAssemblies().Select(n => n.Name!)
            .Where(n => n.StartsWith("Pudding", StringComparison.OrdinalIgnoreCase)).Order().ToArray();
        Assert.Equal(["PuddingExecution.Contracts", "PuddingGrep", "PuddingNode.Protocol"], names);
        var closure = Pudding.TestCommon.ProductionBoundaryVerifier.ReadDependencies(
            "Source/PuddingNode.Agent/PuddingNode.Agent.csproj", typeof(NodeEngine).Assembly,
            Path.ChangeExtension(GetType().Assembly.Location, ".deps.json"));
        Assert.Equal(names, closure.Where(n => n.StartsWith("Pudding", StringComparison.OrdinalIgnoreCase)).Order());
    }
}
