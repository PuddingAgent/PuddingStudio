using System.Text.Json;
using PuddingCode.Abstractions;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using static PuddingPlatform.Services.Tasks.WorkflowMergeQueue.MergeRepository;

namespace PuddingPlatform.Services.Tasks;

/// <summary>Per-turn allowlist. Never hand a model-supplied command, cwd or patch file list to the runtime.</summary>
public sealed class StageApiTools(StageTurn turn, IToolInvocationService runtime, IAgentFirewall firewall,
    IAgentAccessLevelService? access = null, IRuntimeControlService? control = null)
    : IToolInvocationService
{
    public bool ScopeViolation { get; private set; }
    public bool Called { get; private set; }
    private bool Writer => turn.Stage.StageKey == "implement" && turn.AllowCodeWrite && turn.WriteScopes.Length > 0;

    public LlmToolDefinition[] Definitions()
    {
        static LlmToolDefinition Tool(string name, string description, params string[] args) => new()
        {
            Name = name, Description = description,
            Parameters = new(args.Select(x => new PuddingCode.Models.ToolParameter(x, "string", x)).ToArray(), args)
        };
        List<LlmToolDefinition> tools = [
            Tool("file_read", "读取隔离仓库中的文本文件，使用相对路径。", "path"),
            Tool("search_grep", "在仓库跟踪的代码和文档中查找文本。", "query"),
            Tool("anysearch_search", "搜索公开网页，须已配置搜索服务。", "query"),
            Tool("stage_check", "只读核验，可选 status、files、diff、check。", "action")
        ];
        if (Writer)
        {
            tools.Add(Tool("file_write", "在允许范围内新建或覆盖文本。", "path", "content"));
            tools.Add(Tool("file_patch", "精确替换文件中唯一一处原文。", "path", "before", "after"));
            tools.Add(Tool("stage_dotnet", "编译或单测。action 取 build 或 test，path 是项目或解决方案相对路径。", "action", "path"));
        }
        return tools.ToArray();
    }

    private static StageException Denied() => new("stage.write_scope_conflict");

    internal string Resolve(string raw, bool write)
    {
        if (string.IsNullOrWhiteSpace(raw) || Path.IsPathRooted(raw) || raw.Contains(':') || raw.Any(char.IsControl))
            throw Denied();
        var path = raw.Replace('\\', '/');
        var full = Path.GetFullPath(turn.Directory);
        foreach (var part in path.Split('/'))
        {
            if (part is "" or "." or ".." || part.EndsWith('.') || part.EndsWith(' ') ||
                part.Equals(".git", StringComparison.OrdinalIgnoreCase) || part.Contains('~') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw Denied();
            full = Path.Combine(full, part);
            if (new FileInfo(full).LinkTarget != null ||
                (File.Exists(full) || Directory.Exists(full)) && File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint))
                throw Denied();
        }
        if (write && (!Writer || !turn.WriteScopes.Any(scope => TaskWritePlans.Contains(scope, path)))) throw Denied();
        return full;
    }

    public async Task<ToolInvocationResult> InvokeAsync(ToolInvocationRequest request, CancellationToken ct = default)
    {
        Called = true;
        ToolInvocationResult Result(bool ok, string text) => new()
        {
            ToolCallId = request.ToolCallId, ToolName = request.ToolName, Success = ok,
            Output = ok ? text[..Math.Min(32000, text.Length)] : null, Error = ok ? null : text
        };
        async Task<ToolInvocationResult> Forward(string name, object args)
        {
            var result = await runtime.InvokeAsync(request with
            {
                ToolName = name, ArgumentsJson = JsonSerializer.Serialize(args), WorkingDirectory = turn.Directory
            }, ct);
            return result with { ToolName = request.ToolName };
        }
        try
        {
            using var doc = JsonDocument.Parse(request.ArgumentsJson);
            string Arg(string key) => doc.RootElement.GetProperty(key).GetString() ?? throw new JsonException();
            switch (request.ToolName)
            {
                case "file_read":
                    return await Forward("file_read", new { path = Resolve(Arg("path"), false) });
                case "anysearch_search":
                    return await Forward("anysearch_search", new { query = Arg("query") });
                case "search_grep":
                    return Result(true, await ReadAsync(turn.Directory, ct, "grep", "-n", "-I", "-F", "-m", "20", "-e", Arg("query"), "--"));
                case "stage_check":
                    string[] command = Arg("action") switch
                    {
                        "status" => ["--no-optional-locks", "status", "--short"],
                        "files" => ["ls-files"],
                        "diff" => ["diff", "--no-ext-diff", "--no-textconv", turn.BaseCommit ?? "HEAD", "--"],
                        "check" => ["diff", "--check", turn.BaseCommit ?? "HEAD", "--"],
                        _ => throw Denied()
                    };
                    return Result(true, await ReadAsync(turn.Directory, ct, command));
                case "file_write":
                case "file_patch":
                    var path = Resolve(Arg("path"), true);
                    string content;
                    if (request.ToolName == "file_patch")
                    {
                        var original = await File.ReadAllTextAsync(path, ct);
                        var before = Arg("before");
                        if (before.Length == 0 || !original.Contains(before, StringComparison.Ordinal) ||
                            original.IndexOf(before, StringComparison.Ordinal) != original.LastIndexOf(before, StringComparison.Ordinal))
                            return Result(false, "请先读取文件，提供只出现一次的原文。");
                        content = original.Replace(before, Arg("after"), StringComparison.Ordinal);
                    }
                    else content = Arg("content");
                    return await Forward("file_write", new { path, content });
                case "stage_dotnet" when Writer:
                    var action = Arg("action");
                    var project = Resolve(Arg("path"), false);
                    if (action is not ("build" or "test") || !File.Exists(project) ||
                        Path.GetExtension(project) is not (".csproj" or ".sln" or ".slnx")) throw Denied();
                    var output = Path.Combine(Path.GetTempPath(), "pudding-stage-" + turn.Stage.RunId);
                    var args = new[] { action, project, "--artifacts-path", output, "--nologo" };
                    var approval = await firewall.EvaluateAsync(new()
                    {
                        WorkspaceId = turn.WorkspaceId, SessionId = request.SessionId, UserId = turn.UserId,
                        RuntimeMode = access?.ResolveEffectiveMode(turn.Stage.AgentId!, control?.Mode ?? RuntimeExecutionMode.Normal)
                            ?? control?.Mode ?? RuntimeExecutionMode.Normal,
                        AgentInstanceId = turn.Stage.AgentId!, AgentTemplateId = request.AgentTemplateId,
                        ToolId = "terminal_start", WorkingDirectory = turn.Directory, Policy = request.CapabilityPolicy,
                        ArgumentsJson = JsonSerializer.Serialize(new { command = "dotnet " + string.Join(" ", args.Select(a => $"\"{a}\"")) })
                    }, ct);
                    if (!approval.Allowed) return Result(false, "构建或测试未获批准。");
                    Directory.CreateDirectory(output);
                    var exit = await new TaskStageCheckProcess().RunAsync(turn.Directory, args,
                        Path.Combine(output, StageStorage.Id() + ".log"), ct);
                    return Result(exit.Code == 0, exit.Tail);
                default: throw Denied();
            }
        }
        catch (StageException)
        {
            ScopeViolation = true;
            return Result(false, "此阶段不允许该操作或路径。");
        }
        catch (Exception e) when (e is GateIssue or IOException or JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            return Result(false, "请核对文件、参数和检查结果。");
        }
    }
}
