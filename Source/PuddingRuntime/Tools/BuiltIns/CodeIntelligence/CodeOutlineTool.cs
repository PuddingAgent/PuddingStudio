using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using PuddingCode.Models;
using PuddingCode.Tools;
using PuddingCodeIntelligence.Contracts;

namespace PuddingRuntime.Services.Tools;

/// <summary>
/// 给定一个文件路径，解析语法树并返回文件中所有顶层类型和成员的树形结构。
/// C# 使用 Roslyn 直接做语法分析；其他语言通过 IFileOutlinerRegistry 注册的 outliner 处理。
/// 不依赖预构建索引，首次调用即可返回结果。
/// </summary>
[Tool(
    id: "code_outline",
    name: "File structure outline",
    description: "获取文件中所有顶层类型与成员的结构化大纲（outline），返回符号种类、行范围、签名与修饰符的树视图——无需预建索引。",
    category: ToolCategory.Query,
    permission: ToolPermissionLevel.Low,
    safety: ToolSafetyFlags.ReadOnly | ToolSafetyFlags.ConcurrencySafe,
    SortOrder = 217,
    CatalogPath = "代码/符号与调用", ShortDescription = "查看代码大纲")]
public sealed class CodeOutlineTool : PuddingToolBase<CodeOutlineArgs>
{
    private const int MaxTopLevelTypes = 30;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly ICodeOutlineService _outlineService;

    public CodeOutlineTool(IFileOutlinerRegistry? outlinerRegistry = null)
    {
        // 服务在内部构造而不是构造注入：AddPuddingToolsFromAssembly 会解析**每个**工具，
        // 多一个构造参数就多一个"没注册就启动失败"的坑。DI 接线留到 S5 一并做。
        _outlineService = new CodeOutlineService(outlinerRegistry);
    }

    protected override async Task<ToolExecutionResult> ExecuteCoreAsync(
        CodeOutlineArgs args,
        ToolExecutionContext context,
        CancellationToken ct)
    {
        var target = CodeOutlineTargetResolver.Resolve(args.FilePath, context.WorkingDirectory, out var resolveError);
        if (target is null)
            return Fail(resolveError!);

        // 回显用用户原样给的路径（target.DisplayPath），读文件用绝对路径（target.FullPath）。
        var filePath = target.DisplayPath;
        var fullPath = target.FullPath;
        // 扩展名判定在 CodeOutlineService 内部按同一规则计算（resolver 仍返回它，供其他调用方使用）。

        var outcome = await _outlineService.OutlineAsync(fullPath, filePath, ct);
        if (!outcome.Success)
            return Fail(outcome.Error!);

        if (outcome.Origin == CodeOutlineOrigin.CSharp)
        {
            // 排版留在工具层：树形文本与 JSON 投影回答的是"怎么显示"，不是"是什么"。
            var sb = new StringBuilder();
            sb.AppendLine($"File: {filePath}");
            foreach (var node in outcome.CSharpNodes)
                AppendTree(sb, node, 0);

            if (outcome.Truncated)
                sb.AppendLine($"(File is large, only showing first {CodeOutlineService.MaxTopLevelTypes} top-level types)");
            if (outcome.HasSyntaxErrors)
                sb.AppendLine("(File contains syntax errors — outline may be incomplete)");

            var symbols = outcome.CSharpNodes.Select(ToJson).ToList();

            return Ok(Json(new
            {
                file_path = filePath,
                count = outcome.TotalCount,
                tree = sb.ToString().TrimEnd(),
                symbols,
                has_syntax_errors = outcome.HasSyntaxErrors,
            }));
        }

        var sb2 = new StringBuilder();
        sb2.AppendLine($"File: {filePath}");
        foreach (var node in outcome.OutlinerNodes)
            AppendOutlinerNode(sb2, node, 0);

        var symbols2 = outcome.OutlinerNodes.Select(OutlinerNodeToJson).ToList();

        return Ok(Json(new
        {
            file_path = filePath,
            count = outcome.OutlinerNodes.Count,
            tree = sb2.ToString().TrimEnd(),
            symbols = symbols2,
            has_syntax_errors = false,
        }));
    }

    // ── 路径解析已移至 CodeOutlineTargetResolver（可独立测试，workspace_open 复用）──

    // ── C# 树形格式化（PuddingCode.Models.OutlineNode）──

    private static void AppendTree(StringBuilder sb, OutlineNode node, int depth)
    {
        var indent = new string(' ', depth * 4);

        // 修饰符前缀
        var mod = node.Modifiers is not null ? node.Modifiers + " " : "";

        // 节点图标
        var icon = depth == 0 ? "├──" : "│   └──";

        // 类型名
        var header = $"{icon} {mod}{node.Kind} {node.Name ?? "(anonymous)"}";

        // 签名/返回类型
        if (node.Signature is not null || node.ReturnType is not null)
        {
            var ret = node.ReturnType is not null ? node.ReturnType + " " : "";
            var sig = node.Signature ?? "";
            header += $" {ret}{sig}";
        }

        // 行号范围
        var range = node.EndLine > node.Line ? $"(L{node.Line}-L{node.EndLine})" : $"(L{node.Line})";
        sb.AppendLine($"{indent}{header} {range}");

        // 子节点
        foreach (var child in node.Children)
            AppendTree(sb, child, depth + 1);
    }

    private static object ToJson(OutlineNode node) => new
    {
        kind = node.Kind,
        name = node.Name,
        signature = node.Signature,
        start_line = node.Line,
        end_line = node.EndLine,
        modifiers = node.Modifiers,
        return_type = node.ReturnType,
        children = node.Children.Count > 0
            ? node.Children.Select(ToJson).ToList()
            : null,
    };

    // ── 多语言树形格式化（PuddingCodeIntelligence.Contracts.OutlineNode）──

    private static void AppendOutlinerNode(StringBuilder sb, PuddingCodeIntelligence.Contracts.OutlineNode node, int depth)
    {
        var indent = new string(' ', depth * 4);
        var mod = node.Modifiers is not null ? node.Modifiers + " " : "";
        var icon = depth == 0 ? "├──" : "│   └──";
        var header = $"{icon} {mod}{node.Kind} {node.Name ?? "(anonymous)"}";

        if (node.Signature is not null)
            header += $" {node.Signature}";

        var range = node.EndLine > node.StartLine ? $"(L{node.StartLine}-L{node.EndLine})" : $"(L{node.StartLine})";
        sb.AppendLine($"{indent}{header} {range}");

        if (node.Children is not null)
        {
            foreach (var child in node.Children)
                AppendOutlinerNode(sb, child, depth + 1);
        }
    }

    private static object OutlinerNodeToJson(PuddingCodeIntelligence.Contracts.OutlineNode node) => new
    {
        kind = node.Kind.ToString(),
        name = node.Name,
        signature = node.Signature,
        start_line = node.StartLine,
        end_line = node.EndLine,
        modifiers = node.Modifiers,
        container = node.Container,
        children = node.Children?.Count > 0
            ? node.Children.Select(OutlinerNodeToJson).ToList()
            : null,
    };

    // ── 辅助 ──

    private static string Json(object obj) => JsonSerializer.Serialize(obj, JsonOptions);
    private static ToolExecutionResult Ok(string output) => ToolExecutionResult.Ok(output);
    private static ToolExecutionResult Fail(string error) => ToolExecutionResult.Fail(error);
}

public sealed record CodeOutlineArgs
{
    [ToolParam("Path of the file to outline (absolute or workspace-relative).")]
    public required string FilePath { get; init; }
}
