using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using PuddingExecution.Contracts;

namespace PuddingNode.Control;

public sealed record RemoteResult(byte[] Output, byte[] Error, OperationReceipt Receipt)
{
    public bool Success => Receipt.State == OperationState.Completed && Receipt.ExitCode is null or 0;
    public string Text => Encoding.UTF8.GetString(Output);
}

/// <summary>The workspace and slot come from trusted management state, never tool arguments.</summary>
public sealed class RemoteNode : IExecutionEnvironment, IFileSystemPort, IShellExecutionPort, IGitOperationsPort,
    ITerminalSessionPort, ICliTurnPort, ICliSessionPort, IArtifactOutboxPort, ICapabilitySidePort
{
    private readonly NodeControl _control;
    internal string Workspace { get; }
    internal string Agent { get; }
    internal string? TaskId { get; }
    public StageLease Lease { get; }
    public ExecutionRuntimeContext Runtime { get; }
    public IFileSystemPort Files => this;
    public IShellExecutionPort Shell => this;
    public IGitOperationsPort Git => this;
    public ITerminalSessionPort Terminal => this;
    public ICliTurnPort Cli => this;
    public IArtifactOutboxPort Artifacts => this;
    public ICapabilitySidePort Side => this;

    internal RemoteNode(NodeControl control, string workspace, string agent, string? task,
        NodeId node, ExecutionRuntimeContext runtime)
    {
        _control = control;
        (Workspace, Agent, TaskId) = (workspace, agent, task);
        Runtime = runtime;
        Lease = new(node, agent, task ?? agent);
    }

    public IExecutionStream? FindCli(OperationId id) => _control.FindCli(this, id);

    public ValueTask<IExecutionStream> ReplyCliAsync(OperationId turn, ExecutionCall call, object arguments,
        CancellationToken ct) => _control.ReplyCliAsync(this, turn, call, arguments, ct);

    public IExecutionStream StartCli(ExecutionCall call, string action, object arguments, CancellationToken ct) =>
        action is "open" or "send" or "close" or "cancel"
            ? Start(call, "cli.session." + action, arguments, ct)
            : throw new ArgumentOutOfRangeException(nameof(action));

    private RemoteOperation Start(ExecutionCall call, string tool, object args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return _control.Dispatch(this, call, tool, ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(args)));
    }

    public async Task<RemoteResult> InvokeAsync(ExecutionCall call, string tool, object args, CancellationToken ct)
    {
        var op = Start(call, tool, args, ct);
        using var output = new MemoryStream();
        using var error = new MemoryStream();
        try
        {
            await foreach (var chunk in op.ReadAsync(0, ct))
                (chunk.Kind == OutputKind.Stderr ? error : output).Write(chunk.Data.Span);
            var receipt = await op.ReceiptAsync(ct);
            if (output.Length == 0) output.Write(receipt.Result.Span);
            return new(output.ToArray(), error.ToArray(), await op.WaitAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await op.CancelAsync(default);
            throw;
        }
    }

    private async ValueTask<RemoteResult> RequireAsync(ExecutionCall call, string tool, object args, CancellationToken ct)
    {
        var result = await InvokeAsync(call, tool, args, ct);
        if (!result.Success) throw new NodeUnavailableException(result.Receipt.ErrorCode ?? "远端操作未成功。");
        return result;
    }

    internal async Task<bool> GitCleanAsync(CancellationToken ct)
    {
        var result = await InvokeAsync(new(OperationId.New(), _control.Now.AddSeconds(15), true),
            "git", new { action = "status" }, ct);
        return result.Success && result.Receipt.ExitCode == 0 && result.Output.Length == 0 && result.Error.Length == 0;
    }

    public async ValueTask<Stream> OpenReadAsync(ExecutionCall call, string relativePath, CancellationToken ct) =>
        new MemoryStream((await RequireAsync(call, "read_file", new { path = relativePath }, ct)).Output, false);

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, CancellationToken ct)
    {
        var bytes = new byte[1024 * 1024 + 1];
        var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, ct);
        if (count == bytes.Length) throw new ArgumentException("单次文件传输不能超过 1 MiB。");
        return bytes[..count];
    }

    public async ValueTask WriteAsync(ExecutionCall call, string relativePath, Stream data, CancellationToken ct) =>
        await RequireAsync(call, "write_file", new { path = relativePath, base64 = await ReadBoundedAsync(data, ct) }, ct);

    public async ValueTask ApplyPatchAsync(ExecutionCall call, string patch, CancellationToken ct)
    {
        if (_control.PlanPatch == null)
        {
            await RequireAsync(call, "edit_file", new { patch }, ct);
            return;
        }
        var edit = _control.PlanPatch(patch);
        await EditTextAsync(call, edit.Path, edit.Apply, false, ct);
    }

    public async Task<string> EditTextAsync(ExecutionCall call, string path, Func<string, string> transform,
        bool preview, CancellationToken ct)
    {
        _control.BeginEdit(this);
        try
        {
            var key = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(call.OperationId.Value));
            var read = call with { OperationId = new("read-" + Convert.ToHexString(key)), IsReadOnlyIdempotent = true };
            var original = await RequireAsync(read, "read_file", new { path }, ct);
            var text = transform(new UTF8Encoding(false, true).GetString(original.Output));
            if (Encoding.UTF8.GetByteCount(text) > 1024 * 1024)
                throw new ArgumentException("修改后文件超过节点的 1 MiB 上限。");
            if (preview) return text;
            await RequireAsync(call, "write_file", new { path, data = text }, ct);
            return "已更新 " + path;
        }
        finally { _control.EndEdit(this); }
    }

    public async IAsyncEnumerable<string> FindAsync(ExecutionCall call, string pattern,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await RequireAsync(call, "find_files", new { pattern }, ct);
        foreach (var item in JsonSerializer.Deserialize<string[]>(result.Output)!) yield return item;
    }

    private ValueTask<IExecutionStream> StreamAsync(ExecutionCall call, string tool, object args, CancellationToken ct) =>
        ValueTask.FromResult<IExecutionStream>(Start(call, tool, args, ct));

    public ValueTask<IExecutionStream> RunAsync(ExecutionCall call, string command, string relativeDirectory, CancellationToken ct) =>
        StreamAsync(call, "run_command", new { command, cwd = relativeDirectory }, ct);

    public ValueTask<IExecutionStream> RunAsync(ExecutionCall call, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        if (arguments.Count == 0) throw new ArgumentException("请选择 Git 操作。");
        object args = arguments switch
        {
            ["commit", "-m", var message] => new { action = "commit", message },
            ["push", var url, var branch] => new { action = "push", url, branch },
            _ => new { action = arguments[0], args = arguments }
        };
        return StreamAsync(call, "git", args, ct);
    }

    public ValueTask<IExecutionStream> StartAsync(ExecutionCall call, string relativeDirectory, CancellationToken ct) =>
        StreamAsync(call, "terminal.start", new { cwd = relativeDirectory }, ct);

    public async ValueTask WriteAsync(ExecutionCall call, OperationId session, ReadOnlyMemory<byte> input, CancellationToken ct) =>
        await RequireAsync(call, "terminal.write", new { handle = session.Value, base64 = input }, ct);

    public ValueTask<IExecutionStream> AttachAsync(OperationId session, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_control.Attach(this, session));
    }

    public ValueTask<IExecutionStream> StartAsync(ExecutionCall call, string cli, string prompt, CancellationToken ct) =>
        StreamAsync(call, "cli.start", new { driver = cli, prompt }, ct);

    public async ValueTask ReplyAsync(ExecutionCall call, OperationId turn, string requestId, ReadOnlyMemory<byte> response,
        CancellationToken ct) =>
        await RequireAsync(call, "cli.write", new { handle = turn.Value, requestId, base64 = response }, ct);

    public async ValueTask<string> PublishAsync(ExecutionCall call, string name, Stream data, string sha256, CancellationToken ct) =>
        (await RequireAsync(call, "artifact.publish", new { name, sha256, base64 = await ReadBoundedAsync(data, ct) }, ct)).Text;

    public ValueTask<IExecutionStream> InvokeAsync(ExecutionCall call, CapabilityTag required, string tool,
        ReadOnlyMemory<byte> payload, CancellationToken ct) =>
        StreamAsync(call, "side.invoke", new { required = required.ToString(), tool, base64 = payload }, ct);
}
