namespace PuddingCodeIntelligence.CSharp;

/// <summary>
/// 决定这一轮真正需要交给 <c>OpenProjectAsync</c> 的项目集合。
/// <para>
/// <b>为什么需要它</b>：MSBuild 在打开一个项目时，会把**它引用的项目作为依赖一并装载**。
/// 于是按 <c>.csproj</c> 列表逐个显式打开时，后出现的被引用项目其实已经在工作区里，
/// <c>OpenProjectAsync</c> 必然抛 <c>ArgumentException</c>（"…已经是工作区的一部分"）。
/// 那不是失败，却意味着**同一份 MSBuild 评估白做了一遍**：读入整套引用程序集、
/// 重新求值属性与目标。实测日志里该异常与"每轮 4 reindex × 几十个项目"叠加，
/// 直接表现为进程读几百 MB/s、CPU 常忙（2026-10-28 现场数据）。
/// </para>
/// <para>
/// 每次打开工作区独立维护路径集合。只比较路径，不读文件系统或依赖 Roslyn。
/// </para>
/// </summary>
internal sealed class ProjectOpenPlanner
{
    private readonly HashSet<string> _known = new(PathComparer);

    public void MarkLoaded(IEnumerable<string?> paths)
    {
        foreach (var path in paths)
            if (!string.IsNullOrWhiteSpace(path))
                _known.Add(Normalize(path));
    }

    // 必须惰性遍历。打开上一项后，调用方会把新装载的依赖加入同一个集合。
    public IEnumerable<string> PlanOpenOrder(IEnumerable<string>? candidates)
    {
        if (candidates is null)
            yield break;

        foreach (var path in candidates)
            if (!string.IsNullOrWhiteSpace(path) && _known.Add(Normalize(path)))
                yield return path;
    }

    /// <summary>
    /// 路径比较口径。<b>必须是大小写不敏感</b>：Windows 上
    /// <c>Source\Foo\Foo.csproj</c> 与 <c>source\foo\foo.csproj</c> 是同一个文件，
    /// 用序数比较会把同一个项目当成两个，去重直接失效（静默，不报错）。
    /// </summary>
    private static StringComparer PathComparer => StringComparer.OrdinalIgnoreCase;

    /// <summary>
    /// 归一化为可比较的键：相对路径转绝对、统一目录分隔符、去掉尾随分隔符。
    /// 归一化失败（非法路径）时退回原始字符串——宁可不去重，也不要因为一条坏路径
    /// 把整批项目丢掉。
    /// </summary>
    private static string Normalize(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            full = full.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            var trimmed = full.TrimEnd(Path.DirectorySeparatorChar);
            return trimmed.Length == 0 ? full : trimmed;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }
}
