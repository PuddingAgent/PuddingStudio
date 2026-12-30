using System.Text.Json;
using System.Text.Json.Nodes;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingPlatform.Services.Tasks;

namespace PuddingHost.Services;

/// <summary>Apply to the built-in task session only. Persisted templates and resident grants are unchanged.</summary>
internal static class BuiltInCrewTools
{
    private static readonly string[] TaskTools = ["task_get", "task_comments", "task_claim", "task_comment", "task_update", "publish_artifact"];

    internal static CapabilityPolicy ForTurn(AgentInstanceManifest? manifest, string workspace, string agent,
        CapabilityPolicy? inherited)
    {
        if (!CrewTaskAccess.IsWorker(manifest, workspace, agent))
            return new() { EnforceToolAllowlist = true };

        var policy = inherited ?? new CapabilityPolicy();
        var names = policy.AllowedToolNames.Count > 0 || policy.EnforceToolAllowlist
            ? policy.AllowedToolNames.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : policy.GetAllEffectiveToolNames();

        // A general-purpose process can write outside its cwd. Do not inherit a template's terminal
        // until process-level write confinement is available, including for workers in full-access mode.
        names.RemoveWhere(name => name.Equals("shell", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("terminal_", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("manage_tasks", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("manage_agents", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("task_", StringComparison.OrdinalIgnoreCase) &&
                !TaskTools.Contains(name, StringComparer.OrdinalIgnoreCase));
        if (!policy.EnforceToolAllowlist)
        {
            names.UnionWith(TaskTools);
            names.Add("search_tools");
        }
        var grants = policy.RequiresGrantToolNames.Where(names.Contains).ToArray();
        return policy with
        {
            AllowShellExecution = false, EnforceToolAllowlist = true, AllowedToolNames = names.ToArray(),
            DefaultToolNames = names.Except(grants, StringComparer.OrdinalIgnoreCase).ToArray(),
            RequiresGrantToolNames = grants
        };
    }

    private const string ShellNotice =
        "内置编码队员无法限制命令进程的写入范围，已关闭 Shell 和终端。需要编译或测试时，请另派可在隔离工作树执行的命令行队员。";

    // Built-in managers choose the worker type from the function description before calling batch_spawn.
    internal static IReadOnlyList<LlmToolDefinition>? DescribeSpawn(IReadOnlyList<LlmToolDefinition>? tools)
    {
        if (tools == null || !tools.Any(t => t.Name == "manage_agents")) return tools;
        return tools.Select(t => t.Name == "manage_agents"
            ? t with { Description = t.Description + " " + ShellNotice } : t).ToArray();
    }

    internal static JsonElement SpawnNotice(JsonElement result)
    {
        if (!result.TryGetProperty("spawned", out var workers) || !workers.EnumerateArray().Any(w =>
                w.GetProperty("driver").GetString() == "builtin" && w.GetProperty("role_tag").GetString() == "coder"))
            return result;
        var receipt = JsonSerializer.Deserialize<JsonObject>(result)!;
        receipt["shell_notice"] = ShellNotice;
        return JsonSerializer.SerializeToElement(receipt);
    }
}
