using System.Text.Json;
using System.Text.RegularExpressions;

namespace PuddingPipelineDsl;

/// <summary>子工作流模板由计划指定。上游数据只能决定工作项，不能改写要调用的模板。</summary>
public sealed record PipelineWorkflowCall(IReadOnlyList<string> GraphIds, string? ItemsFrom)
{
    public const int MaxItems = 32;

    public static PipelineWorkflowCall Parse(string parentGraphId, IReadOnlyDictionary<string, string> config)
    {
        var single = config.GetValueOrDefault("graphId")?.Trim();
        var many = config.GetValueOrDefault("graphIds");
        var path = config.GetValueOrDefault("itemsFrom")?.Trim();
        if (string.IsNullOrEmpty(single) == string.IsNullOrWhiteSpace(many))
            throw new InvalidOperationException("请指定一个工作流 graphId 或一组工作流 graphIds。");
        string[] ids;
        try
        {
            ids = !string.IsNullOrEmpty(single) ? [single] : JsonSerializer.Deserialize<string[]>(many!) ?? [];
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("graphIds 必须是工作流编号数组。");
        }
        if (ids.Length is 0 or > MaxItems || ids.Any(string.IsNullOrWhiteSpace))
            throw new InvalidOperationException($"请选择 1 到 {MaxItems} 个有效工作流。");
        ids = ids.Select(id => id.Trim()).ToArray();
        if (ids.Contains(parentGraphId, StringComparer.Ordinal) || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
            throw new InvalidOperationException("不能调用自身或重复选择同一工作流。");
        if (path is not null && (string.IsNullOrEmpty(single) || path.Length > 512
            || !Regex.IsMatch(path, $@"\A(?=(?:input|outputs)[.\[]){PipelineTemplateRenderer.PathPattern}\z", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250))))
            throw new InvalidOperationException("批量调用需要单个 graphId 和指向 input 或 outputs 数组的 itemsFrom 路径。");
        return new(ids, path);
    }

    public IReadOnlyList<(string GraphId, JsonElement? Item)> Expand(PipelineExpressionContext context)
    {
        if (ItemsFrom is null) return GraphIds.Select(id => (id, (JsonElement?)null)).ToArray();
        if (!PipelineTemplateRenderer.TryResolveValue(ItemsFrom, context, out var items)
            || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() is 0 or > MaxItems)
            throw new InvalidOperationException($"路径 {ItemsFrom} 必须包含 1 到 {MaxItems} 条需求。");
        var calls = new List<(string, JsonElement?)>();
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind switch
                {
                    JsonValueKind.String => string.IsNullOrWhiteSpace(item.GetString()),
                    JsonValueKind.Object => !item.EnumerateObject().Any(),
                    _ => true
                })
                throw new InvalidOperationException($"第 {calls.Count + 1} 条需求必须是非空文本或对象。");
            calls.Add((GraphIds[0], item));
        }
        return calls;
    }
}
