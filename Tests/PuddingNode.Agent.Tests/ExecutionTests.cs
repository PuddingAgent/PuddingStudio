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
        var proxy = new Uri(_guard.Proxy);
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

    [Fact]
    public async Task GitStatusDiffAndCommitInIsolatedRepository()
    {
        var cwd = new Workspace(_dir, Calls.Lease).Resolve(".");
        async Task Git(params string[] args)
        {
            var info = new ProcessStartInfo("git") { WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true };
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
        var exec = new NodeExecutor(_dir, _guard);
        using var output = new MemoryStream();
        async Task<string> Invoke(string verb)
        {
            output.SetLength(0);
            int code = await exec.ExecuteAsync(Calls.Call(verb, new { message = "node fixture" }),
                (_, bytes) => { lock (output) output.Write(bytes.Span); }, _timeout.Token);
            var text = System.Text.Encoding.UTF8.GetString(output.ToArray());
            Assert.True(code == 0, text);
            return text;
        }
        Assert.Contains("one.txt", await Invoke("git.status"));
        await Invoke("git.commit");
        File.WriteAllText(path, "after\n");
        Assert.Contains("+after", await Invoke("git.diff"));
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
        Assert.Equal(["PuddingExecution.Contracts", "PuddingNode.Protocol"], names);
    }
}
