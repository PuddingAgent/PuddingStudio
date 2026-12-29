#:project ../Source/PuddingHost/PuddingHost.csproj
#:property TargetFramework=net10.0
#:property PublishAot=false

// Run against a freshly built test node only. Never read or restart the installed Core.
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingAgent.Services;
using PuddingCode.Configuration;
using PuddingCode.Runtime;
using PuddingExecution.Contracts;
using PuddingNode.Control;
using PuddingRuntime.Services.Tools;
using Wire = PuddingNode.Protocol.V1;

if (args.Length != 1 || !File.Exists(args[0]))
{
    Console.Error.WriteLine("Supply the path to the test build of pudding-noded.");
    return 2;
}

const string workspace = "restart", agent = "worker";
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(105));
var ct = timeout.Token;
var root = Directory.CreateTempSubdirectory("node-restart-");
var paths = PuddingDataPaths.FromRoot(root.FullName);
var home = Path.Combine(root.FullName, "node");
using var probe = new TcpListener(IPAddress.Loopback, 0);
probe.Start();
var port = ((IPEndPoint)probe.LocalEndpoint).Port;
probe.Stop();
IHost? host = null;
NodeControl Control() => host!.Services.GetRequiredService<NodeControl>();

async Task RestartAsync(bool enabled)
{
    if (host != null)
    {
        await host.StopAsync(TimeSpan.FromSeconds(2));
        await ((IAsyncDisposable)host).DisposeAsync();
        host = null;
    }
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
    builder.Logging.ClearProviders();
    builder.Configuration["Execution:DistributedNodes:Enabled"] = enabled.ToString();
    builder.Configuration["Execution:DistributedNodes:ListenAddress"] = "127.0.0.1";
    builder.Configuration["Execution:DistributedNodes:Port"] = port.ToString();
    // This isolated restart probe only listens on loopback. Both ends opt in to h2c.
    builder.Configuration["Execution:DistributedNodes:Transport"] = "plain";
    builder.Configuration["Execution:DistributedNodes:AllowPlain"] = "true";
    builder.Services.AddDistributedNodes(builder.Configuration, paths);
    host = builder.Build();
    await host.StartAsync(ct);
}

async Task<NodeView> OnlineAsync()
{
    using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
    limit.CancelAfter(TimeSpan.FromSeconds(30));
    while (true)
    {
        if (Control().List(workspace) is [{ State: "Online" } current]) return current;
        await Task.Delay(30, limit.Token);
    }
}

static string Summary(byte[] bytes) =>
    $"lines={bytes.Count(c => c == '\n')} sha256={Convert.ToHexString(SHA256.HashData(bytes))}";

Process? node = null;
try
{
    await RestartAsync(true);
    var start = new ProcessStartInfo(Path.GetFullPath(args[0]))
    {
        UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root.FullName,
        RedirectStandardInput = true,
        ArgumentList = { "--endpoint", host!.Services.GetRequiredService<NodeEndpoint>().Url,
            "--transport", "plain", "--token-stdin", "--data-dir", home }
    };
    node = Process.Start(start)!;
    await node.StandardInput.WriteLineAsync(Convert.ToBase64String(Control().Invite(workspace).Token));
    node.StandardInput.Close();
    var first = await OnlineAsync();
    Control().BindNew(workspace, agent, new(Guid.Parse(first.NodeId)));

    // The reference file is independent of the stream. Both use the platform's newline.
    var command = OperatingSystem.IsWindows()
        ? """powershell.exe -NoProfile -NonInteractive -Command "Add-Content count.txt once; 1..24 | ForEach-Object { $line = 'row-{0:D2}' -f $_; Add-Content source.txt $line -Encoding Ascii; Write-Output $line; Start-Sleep -Seconds 1 }" """
        : """echo once >>count.txt; for i in $(seq 1 24); do printf 'row-%02d\n' "$i" | tee -a source.txt; sleep 1; done""";
    var call = new ExecutionCall(OperationId.New(), DateTimeOffset.UtcNow.AddSeconds(85));
    var elapsed = Stopwatch.StartNew();
    var original = await Control().Resolve(workspace, agent)!.Shell.RunAsync(call, command, ".", ct);
    using var output = new MemoryStream();
    ulong cursor = 0;
    await foreach (var chunk in original.ReadAsync(0, ct))
    {
        if (chunk.Kind != OutputKind.Stdout) throw new InvalidDataException("Unexpected command error.");
        output.Write(chunk.Data.Span);
        cursor = chunk.Sequence;
        if (output.GetBuffer().AsSpan(0, (int)output.Length).Count((byte)'\n') >= 5) break;
    }
    if (original.WaitAsync(ct).IsCompleted) throw new InvalidOperationException("Command already finished.");
    Console.WriteLine($"opId={call.OperationId.Value} pid={node.Id} cursor={cursor} beforeRestart={elapsed.Elapsed}");
    var recovery = Stopwatch.StartNew();
    await RestartAsync(true);
    var next = await OnlineAsync();
    recovery.Stop();
    var reconnected = recovery.Elapsed <= TimeSpan.FromSeconds(30) && next.NodeId == first.NodeId
        && next.Generation > first.Generation && !node.HasExited;
    Console.WriteLine($"reconnected={reconnected} elapsed={recovery.Elapsed} generation={next.Generation}");
    var remote = Control().Resolve(workspace, agent)!;
    IExecutionStream retry;
    try
    {
        retry = await remote.Terminal.AttachAsync(call.OperationId, ct);
        Console.WriteLine("Prior operation found.");
    }
    catch (NodeUnavailableException)
    {
        // Safe in this scratch directory only. Reuse even the original deadline and count side effects.
        Console.WriteLine("Prior operation absent. Trying the identical request and opId.");
        retry = await remote.Shell.RunAsync(call, command, ".", ct);
    }
    OperationReceipt? receipt = null;
    using (var read = CancellationTokenSource.CreateLinkedTokenSource(ct))
    {
        read.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await foreach (var chunk in retry.ReadAsync(cursor, read.Token)) output.Write(chunk.Data.Span);
            receipt = await retry.WaitAsync(read.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Console.WriteLine("No final Core receipt within 30 s of reconnect.");
        }
    }

    // Read ONLY the test node's row, never a production operation database.
    var dbPath = Path.Combine(home, "node-ops.sqlite");
    Wire.OperationReceipt journal;
    await using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
    {
        await db.OpenAsync(ct);
        using var select = db.CreateCommand();
        select.CommandText = "SELECT receipt FROM ops WHERE id=$id";
        select.Parameters.AddWithValue("$id", call.OperationId.Value);
        byte[]? bytes;
        while ((bytes = await select.ExecuteScalarAsync(ct) as byte[]) == null) await Task.Delay(200, ct);
        journal = Wire.OperationReceipt.Parser.ParseFrom(bytes);
    }
    string Find(string name) => Directory.GetFiles(home, name, SearchOption.AllDirectories).Single();
    var source = File.ReadAllBytes(Find("source.txt"));
    var effects = File.ReadAllLines(Find("count.txt")).Length;
    var actual = output.ToArray();
    var resumed = reconnected && source.Count(c => c == '\n') == 24 && source.SequenceEqual(actual)
        && receipt is { State: OperationState.Completed, ExitCode: 0 } && receipt.OperationId == call.OperationId
        && journal is { Status: Wire.Status.Completed, HasExitCode: true, ExitCode: 0 } && effects == 1;
    Console.WriteLine($"node {Summary(source)} status={journal.Status} exit={journal.ExitCode} runs={effects}");
    Console.WriteLine($"Core {Summary(actual)} receipt={receipt?.State.ToString() ?? "missing"} exit={receipt?.ExitCode}");
    Console.WriteLine($"resume={(resumed ? "Pass" : "Fail")}");

    await RestartAsync(false);
    using (var check = new TcpListener(IPAddress.Loopback, port)) check.Start();
    var local = host.Services.GetService<NodeControl>() == null &&
        host.Services.GetService<IRemoteToolRouter>() == null && host.Services.GetService<INodeBindings>() == null;
    var shell = new HostShellTool(paths, new AuditLogger(paths), NullLogger<HostShellTool>.Instance);
    var smoke = await shell.ExecuteAsync(new()
    {
        ToolCallId = Guid.NewGuid().ToString("N"),
        ArgumentsJson = """{"command":"echo local-smoke"}""",
        Context = new() { WorkspaceId = workspace, AgentInstanceId = agent, SessionId = "fallback",
            WorkingDirectory = root.FullName }
    }, ct);
    local &= smoke.Success && smoke.ExitCode == 0 && smoke.Output.Contains("local-smoke", StringComparison.Ordinal);
    Console.WriteLine($"localShell={smoke.Success} exit={smoke.ExitCode}");
    await RestartAsync(true);
    var restored = await OnlineAsync();
    var rebound = restored.NodeId == first.NodeId && Control().Binding(workspace, agent) == first.NodeId;
    Console.WriteLine($"portFree=true localOnly={local} bindingRestored={rebound}");
    return resumed && local && rebound ? 0 : 1;
}
finally
{
    if (node != null)
    {
        if (!node.HasExited) node.Kill(entireProcessTree: true);
        await node.WaitForExitAsync();
        node.Dispose();
    }
    if (host != null) await ((IAsyncDisposable)host).DisposeAsync();
    root.Delete(recursive: true);
}
