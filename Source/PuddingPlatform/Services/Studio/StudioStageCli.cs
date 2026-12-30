using System.Text.Json;
using PuddingCliRuntime;
using PuddingCode.Configuration;
using PuddingCode.Tasks;
using PuddingPlatform.Services.Models;
using PuddingPlatform.Services.Tasks;

namespace PuddingHost.Services;

/// <summary>Launch only a currently authorized, independently discovered system installation.</summary>
internal sealed class StudioStageCli(CliProviderService providers, PuddingDataPaths paths,
    PuddingCode.Abstractions.ITokenUsageRecorder? usageRecorder = null) : IStageExecutor
{
    public string SourceKind => "cli";

    public async Task<string> RunAsync(StageTurn turn, CancellationToken ct)
    {
        var stage = turn.Stage;
        var provider = await providers.GetAsync(stage.ProviderId!, ct);
        if (!provider.IsEnabled || !provider.Models.Any(m => m.Enabled && m.ModelId == stage.ModelId) ||
            !providers.Scan().Any(tool => CliProviderService.Matches(provider, tool)))
            throw new StageException("stage.model_unavailable");
        var install = new StudioCliInstallation(turn.WorkspaceId, null, turn.UserId, provider.Driver,
            provider.Executable, provider.Node, provider.DesktopAccount, InstallationId: provider.ProviderId);
        var runId = stage.RunId!;
        var writer = stage.StageKey == "implement" && turn.AllowCodeWrite && turn.WriteScopes.Length > 0;
        var state = Directory.CreateDirectory(Path.Combine(paths.RuntimeRoot, "stage-cli", runId)).FullName;
        var launch = StudioCliCatalog.CreateLaunch(install, Path.Combine(state, "receipt.sqlite"),
            TimeSpan.FromSeconds(stage.TimeoutSeconds)) with
        {
            Directory = turn.Directory, Session = new(null, state, stage.ModelId)
            {
                Parameters = JsonSerializer.SerializeToElement(stage.ModelParameters, JsonSerializerOptions.Web)
            },
            PeerReply = true, PeerReadOnly = !writer, PeerNativeTools = writer
        };
        var output = false;
        CliReceipt receipt;
        try
        {
            receipt = await new HostedCliProcess(launch).RunAsync(runId, turn.Prompt, [],
                (_, _, _, _) => Task.FromResult(new CliToolResult(false, "cli.tool_denied")), ct,
                (text, _) => { output |= !string.IsNullOrWhiteSpace(text); return ValueTask.CompletedTask; });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && !output)
        {
            throw new StageInfrastructureException("no_output_timeout");
        }
        if (!receipt.Completed)
        {
            var reason = receipt switch
            {
                { Reason: "cli.rate_limited" } or { Diagnostic.ProviderCode: 429 } or { Diagnostic.ProviderStatus: "RESOURCE_EXHAUSTED" } => "rate_limited",
                { Reason: "cli.insufficient_balance" } or { Diagnostic.ProviderCode: 402 } or { Diagnostic.Cause: "insufficient_balance" } => "insufficient_balance",
                { Reason: "cli.unavailable" or "cli.launch_failed" } when !output => "cli_start_failed",
                { Reason: "cli.timeout" } when !output => "no_output_timeout",
                _ => null
            };
            if (reason != null) throw new StageInfrastructureException(reason);
            throw new StageException("stage.execution_failed");
        }
        if (string.IsNullOrWhiteSpace(receipt.Text)) throw new StageException("stage.evidence_incomplete");
        var answer = JsonSerializer.Deserialize<CliNativeAnswer>(receipt.Text, JsonSerializerOptions.Web);
        if (answer == null || string.IsNullOrWhiteSpace(answer.Text)) throw new StageException("stage.evidence_incomplete");
        if (usageRecorder != null && answer.Usage != null)
            await usageRecorder.RecordRequiredAsync(TaskCostGuard.FromCli(answer.Usage), "stage_cli", runId,
                turn.WorkspaceId, "stage-" + runId, stage.ProviderId, answer.ModelId ?? stage.ModelId);
        if (answer.ModelId != null && !string.Equals(answer.ModelId, stage.ModelId, StringComparison.OrdinalIgnoreCase))
            throw new StageException("stage.model_unavailable");
        return answer.Text;
    }
}
