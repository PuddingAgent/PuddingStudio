using System.Diagnostics;
using System.Text.Json;
using PuddingNode.Protocol.V1;

namespace PuddingNode.Agent.Tests;

[Collection("process")]
[Trait("Component", "PuddingNode.Agent")]
public sealed partial class CliSessionTests : IAsyncLifetime
{
    private readonly string _dir = Directory.CreateTempSubdirectory("node-cli-").FullName;
    private readonly NodeEgressGuard _guard = new();
    private readonly CancellationTokenSource _limit = new(TimeSpan.FromSeconds(25));
    private CancellationToken Ct => _limit.Token;
    private readonly string? _path = Environment.GetEnvironmentVariable("PATH");
    private NodeExecutor _executor = null!;

    public Task InitializeAsync()
    {
        _executor = new(_dir, _guard);
        File.WriteAllText(Path.Combine(_dir, "fake.cjs"), """
            const child = require('node:child_process').spawn(process.execPath, ['-e','setInterval(()=>{},1000)']);
            const send = x => console.log(JSON.stringify(x));
            let id, codex, text;
            const note = (method,params) => send({method,params});
            const result = (id,result) => send({id,result});
            require('node:readline').createInterface({input:process.stdin}).on('line', line=>{
              const msg=JSON.parse(line), p=msg.params;
              switch(msg.method) {
                case 'initialize': return result(msg.id,{});
                case 'initialized': return;
                case 'thread/start': return result(msg.id,{thread:{id:'t'}});
                case 'session/new': return result(msg.id,{sessionId:'t'});
                case 'turn/start':
                case 'session/prompt':
                  id=msg.id; codex=msg.method==='turn/start'; text=(p.input??p.prompt)[0].text;
                  if(codex && text==='reject') return send({id,error:{code:-32602,message:'private data'}});
                  if(codex) result(id,{turn:{id:'turn'}});
                  if(codex && text.startsWith('failure:')){
                    const error=JSON.parse(text.slice(8));
                    note('error',{error,willRetry:false});
                    return note('turn/completed',{turn:{id:'turn',status:'failed',error}});
                  }
                  if(text==='hang') return;
                  if(text==='hub') return send({id:1,method:'item/tool/call',params:{tool:'call_mcp_tool'}});
                  if(codex){
                    note('item/reasoning/summaryTextDelta',{delta:'thinking'});
                    note('item/started',{item:{id:'x',type:'commandExecution'}});
                    send({id:99,method:'item/commandExecution/requestApproval',params:{command:'git status'}});
                  } else send({id:99,method:'session/request_permission',params:{sessionId:'t',
                    toolCall:{title:'read'},options:[{kind:'allow_once',optionId:'yes'}]}});
                  return;
                default:
                  const ok=codex?msg.result.decision==='accept':msg.result.outcome.optionId==='yes';
                  const delta=[process.pid,child.pid,ok,text].join('/');
                  if(codex){
                    note('item/completed',{item:{id:'x',type:'commandExecution',status:'completed'}});
                    note('item/agentMessage/delta',{delta});
                    note('turn/completed',{turn:{id:'turn',status:'completed'}});
                  } else {
                    note('session/update',{update:{sessionUpdate:'agent_message_chunk',content:{type:'text',text:delta}}});
                    result(id,{stopReason:'end_turn'});
                  }
              }
            });
            """);
        foreach (var driver in new[] { "codex", "agy" })
        {
            var path = Path.Combine(_dir, driver);
            if (OperatingSystem.IsWindows()) File.WriteAllText(path + ".cmd", "@echo off\r\nnode \"%~dp0fake.cjs\"\r\n");
            else
            {
                File.WriteAllText(path, "#!/bin/sh\nexec node \"$(dirname \"$0\")/fake.cjs\"\n");
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
        }
        Environment.SetEnvironmentVariable("PATH", _dir + Path.PathSeparator + _path);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        Environment.SetEnvironmentVariable("PATH", _path);
        _executor.CloseSessions();
        await _guard.DisposeAsync();
        _limit.Dispose();
        Directory.Delete(_dir, true);
    }

    private Task<int> Invoke(string action, object args, Emit? emit = null, CancellationToken? token = null) =>
        _executor.ExecuteAsync(Calls.Call("cli.session." + action, args), emit ?? ((_, _) => { }), token ?? Ct);

    private async Task<string> Open(string driver)
    {
        string? handle = null;
        await Invoke("open", new { driver, cwd = ".", env = new { LANG = "en_US" } },
            (_, bytes) => handle = JsonSerializer.Deserialize<JsonElement>(bytes.Span).GetProperty("handle").GetString());
        return Assert.IsType<string>(handle);
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("agy")]
    public async Task SameProviderPidAndDescendantForTwoTurnsThenReaped(string driver)
    {
        var handle = await Open(driver);
        var pids = new List<int>();
        foreach (var turnId in new[] { "one", "two" })
        {
            List<string> types = [];
            var approved = turnId == "one";
            var asked = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var running = Invoke("send", new { handle, turnFrames = new[] { new { type = "start", turnId, text = turnId } } },
                (kind, bytes) =>
                {
                    var item = JsonSerializer.Deserialize<JsonElement>(bytes.Span);
                    Assert.Equal(turnId, item.GetProperty("turnId").GetString());
                    types.Add(item.GetProperty("type").GetString()!);
                    if (kind == OutputKind.ApprovalRequest) asked.SetResult(item.GetProperty("callId").GetString()!);
                    if (types.Last() != "delta") return;
                    var parts = item.GetProperty("delta").GetString()!.Split('/');
                    Assert.Equal(approved.ToString().ToLowerInvariant(), parts[2]);
                    Assert.Equal(turnId, parts[3]);
                    int[] pair = [int.Parse(parts[0]), int.Parse(parts[1])];
                    if (pids.Count == 0) pids.AddRange(pair);
                    else Assert.Equal(pids, pair);
                });
            var callId = await asked.Task.WaitAsync(Ct);
            Task Reply(string turn) => Invoke("send", new { handle,
                turnFrames = new[] { new { type = "tool_result", turnId = turn, callId, allowed = approved } } });
            await Assert.ThrowsAsync<CliProcessException>(() => Reply("wrong"));
            await Reply(turnId);
            await running;
            Assert.Equal(driver == "codex" ? ["thinking", "tool_start", "tool", "tool_result", "delta", "done"]
                : new[] { "tool", "delta", "done" }, types);
        }
        Assert.Equal(2, pids.Count);
        using var provider = Process.GetProcessById(pids[0]);
        using var child = Process.GetProcessById(pids[1]);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Invoke("close", new { handle }).WaitAsync(deadline.Token);
        await Task.WhenAll(provider.WaitForExitAsync(deadline.Token), child.WaitForExitAsync(deadline.Token));
    }

    [Fact]
    public async Task CodexFailureReturnsOnlyKnownCodesAndRetiresHandle()
    {
        async Task Check(string text, string expected)
        {
            var handle = await Open("codex");
            var args = new { handle, turnFrames = new[] { new { type = "start", turnId = "one", text } } };
            var failure = await Assert.ThrowsAsync<CliProcessException>(() =>
                Invoke("send", args, (_, _) => Assert.Fail("A rejected turn must not emit provider text or done.")));
            Assert.Equal(expected, failure.Message);
            Assert.Equal("cli.handle_invalid", (await Assert.ThrowsAsync<CliProcessException>(() => Invoke("send", args))).Message);
        }
        await Check("reject", "cli.turn_rejected");
        await Check("failure:" + JsonSerializer.Serialize(new { message =
            "unexpected status 403 Forbidden: private, url: http://127.0.0.1:1234/v1/responses?token=private",
            codexErrorInfo = "other" }), "cli.model_http_unsupported");
        await Check("failure:" + JsonSerializer.Serialize(new { message =
            "unexpected status 403 Forbidden: see http://private, url: https://model.test/v1/responses" }), "cli.model_forbidden");
        await Check("failure:" + JsonSerializer.Serialize(new { message = "private",
            codexErrorInfo = new { httpConnectionFailed = new { httpStatusCode = 401 } } }), "cli.auth_required");
        await Check("failure:" + JsonSerializer.Serialize(new { httpStatusCode = 429 }), "cli.rate_limited");
        await Check("failure:" + JsonSerializer.Serialize(new { message = "private 403 http://localhost",
            codexErrorInfo = "private" }), "cli.execution_failed");
    }

    [Fact]
    public async Task CancelDuringApprovalReapsHandleAndRejectsLateAnswer()
    {
        var handle = await Open("codex");
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = Invoke("send", new { handle, turnFrames = new[] { new { turnId = "a", type = "start", text = "question" } } },
            (kind, _) => { if (kind == OutputKind.ApprovalRequest) asked.SetResult(); });
        await asked.Task.WaitAsync(Ct);
        await Invoke("cancel", new { handle });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        var late = await Assert.ThrowsAsync<CliProcessException>(() => Invoke("send", new { handle,
            turnFrames = new[] { new { turnId = "a", type = "tool_result", callId = "rpc-99", allowed = true } } }));
        Assert.Equal("cli.handle_invalid", late.Message);
    }

    [Fact]
    public async Task LeaseHubAndTimeoutAreFailClosed()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => Invoke("open", new { driver = "codex", env = new { PATH = "x" } }));
        var handle = await Open("codex");
        var wrong = Calls.Call("cli.session.close", new { handle });
        wrong.Lease.LeaseId = "wrong";
        await Assert.ThrowsAsync<CliProcessException>(() => _executor.ExecuteAsync(wrong, (_, _) => { }, Ct));
        Task Send(string text, CancellationToken token) => Invoke("send",
            new { handle, turnFrames = new[] { new { type = "start", turnId = "id", text } } }, token: token);
        Assert.Equal("cli.remote_hub_unsupported", (await Assert.ThrowsAsync<CliProcessException>(() => Send("hub", Ct))).Message);
        handle = await Open("codex");
        using var timeout = new CancellationTokenSource(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Send("hang", timeout.Token));
        Assert.Equal("cli.handle_invalid", (await Assert.ThrowsAsync<CliProcessException>(() => Send("again", Ct))).Message);
    }
}
