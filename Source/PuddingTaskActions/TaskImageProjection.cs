using System.Text.Json;
using PuddingCode.Tasks;

namespace PuddingRuntime.Services.TaskTools;

/// <summary>Only the selected card may supply an image. A missing id must never become an automatic read.</summary>
public sealed record TaskImageRequest(string TaskId, string ArtifactId)
{
    public static TaskImageRequest From(string? taskId, string? artifactId) =>
        !string.IsNullOrWhiteSpace(taskId) && !string.IsNullOrWhiteSpace(artifactId)
            ? new(taskId, artifactId)
            : throw new TaskStoreException(TaskErrorCode.PolicyInvalid, "请填写 task_id 和 artifact_id。");
}

/// <summary>Both wire formats keep the same public camelCase image metadata. No file paths or image bytes.</summary>
public static class TaskImageProjection
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static JsonElement Attach(JsonElement result, TaskImageBatch batch)
    {
        if (batch.Omitted.Count == 0 && batch.Attached.Count == 0) return result;
        var fields = result.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
        if (batch.Attached.Count > 0)
            fields["attachedImages"] = JsonSerializer.SerializeToElement(batch.Attached.Select(f => f.Source), Json);
        if (batch.Omitted.Count > 0)
            fields["omittedImages"] = JsonSerializer.SerializeToElement(batch.Omitted, Json);
        if (batch.Notice != null) fields["imageNotice"] = JsonSerializer.SerializeToElement(batch.Notice);
        return JsonSerializer.SerializeToElement(fields);
    }
}
