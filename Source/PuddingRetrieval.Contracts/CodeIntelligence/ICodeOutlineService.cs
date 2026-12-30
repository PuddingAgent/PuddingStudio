namespace PuddingCodeIntelligence.Contracts;

/// <summary>outline 走的是哪条路径。</summary>
public enum CodeOutlineOrigin
{
    /// <summary>Roslyn 语法分析（.cs）。</summary>
    CSharp = 0,

    /// <summary>注册表里的 outliner（其他语言 / 标记语言）。</summary>
    RegisteredOutliner = 1,
}

/// <summary>
/// outline 的**结构化**结果：只回答“有哪些节点”，不回答“怎么排版”。
/// <para>
/// 树形文本与 JSON 投影留在工具层 —— 那是展示决定，不是数据。这样
/// <c>workspace_open</c> 以后可以复用同一份结构，而不必迁就 <c>code_outline</c> 的输出格式。
/// </para>
/// <remarks>
/// <b>C# 与 outliner 两条路用的是<b>两个不同的</b>节点类型</b>：
/// C# 侧是 <c>CSharpOutlineNode</c>（Roslyn 访问者产出），
/// outliner 侧是 <c>PuddingCodeIntelligence.Contracts.OutlineNode</c>（注册表产出）。
/// 这解释了原工具为何有两个格式化器 —— 不是重复代码，是两个类型。<b>合并类型属单独决定，本次不动。</b>
/// </remarks>
/// </summary>
public sealed record CodeOutlineOutcome(
    bool Success,
    string? Error,
    CodeOutlineOrigin Origin,
    IReadOnlyList<CSharpOutlineNode> CSharpNodes,
    IReadOnlyList<PuddingCodeIntelligence.Contracts.OutlineNode> OutlinerNodes,
    int TotalCount,
    bool Truncated,
    bool HasSyntaxErrors)
{
    /// <summary>失败：<paramref name="error"/> 必须是可直接回给调用方的文本。</summary>
    public static CodeOutlineOutcome Failed(string error) =>
        new(false, error, CodeOutlineOrigin.CSharp, [], [], 0, false, false);

    /// <summary>C# 路径成功。</summary>
    public static CodeOutlineOutcome FromCSharp(
        IReadOnlyList<CSharpOutlineNode> nodes,
        int totalCount,
        bool truncated,
        bool hasSyntaxErrors) =>
        new(true, null, CodeOutlineOrigin.CSharp, nodes, [], totalCount, truncated, hasSyntaxErrors);

    /// <summary>注册表 outliner 路径成功。</summary>
    public static CodeOutlineOutcome FromOutliner(
        IReadOnlyList<PuddingCodeIntelligence.Contracts.OutlineNode> nodes) =>
        new(true, null, CodeOutlineOrigin.RegisteredOutliner, [], nodes, nodes.Count, false, false);
}

/// <summary>
/// <c>code_outline</c> 的数据获取层：读源码、选解析路径、判定严重语法错误、决定截断。
/// <para>
/// <b>不含任何排版</b>：树形文本、JSON 字段顺序、缩进字符都在工具层。
/// </para>
/// </summary>
public interface ICodeOutlineService
{
    public const int MaxTopLevelTypes = 30;

    /// <summary>为 <paramref name="fullPath"/> 生成结构。</summary>
    /// <param name="fullPath">已规范化的绝对路径。</param>
    /// <param name="displayPath">用户原样给出的路径，只用于错误信息回显。</param>
    Task<CodeOutlineOutcome> OutlineAsync(
        string fullPath,
        string displayPath,
        CancellationToken cancellationToken);
}
