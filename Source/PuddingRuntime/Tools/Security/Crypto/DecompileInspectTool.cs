using PuddingCode.Models;
using PuddingCode.Tools;

namespace PuddingRuntime.Tools.Security.Crypto;

[Tool("decompile_inspect", "Inspect local binaries",
    "静态检查本地文件 path（≤64 MiB），不执行目标。availability 查询可用性。内置 dotnet_metadata 列类型、成员、特性，" +
    "dotnet_il 反汇编，可按 type 和 method 精确筛选。外部 dotnet_decompile (ilspycmd)、java_class (javap)、" +
    "bin_strings (strings)、bin_disasm (objdump) 仅用已安装程序，缺失返回 available=false。结果最多 8 KiB。",
    // ReadOnly would bypass approval for all actions, including subprocesses.
    ToolCategory.Security, ToolPermissionLevel.Medium, ToolSafetyFlags.None, SortOrder = 30,
    CatalogPath = "运维与安全/反编译", ShortDescription = "检查 .NET 元数据、IL 与本地二进制")]
public sealed class DecompileInspectTool : PuddingToolBase<DecompileInspectArgs>
{
    private readonly Func<string, string?> _resolve;

    public DecompileInspectTool() : this(InspectionCli.Resolve) { }
    internal DecompileInspectTool(Func<string, string?> resolve) => _resolve = resolve;

    protected override async Task<ToolExecutionResult> ExecuteCoreAsync(
        DecompileInspectArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var action = args.Action;
        if (action == "availability")
        {
            var tools = InspectionCli.Commands.ToDictionary(kv => kv.Key,
                kv => new { command = kv.Value, available = _resolve(kv.Value) != null });
            return Inspection.Ok(new
            {
                ok = true, action, available = true, dotnet_metadata = true, dotnet_il = true, tools, truncated = false
            });
        }
        if (action is null || (action is not ("dotnet_metadata" or "dotnet_il") && !InspectionCli.Commands.ContainsKey(action)))
            return Inspection.Fail("", "unknown_action");
        if (args.Type is { Length: > 1024 } || args.Method is { Length: > 1024 })
            return Inspection.Fail(action, "filter_too_long");

        try
        {
            if (InspectionCli.Commands.TryGetValue(action, out var command))
            {
                var exe = _resolve(command);
                if (exe is null)
                    return Inspection.Fail(action, "cli_unavailable", available: false);
                var path = Inspection.LocalPath(args.Path, context);
                using var input = Inspection.Open(path);
                return await InspectionCli.RunAsync(exe, action, path, ct);
            }

            using var file = Inspection.Open(Inspection.LocalPath(args.Path, context));
            return ManagedInspection.Inspect(file, action, args.Type, args.Method, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Inspection.Error(action, ex);
        }
    }
}

public sealed record DecompileInspectArgs
{
    [ToolParam("availability / dotnet_metadata / dotnet_il / dotnet_decompile / java_class / bin_strings / bin_disasm")]
    public string? Action { get; init; }
    [ToolParam("除 availability 外，指定一个本地文件。java_class 需要 .class 文件。")]
    public string? Path { get; init; }
    [ToolParam("内置动作可选。类型名或完整类型名，嵌套类型用 +。")]
    public string? Type { get; init; }
    [ToolParam("内置动作可选。方法名，包含所有同名重载。")]
    public string? Method { get; init; }
}
