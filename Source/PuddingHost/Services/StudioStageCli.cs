using System.Text.Json;
using PuddingCliRuntime;
using PuddingCode.Configuration;
using PuddingCode.Tasks;
using PuddingPlatform.Services.Tasks;

namespace PuddingHost.Services;

/// <summary>One stage per isolated turn. No chat history, peer delegation or management tools.</summary>
internal sealed class StudioStageCli(StudioCliCatalog catalog, PuddingDataPaths paths) : IStageCli
{
    public async Task<string> RunAsync(string ws, string user, TaskStage stage, string cwd, string prompt, CancellationToken ct)
    {
        var agent = stage.AgentId ?? throw new StageException("stage.agent_busy", 409);
        var install = catalog.Find(ws, agent, user, out var manifest);
        if (install == null || manifest is not { IsEnabled: true, IsFrozen: false, ReclaimedAtUtc: null } ||
            manifest.WorkspaceId != ws || manifest.AgentInstanceId != agent || manifest.CliModelId != stage.ModelId ||
            manifest.BoundTaskId != null && manifest.BoundTaskId != stage.TaskId ||
            !File.Exists(paths.WorkspaceAgentRefFile(ws, agent))) throw new StageException("stage.model_tier_forbidden");
        var runId = stage.RunId!;
        var writer = stage.StageKey == "implement";
        var state = Directory.CreateDirectory(Path.Combine(paths.RuntimeRoot, "stage-cli", runId)).FullName;
        var launch = StudioCliCatalog.CreateLaunch(install, Path.Combine(state, "receipt.sqlite"),
            TimeSpan.FromSeconds(stage.TimeoutSeconds)) with
        {
            Directory = cwd, Session = new(null, state, stage.ModelId), PeerReply = true,
            PeerReadOnly = !writer, PeerNativeTools = writer
        };
        var receipt = await new HostedCliProcess(launch).RunAsync(runId, prompt, [],
            (_, _, _, _) => Task.FromResult(new CliToolResult(false, "cli.tool_denied")), ct);
        if (!receipt.Completed || string.IsNullOrWhiteSpace(receipt.Text)) throw new StageException("stage.execution_failed");
        var answer = JsonSerializer.Deserialize<CliNativeAnswer>(receipt.Text, JsonSerializerOptions.Web);
        if (answer == null || string.IsNullOrWhiteSpace(answer.Text)) throw new StageException("stage.evidence_incomplete");
        if (answer.ModelId?.Contains("flash", StringComparison.OrdinalIgnoreCase) == true &&
            stage.StageKey is "plan" or "implement" or "verify") throw new StageException("stage.model_tier_forbidden");
        return answer.Text;
    }
}
