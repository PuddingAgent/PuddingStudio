using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using PuddingCodeIntelligence.Contracts;

namespace PuddingCodeIntelligence.Services;

/// <summary>
/// <see cref="ICodeOutlineService"/> 的实现。逻辑逐条对齐 <c>CodeOutlineTool</c> 原有行为，
/// 由 4 条特征测试守住外部可见表现（成功与否、错误措辞、输出 JSON 顶层字段）。
/// </summary>
public sealed class CodeOutlineService(IFileOutlinerRegistry? outlinerRegistry = null) : ICodeOutlineService
{
    /// <summary>单次最多展示的顶层类型数；超出即标注截断（<c>code_outline</c> 的历史行为）。</summary>
    public const int MaxTopLevelTypes = ICodeOutlineService.MaxTopLevelTypes;

    private readonly IFileOutlinerRegistry? _outlinerRegistry = outlinerRegistry;

    /// <inheritdoc />
    public async Task<CodeOutlineOutcome> OutlineAsync(
        string fullPath,
        string displayPath,
        CancellationToken cancellationToken)
    {
        var ext = Path.GetExtension(fullPath).ToLowerInvariant();

        if (ext == ".cs")
        {
            return await OutlineCSharpAsync(fullPath, cancellationToken).ConfigureAwait(false);
        }

        if (_outlinerRegistry is not null && _outlinerRegistry.IsSupported(fullPath))
        {
            return await OutlineWithRegistryAsync(fullPath, displayPath, cancellationToken).ConfigureAwait(false);
        }

        return CodeOutlineOutcome.Failed($"code_outline 不支持此文件类型: {ext}");
    }

    private static async Task<CodeOutlineOutcome> OutlineCSharpAsync(
        string fullPath,
        CancellationToken cancellationToken)
    {
        string sourceText;
        try
        {
            sourceText = await File.ReadAllTextAsync(fullPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return CodeOutlineOutcome.Failed($"(无法读取文件: {ex.Message})");
        }

        var syntaxTree = CSharpSyntaxTree.ParseText(sourceText);
        var root = await syntaxTree.GetRootAsync(cancellationToken).ConfigureAwait(false);

        // 严重语法错误判定：既有错误诊断、又几乎没有可解析节点 —— 这种文件给不出有意义的 outline。
        var errors = root.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();
        if (errors.Count > 0 && root.DescendantNodes().Count() < 5)
        {
            var diagLines = errors.Select(d => $"  - {d}");
            return CodeOutlineOutcome.Failed(
                $"(文件包含严重语法错误，无法生成结构预览)\n语法错误诊断:\n{string.Join("\n", diagLines)}");
        }

        var visitor = new OutlineSyntaxVisitor();
        visitor.Visit(root);

        if (visitor.RootNodes.Count == 0)
        {
            return CodeOutlineOutcome.Failed("(文件中没有发现 C# 类型声明，可能是非代码文件或仅包含 using 语句)");
        }

        var truncated = visitor.RootNodes.Count > MaxTopLevelTypes;
        var displayNodes = truncated
            ? visitor.RootNodes.Take(MaxTopLevelTypes).ToList()
            : visitor.RootNodes;

        return CodeOutlineOutcome.FromCSharp(
            displayNodes,
            visitor.RootNodes.Count,
            truncated,
            visitor.HasSyntaxErrors);
    }

    private async Task<CodeOutlineOutcome> OutlineWithRegistryAsync(
        string fullPath,
        string displayPath,
        CancellationToken cancellationToken)
    {
        string sourceText;
        try
        {
            sourceText = await File.ReadAllTextAsync(fullPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return CodeOutlineOutcome.Failed($"(无法读取文件: {ex.Message})");
        }

        var outliner = _outlinerRegistry!.GetOutliner(fullPath);
        var result = await outliner.OutlineAsync(fullPath, sourceText, cancellationToken).ConfigureAwait(false);

        if (!result.Success)
        {
            return CodeOutlineOutcome.Failed($"Outline failed for {displayPath}: {result.Error}");
        }

        if (result.Nodes.Count == 0)
        {
            return CodeOutlineOutcome.Failed($"(文件中没有发现结构声明: {displayPath})");
        }

        return CodeOutlineOutcome.FromOutliner(result.Nodes);
    }
}
