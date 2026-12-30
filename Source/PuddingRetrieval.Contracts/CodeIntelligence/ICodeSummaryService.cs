using PuddingCodeIndex.Contracts;
namespace PuddingCodeIntelligence.Contracts;

/// <summary>
/// <c>code_summary</c> 的**结构化**结果：只回答「这个符号是什么、谁调它、它调谁」，
/// 不回答「怎么排版」。
/// </summary>
public sealed record CodeSummaryOutcome(
    bool Success,
    string? Error,
    CodeSymbolRecord? Symbol,
    string? DisplayName,
    string? DocComment,
    IReadOnlyList<CodeRelationRecord> Callers,
    IReadOnlyList<CodeRelationRecord> Callees)
{
    /// <summary>失败：<paramref name="error"/> 必须是可直接回给调用方的文本。</summary>
    public static CodeSummaryOutcome Failed(string error) =>
        new(false, error, null, null, null, [], []);
}

/// <summary>
/// <c>code_summary</c> 的数据获取层：解析项目 → 搜符号 → 取文档注释 → 取调用关系。
/// <para>
/// <b>不含排版</b>：摘要正文与 JSON 投影留在工具层，<c>workspace_open</c> 以后复用同一份数据。
/// </para>
/// </summary>
public interface ICodeSummaryService
{
    /// <summary>汇总一个符号。</summary>
    /// <param name="symbolName">符号名（支持模糊匹配，会自动 Trim）。</param>
    /// <param name="projectId">可选项目限定；为空时由 scope 解析器给出。</param>
    /// <param name="workspaceId">工作区标识。</param>
    Task<CodeSummaryOutcome> SummarizeAsync(
        string? symbolName,
        string? projectId,
        string workspaceId,
        CancellationToken cancellationToken);
}
