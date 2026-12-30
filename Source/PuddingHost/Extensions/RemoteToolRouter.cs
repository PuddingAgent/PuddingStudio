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
        var locality = ToolExecutionLocalityMap.Resolve(tool);
        if (locality is ToolExecutionLocality.ControlPlaneOnly or ToolExecutionLocality.CapabilitySideRoute)
            return null;
        if (locality != ToolExecutionLocality.WorkspaceNode)
            return ToolExecutionResult.Fail($"工具 {tool.ToolId} 尚未指定执行位置，请联系管理员检查工具注册。",
                status: "node.tool_unsupported");
        var ctx = request.Context;
        var agent = ctx.ConfigurationAgentInstanceId ?? ctx.AgentInstanceId;
        var task = ctx.ActiveTask;
        if (task != null && (task.WorkspaceId != ctx.WorkspaceId || task.AgentId != agent))
            return ToolExecutionResult.Fail("任务与当前智能体不匹配，请检查任务指派。", status: "node.task_mismatch");
        try
        {
            // Resolve checks the task override first, then the agent binding. Only an absent binding permits local execution.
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
                    if (write.Append == true) return UnsupportedParameter(tool.ToolId, "append", "请使用支持追加写入的节点，避免覆盖原文件。");
                    return Result(await remote.InvokeAsync(call, "write_file", new { path = write.Path, data = write.Content }, ct));
                case "file_patch" or "apply_patch" or "edit_file":
                    var patch = PuddingToolBase<FilePatchArgs>.DeserializeArgs(json);
                    if (tool.ToolId == "edit_file" && patch.Operations == null && patch.PatchText == null)
                        patch = patch with { Operations = [PuddingToolBase<FilePatchOperation>.DeserializeArgs(json)] };
                    return await PatchAsync(remote, call, tool.ToolId, patch, ct);
                case "list_dir":
                    var list = PuddingToolBase<ListDirectoryArgs>.DeserializeArgs(json);
                    if (list.Recursive == true || list.MaxEntries != null || list.IncludeHidden == true || list.IncludeNoiseDirs == true)
                        return UnsupportedParameter(tool.ToolId, "recursive / max_entries / include_hidden / include_noise_dirs",
                            "请仅指定 path 和可选的 pattern，或切换到支持这些选项的节点。");
                    return Result(await remote.InvokeAsync(call, list.Pattern == null ? "list_directory" : "find_files",
                        new { path = list.Path ?? ".", pattern = list.Pattern }, ct));
                case "shell" or "run_command":
                    var shell = PuddingToolBase<HostShellToolArgs>.DeserializeArgs(json);
                    if (shell.Shell is not (null or "auto") && shell.Shell != remote.Runtime.Shell)
                        return UnsupportedParameter(tool.ToolId, "shell", remote.Runtime.Shell == "unknown"
                            ? "请使用 auto 或检查节点的命令行环境。" : $"请使用 auto 或 {remote.Runtime.Shell}。");
                    if (shell.TailLines is not (null or 0))
                        return UnsupportedParameter(tool.ToolId, "tail_lines", "请移除此选项后重试。");
                    return Result(await remote.InvokeAsync(call, "run_command", new
                    {
                        command = shell.Command, cwd = shell.WorkingDirectory ?? ".",
                        timeoutMs = Math.Clamp(shell.TimeoutSeconds ?? 900, 1, 900) * 1000
                    }, ct));
                case "git_status":
                    var status = PuddingToolBase<GitStatusArgs>.DeserializeArgs(json);
                    if (status.IncludeIgnored) return UnsupportedParameter(tool.ToolId, "include_ignored", "请关闭显示忽略文件后重试。");
                    return Result(await remote.InvokeAsync(call, "git", new { action = "status", cwd = status.Path ?? "." }, ct));
                case "git_diff":
                    var diff = PuddingToolBase<GitDiffArgs>.DeserializeArgs(json);
                    if (diff.Staged || diff.Files?.Length > 0)
                        return UnsupportedParameter(tool.ToolId, "staged / files", "当前只能查看全部未暂存的修改。");
                    return Result(await remote.InvokeAsync(call, "git", new { action = "diff", cwd = diff.Path ?? "." }, ct));
                case "git_commit":
                    var commit = PuddingToolBase<GitCommitArgs>.DeserializeArgs(json);
                    if (commit.Files?.Length > 0 || commit.AllowEmpty)
                        return UnsupportedParameter(tool.ToolId, "files / allow_empty", "请检查暂存区，当前只能提交全部已暂存的修改。");
                    return Result(await remote.InvokeAsync(call, "git",
                        new { action = "commit", message = commit.Message, cwd = commit.Path ?? "." }, ct));
                case "git_push":
                    var push = PuddingToolBase<GitPushArgs>.DeserializeArgs(json);
                    if (push.Force || string.IsNullOrWhiteSpace(push.Branch) ||
                        !Uri.TryCreate(push.Remote, UriKind.Absolute, out var destination) || destination.Scheme != Uri.UriSchemeHttps)
                        return UnsupportedParameter(tool.ToolId, "force / branch / remote", "请指定分支与 HTTPS 仓库地址，并关闭强制推送。");
                    return Result(await remote.InvokeAsync(call, "git",
                        new { action = "push", url = push.Remote, branch = push.Branch, cwd = push.Path ?? "." }, ct));
                default:
                    return ToolExecutionResult.Fail($"当前工作节点暂不支持工具 {tool.ToolId}。请改用节点支持的工具，或联系管理员升级节点。",
                        status: "node.tool_unsupported");
            }
        }
        catch (NodeUnavailableException ex)
        {
            return ToolExecutionResult.Fail(ex.Message, status: ex.ErrorCode);
        }
        catch (JsonException)
        {
            return UnsupportedParameter(tool.ToolId, "输入格式", "请检查必填项和参数类型。");
        }
        catch (ArgumentException ex)
        {
            return ToolExecutionResult.Fail(ex.Message, status: "node.param_unsupported");
        }
    }

    private static ToolExecutionResult UnsupportedParameter(string tool, string parameter, string suggestion) =>
        ToolExecutionResult.Fail($"当前工作节点不支持 {tool} 的参数 {parameter}。{suggestion}", status: "node.param_unsupported");

    private static ToolExecutionResult Result(RemoteResult result)
    {
        var output = result.Text + Encoding.UTF8.GetString(result.Error);
        if (result.Success) return ToolExecutionResult.Ok(output);
        var code = result.FailureCode;
        var message = code switch
        {
            "node.tool_unsupported" => "工作节点不支持此工具，请联系管理员升级节点。",
            "node.param_unsupported" => "工作节点不支持这些参数，请检查工具的可用选项。",
            "node.busy" => "工作节点繁忙，请等待当前任务结束。",
            "node.resource_limit" => "工作节点的资源用量超限，请缩小操作范围。",
            "node.not_found" => "工作节点上找不到文件或目录，请核对远端工作区的相对路径。",
            "node.path_denied" => "工作节点拒绝访问此路径，请选择工作区内的文件或目录。",
            "node.egress_policy_blocked" => "工作节点拒绝了对外连接，请检查访问目标和节点的网络策略。",
            _ => "远端操作失败，请检查命令输出或节点状态。"
        };
        return ToolExecutionResult.Fail(message, result.Receipt.ExitCode ?? 1, code) with { Output = output };
    }

    // Node v1 provides bounded reads and atomic writes. Refuse unsupported patch modes before changing files.
    private static async Task<ToolExecutionResult> PatchAsync(RemoteNode remote, ExecutionCall call, string tool, FilePatchArgs args,
        CancellationToken ct)
    {
        if (args.ScopeStartLine != null || args.ScopeEndLine != null || args.Patches is { Count: not 1 } or [null] ||
            (args.PatchText != null && (args.Operations != null || args.Patches != null)) ||
            (args.Patches != null && args.Operations != null))
            return UnsupportedParameter(tool, "scope_start_line / scope_end_line / patches", "请一次提交一个文件的补丁，且只使用一种补丁格式。");
        if (args.PatchText != null)
        {
            var edit = WorkspaceTextPatch.Prepare(args.PatchText);
            return ToolExecutionResult.Ok(await remote.EditTextAsync(call, edit.Path, edit.Apply, args.DryRun == true, ct));
        }
        var path = args.Patches?[0].Path ?? args.Path;
        var ops = args.Patches?[0].Operations ?? args.Operations;
        if (string.IsNullOrEmpty(path) || ops is not { Count: > 0 } ||
            ops.Any(o => o == null || o.Type is not (null or "replace") || string.IsNullOrEmpty(o.OldText) || o.NewText == null ||
                o.AnchorBefore != null || o.AnchorAfter != null || o.StartLine != null || o.EndLine != null ||
                o.Pattern != null || o.Replacement != null || o.Options != null))
            return UnsupportedParameter(tool, "operations", "请使用包含 old_text 和 new_text 的简单替换，或提供单文件补丁。");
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
