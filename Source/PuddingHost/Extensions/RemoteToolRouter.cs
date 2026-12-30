using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PuddingCode.Runtime;
using PuddingCode.Tools;
using PuddingExecution.Contracts;
using PuddingNode.Control;
using PuddingRuntime.Services.Tools;
using PuddingTools.TextPatch;

namespace PuddingAgent.Services;

/// <summary>Translates approved built-in calls only. A failed remote selection must never execute locally.</summary>
public sealed class RemoteToolRouter(NodeControl control) : IRemoteToolRouter
{
    private static readonly UTF8Encoding Strict = new(false, true);

    public async Task<ToolExecutionResult?> TryExecuteAsync(ToolDescriptor tool, ToolExecutionRequest request, CancellationToken ct)
    {
        // A patch can read then write. A preview or a failed transform has only the read receipt.
        ConfirmedOperation? last = null;
        var result = await ExecuteAsync(tool, request, receipt => last = receipt, ct);
        if (result == null || last == null) return result;
        return result with
        {
            RemoteEvidence = new(last.NodeId, last.OpId, last.ExitCode,
                last.Denials.Select(d => new ToolEgressDenial(d.Rule, d.Target, d.Proxy, d.Count)).ToArray(),
                last.OmittedDenials)
        };
    }

    private async Task<ToolExecutionResult?> ExecuteAsync(ToolDescriptor tool, ToolExecutionRequest request,
        Action<ConfirmedOperation> onReceipt, CancellationToken ct)
    {
        if (tool.SourceKind != "BuiltIn" || !IsWorkspaceTool(tool)) return null;
        var ctx = request.Context;
        var agent = ctx.ConfigurationAgentInstanceId ?? ctx.AgentInstanceId;
        var task = ctx.ActiveTask;
        if (task != null && (task.WorkspaceId != ctx.WorkspaceId || task.AgentId != agent))
            return ToolExecutionResult.Fail("任务与当前智能体不匹配。");
        try
        {
            var remote = control.Resolve(ctx.WorkspaceId, agent, task?.TaskId, onReceipt);
            if (remote == null) return null;
            var id = new OperationId(Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new[] { ctx.WorkspaceId, agent, ctx.SessionId, request.ToolCallId }))));
            var deadline = ctx.ExecutionDeadlineUtc ?? control.DeadlineFor(id);
            var call = new ExecutionCall(id, deadline, tool.Safety.HasFlag(ToolSafetyFlags.ReadOnly));
            var json = request.ArgumentsJson;
            switch (tool.ToolId)
            {
                case "file_read" or "read_file":
                    var read = PuddingToolBase<FileReadArgs>.DeserializeArgs(json);
                    var result = await remote.InvokeAsync(call, "read_file", new { path = read.Path }, ct);
                    if (!result.Success) return Result(result);
                    var text = Strict.GetString(result.Output);
                    if (read.HeadLines != null || read.TailLines != null || read.OffsetLines != null || read.LimitLines != null)
                    {
                        var lines = text.Split('\n');
                        text = string.Join('\n', read.HeadLines is int head ? lines.Take(head) :
                            read.TailLines is int tail ? lines.TakeLast(tail) :
                            lines.Skip(read.OffsetLines ?? 0).Take(read.LimitLines ?? lines.Length));
                    }
                    return ToolExecutionResult.Ok(text[..Math.Clamp(read.MaxChars ?? text.Length, 0, text.Length)]);
                case "file_write" or "write_file":
                    var write = PuddingToolBase<FileWriteArgs>.DeserializeArgs(json);
                    if (write.Append == true) return Unsupported();
                    return Result(await remote.InvokeAsync(call, "write_file", new { path = write.Path, data = write.Content }, ct));
                case "file_patch" or "apply_patch" or "edit_file":
                    var patch = PuddingToolBase<FilePatchArgs>.DeserializeArgs(json);
                    if (tool.ToolId == "edit_file" && patch.Operations == null && patch.PatchText == null)
                        patch = patch with { Operations = [PuddingToolBase<FilePatchOperation>.DeserializeArgs(json)] };
                    return await PatchAsync(remote, call, patch, ct);
                case "list_dir":
                    var list = PuddingToolBase<ListDirectoryArgs>.DeserializeArgs(json);
                    return Result(await remote.InvokeAsync(call, list.Pattern == null ? "list_directory" : "find_files",
                        new { path = list.Path ?? ".", pattern = list.Pattern }, ct));
                case "shell" or "run_command":
                    var shell = PuddingToolBase<HostShellToolArgs>.DeserializeArgs(json);
                    if (shell.Shell is not (null or "auto") && shell.Shell != remote.Runtime.Shell) return Unsupported();
                    return Result(await remote.InvokeAsync(call, "run_command", new
                    {
                        command = shell.Command, cwd = shell.WorkingDirectory ?? ".",
                        timeoutMs = Math.Clamp(shell.TimeoutSeconds ?? 900, 1, 900) * 1000
                    }, ct));
                case "git_status":
                    var status = PuddingToolBase<GitStatusArgs>.DeserializeArgs(json);
                    if (status.IncludeIgnored) return Unsupported();
                    return Result(await remote.InvokeAsync(call, "git", new { action = "status", cwd = status.Path ?? "." }, ct));
                case "git_diff":
                    var diff = PuddingToolBase<GitDiffArgs>.DeserializeArgs(json);
                    if (diff.Staged || diff.Files?.Length > 0) return Unsupported();
                    return Result(await remote.InvokeAsync(call, "git", new { action = "diff", cwd = diff.Path ?? "." }, ct));
                case "git_commit":
                    var commit = PuddingToolBase<GitCommitArgs>.DeserializeArgs(json);
                    if (commit.Files?.Length > 0 || commit.AllowEmpty) return Unsupported();
                    return Result(await remote.InvokeAsync(call, "git",
                        new { action = "commit", message = commit.Message, cwd = commit.Path ?? "." }, ct));
                case "git_push":
                    var push = PuddingToolBase<GitPushArgs>.DeserializeArgs(json);
                    if (push.Force || push.Branch == null || !Uri.TryCreate(push.Remote, UriKind.Absolute, out _)) return Unsupported();
                    return Result(await remote.InvokeAsync(call, "git",
                        new { action = "push", url = push.Remote, branch = push.Branch, cwd = push.Path ?? "." }, ct));
                default:
                    return Unsupported();
            }
        }
        catch (Exception ex) when (ex is NodeUnavailableException or ArgumentException or JsonException)
        {
            return ToolExecutionResult.Fail(ex.Message);
        }
    }

    private static bool IsWorkspaceTool(ToolDescriptor tool) =>
        tool.Category is ToolCategory.FileSystem or ToolCategory.Shell ||
        tool.Safety.HasFlag(ToolSafetyFlags.RequiresShell) ||
        tool.ToolId.StartsWith("terminal_", StringComparison.Ordinal) ||
        tool.ToolId.StartsWith("git_", StringComparison.Ordinal) ||
        tool.ToolId is "read_file" or "write_file" or "edit_file" or "apply_patch" or "run_command" or "shell";

    private static ToolExecutionResult Unsupported() =>
        ToolExecutionResult.Fail("此工作节点暂不支持该操作或参数。请调整操作后重试。");

    private static ToolExecutionResult Result(RemoteResult result)
    {
        var output = result.Text + Encoding.UTF8.GetString(result.Error);
        return result.Success ? ToolExecutionResult.Ok(output) :
            ToolExecutionResult.Fail(result.Receipt.ErrorCode ?? "远端操作失败。", result.Receipt.ExitCode ?? 1)
                with { Output = output };
    }

    // Node v1 provides bounded reads and atomic writes. Refuse unsupported patch modes before changing files.
    private static async Task<ToolExecutionResult> PatchAsync(RemoteNode remote, ExecutionCall call, FilePatchArgs args,
        CancellationToken ct)
    {
        if (args.PatchText != null)
        {
            var edit = WorkspaceTextPatch.Prepare(args.PatchText);
            return ToolExecutionResult.Ok(await remote.EditTextAsync(call, edit.Path, edit.Apply, args.DryRun == true, ct));
        }
        if (args.ScopeStartLine != null || args.ScopeEndLine != null ||
            args.Patches is { Count: not 1 }) return Unsupported();
        var path = args.Patches?[0].Path ?? args.Path;
        var ops = args.Patches?[0].Operations ?? args.Operations;
        if (string.IsNullOrEmpty(path) || ops is not { Count: > 0 } ||
            ops.Any(o => o.Type is not (null or "replace") || string.IsNullOrEmpty(o.OldText) || o.NewText == null ||
                o.AnchorBefore != null || o.AnchorAfter != null)) return Unsupported();
        return ToolExecutionResult.Ok(await remote.EditTextAsync(call, path, text => Replace(text, ops), args.DryRun == true, ct));
    }

    private static string Replace(string text, IReadOnlyList<FilePatchOperation> ops)
    {
        foreach (var op in ops)
        {
            var old = op.OldText!;
            int start = text.IndexOf(old, StringComparison.Ordinal);
            if (start < 0 || (op.ReplaceAll != true && text.LastIndexOf(old, StringComparison.Ordinal) != start))
                throw new ArgumentException("未找到唯一的待替换内容，请重新读取文件。");
            var count = text.AsSpan().Count(old.AsSpan());
            if (text.Length + (long)(op.NewText!.Length - old.Length) * count > 1024 * 1024)
                throw new ArgumentException("修改后文件超过节点的 1 MiB 上限。");
            text = text.Replace(old, op.NewText, StringComparison.Ordinal);
        }
        return text;
    }
}
