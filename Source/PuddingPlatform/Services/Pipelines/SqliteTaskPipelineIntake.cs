using System.Data;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using PuddingCode.Pipelines;
using PuddingPlatform.Data.Entities;
using PuddingPipelineDsl;

namespace PuddingPlatform.Services.Pipelines;

public sealed partial class SqliteTaskPipelineService
{
    private const string CollectIssueNodeId = "collect-issue";

    private static bool IsIssueIntake(PipelineNodeSpec node) => node.NodeId == CollectIssueNodeId
        && string.Equals(node.Kind, PipelineNodeKinds.Tool, StringComparison.OrdinalIgnoreCase)
        && string.Equals(node.ComponentType, "builtin.task.intake", StringComparison.OrdinalIgnoreCase);

    private static bool IsTaskCreated(PipelineTriggerSourceKind kind, string adapter, string eventType) =>
        kind == PipelineTriggerSourceKind.InternalDomain && adapter == "task_ledger"
        && string.Equals(eventType, "task.created", StringComparison.OrdinalIgnoreCase);

    // 只投影当前启动事务已经核对过工作区和执行归属的任务字段，不扩大通用事件的可见范围。
    private static readonly Dictionary<string, Func<WorkspaceTaskEntity, string?>> IssueFields = new()
    {
        ["taskId"] = t => t.TaskId,
        ["title"] = t => t.Title,
        ["description"] = t => t.Description,
        ["acceptanceCriteria"] = t => t.AcceptanceCriteria
    };

    private static PipelineGraphDocument WithIssueInputMappings(PipelineGraphDocument graph)
    {
        bool NeedsMapping(PipelineTriggerSpec trigger) =>
            IsTaskCreated(trigger.SourceKind, trigger.SourceAdapter, trigger.EventType)
            && IssueFields.Keys.Any(key => trigger.InputMappings?.GetValueOrDefault(key) != "$.task." + key);

        if (!graph.Triggers.Any(NeedsMapping)) return graph;
        return graph with
        {
            Triggers = graph.Triggers.Select(trigger =>
            {
                if (!NeedsMapping(trigger)) return trigger;
                var mappings = trigger.InputMappings?.ToDictionary() ?? new Dictionary<string, string>();
                foreach (var key in IssueFields.Keys) mappings[key] = "$.task." + key;
                return trigger with { InputMappings = mappings };
            }).ToArray()
        };
    }

    private static string MapIssueInput(string? payloadJson, WorkspaceTaskEntity? task)
    {
        var input = TryParseJson(payloadJson) is { ValueKind: JsonValueKind.Object } payload
            ? JsonObject.Create(payload)! : new JsonObject();
        foreach (var (key, read) in IssueFields)
            input[key] = task == null ? null : read(task);
        input.Remove("initialPrompt");
        return input.ToJsonString(ReadableJsonOptions);
    }

    private static string? BuildInitialInputPayloadJson(
        string? rawInputPayloadJson,
        string title,
        string? taskId,
        string? initialPrompt)
    {
        var hasRaw = !string.IsNullOrWhiteSpace(rawInputPayloadJson);
        var hasPrompt = !string.IsNullOrWhiteSpace(initialPrompt);
        if (!hasRaw && !hasPrompt)
            return null;

        if (hasRaw)
        {
            var trimmed = rawInputPayloadJson!.Trim();
            if (!hasPrompt)
                return trimmed;

            try
            {
                if (JsonNode.Parse(trimmed) is JsonObject obj)
                {
                    if (!obj.ContainsKey("initialPrompt") || string.IsNullOrWhiteSpace(obj["initialPrompt"]?.ToString()))
                        obj["initialPrompt"] = initialPrompt!.Trim();
                    if (!obj.ContainsKey("title") && !string.IsNullOrWhiteSpace(title))
                        obj["title"] = title;
                    if (!obj.ContainsKey("taskId") && !string.IsNullOrWhiteSpace(taskId))
                        obj["taskId"] = taskId;
                    return obj.ToJsonString(ReadableJsonOptions);
                }
            }
            catch
            {
                // 非对象 JSON 保留原始载荷
            }

            return trimmed;
        }

        var synthesized = new JsonObject
        {
            ["title"] = title,
            ["initialPrompt"] = initialPrompt!.Trim()
        };
        if (!string.IsNullOrWhiteSpace(taskId))
            synthesized["taskId"] = taskId;
        return synthesized.ToJsonString(ReadableJsonOptions);
    }

    private static (string Json, string SummaryMarkdown) BuildIntakeDocument(
        TaskPipelineRunRecord run,
        TaskPipelineNodeRunRecord nodeRun)
    {
        var intakeObj = new JsonObject();

        if (!string.IsNullOrWhiteSpace(run.InputPayloadJson))
        {
            var raw = run.InputPayloadJson.Trim();
            try
            {
                var parsed = JsonNode.Parse(raw);
                if (parsed is JsonObject parsedObj)
                {
                    foreach (var kv in parsedObj)
                        intakeObj[kv.Key] = kv.Value?.DeepClone();
                }
                else if (parsed is not null)
                {
                    intakeObj["payload"] = parsed;
                }
            }
            catch
            {
                intakeObj["rawPayload"] = raw;
            }
        }

        var nodeUserPrompt = string.Join(
            "\n\n",
            nodeRun.Messages
                .Where(m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(m.Role, "steering", StringComparison.OrdinalIgnoreCase))
                .Select(m => m.Content.Trim())
                .Where(c => c.Length > 0));

        if (!intakeObj.ContainsKey("runId"))
            intakeObj["runId"] = run.RunId;
        if (!intakeObj.ContainsKey("workspaceId"))
            intakeObj["workspaceId"] = run.WorkspaceId;
        if ((!intakeObj.ContainsKey("title") || string.IsNullOrWhiteSpace(intakeObj["title"]?.ToString()))
            && !string.IsNullOrWhiteSpace(run.Title))
            intakeObj["title"] = run.Title;
        if (!intakeObj.ContainsKey("taskId") && !string.IsNullOrWhiteSpace(run.TaskId))
            intakeObj["taskId"] = run.TaskId;
        if ((!intakeObj.ContainsKey("initialPrompt") || string.IsNullOrWhiteSpace(intakeObj["initialPrompt"]?.ToString()))
            && !string.IsNullOrWhiteSpace(nodeUserPrompt))
            intakeObj["initialPrompt"] = nodeUserPrompt;
        if (!intakeObj.ContainsKey("collectedAtUtc"))
            intakeObj["collectedAtUtc"] = DateTimeOffset.UtcNow.ToString("O");

        string? Text(string key) => intakeObj[key] is JsonValue value && value.TryGetValue<string>(out var text)
            && !string.IsNullOrWhiteSpace(text) ? text : null;

        var promptPreview = intakeObj["initialPrompt"]?.ToString()
            ?? intakeObj["description"]?.ToString()
            ?? intakeObj["issue"]?.ToString();
        if (nodeRun.NodeId == CollectIssueNodeId)
        {
            // 触发器自动生成的提示只描述事件，不能替代正文。手动启动仍允许直接输入需求。
            promptPreview = Text("description") ?? (run.TriggerEventId == null ? Text("issue") ?? nodeUserPrompt : null);
            if (string.IsNullOrWhiteSpace(promptPreview))
                throw new InvalidOperationException("缺少任务正文，已停止自动修复。请补充问题描述和复现步骤后重新发起流水线。");
        }

        var json = intakeObj.ToJsonString(ReadableJsonOptions);
        var byteCount = Encoding.UTF8.GetByteCount(json);

        var sb = new StringBuilder();
        sb.AppendLine($"已完成上游输入收集并写入隔离目录 `intake.json`（{byteCount} 字节）。");
        if (!string.IsNullOrWhiteSpace(run.Title))
            sb.AppendLine($"- 任务标题：{run.Title}");
        if (!string.IsNullOrWhiteSpace(promptPreview))
        {
            sb.AppendLine("- 初始需求/输入摘要：");
            sb.AppendLine(Truncate(promptPreview.Trim(), 2000));
        }
        if (nodeRun.NodeId == CollectIssueNodeId && Text("acceptanceCriteria") is { } criteria)
        {
            sb.AppendLine("- 验收标准：");
            sb.AppendLine(Truncate(criteria.Trim(), 1500));
        }

        return (json, sb.ToString().Trim());
    }

    private static string? TryResolveExplicitRepositoryRoot(TaskPipelineRunRecord run, PipelineGraphDocument def)
    {
        if (!string.IsNullOrWhiteSpace(run.InputPayloadJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(run.InputPayloadJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var key in new[] { "repositoryPath", "repoPath", "projectRoot" })
                    {
                        if (doc.RootElement.TryGetProperty(key, out var prop)
                            && prop.ValueKind == JsonValueKind.String)
                        {
                            var candidate = prop.GetString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(candidate) && Directory.Exists(candidate))
                                return Path.GetFullPath(candidate);
                        }
                    }
                }
            }
            catch
            {
                // 忽略非 JSON 或无效路径
            }
        }

        foreach (var key in new[] { "repositoryPath", "repoPath", "projectRoot" })
        {
            if (def.Metadata.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val))
            {
                var candidate = val.Trim();
                if (Directory.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
        }

        return null;
    }

    private static readonly JsonSerializerOptions ReadableJsonOptions = new(PipelineDslJson.Options)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}
