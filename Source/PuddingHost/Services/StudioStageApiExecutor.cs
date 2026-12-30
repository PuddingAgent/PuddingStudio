using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingPlatform.Services.Tasks;
using PuddingRuntime.Services;

namespace PuddingHost.Services;

/// <summary>One fresh runtime session per stage attempt. Neither tool nor invocation state is shared across jobs.</summary>
internal sealed class StudioStageApiExecutor(IServiceProvider services, ILlmResolver resolver,
    ILlmInvocationService invocations, IToolInvocationService runtime, IAgentFirewall firewall) : IStageExecutor
{
    private static readonly ObjectFactory CreateLoop = ActivatorUtilities.CreateFactory(
        typeof(AgentExecutionService), [typeof(ILlmInvocationService), typeof(IToolInvocationService)]);

    public string SourceKind => "api";

    public async Task<string> RunAsync(StageTurn turn, CancellationToken ct)
    {
        var stage = turn.Stage;
        var writer = stage.StageKey == "implement";
        if (writer && (!turn.AllowCodeWrite || turn.WriteScopes.Length == 0))
            throw new StageException("stage.write_scope_conflict");
        var route = await resolver.ResolveRouteAsync($"{stage.ProviderId}/{stage.ModelId}", ct: ct);
        if (route.ProviderId != stage.ProviderId || route.ModelId != stage.ModelId)
            throw new StageException("stage.model_unavailable");
        var parameters = stage.ModelParameters;
        var config = route.Config with
        {
            ProviderId = route.ProviderId, ModelId = route.ModelId,
            Temperature = parameters?.Temperature ?? route.Config.Temperature,
            ReasoningEffort = parameters?.ReasoningEffort ?? route.Config.ReasoningEffort,
            ThinkingMode = parameters?.ThinkingMode ?? route.Config.ThinkingMode,
            MaxOutputTokens = parameters?.MaxOutputTokens is { } tokens
                ? Math.Min(tokens, route.Config.MaxOutputTokens ?? tokens) : route.Config.MaxOutputTokens
        };
        var tools = new StageApiTools(turn, runtime, firewall,
            services.GetRequiredService<IAgentAccessLevelService>(), services.GetRequiredService<IRuntimeControlService>());
        var definitions = tools.Definitions();
        var tasks = services.GetService<TaskStageService>();
        var calls = new StageCalls(invocations, definitions, config, stage.MaxRounds,
            token => tasks?.ShouldPauseAsync(turn.WorkspaceId, stage.TaskId, token) ?? Task.FromResult(false));
        var loop = (AgentExecutionService)CreateLoop(services, [calls, tools]);
        string[] names = definitions.Select(x => x.Name).ToArray();
        string[] gated = writer ? ["file_write", "file_patch", "terminal_start"] : [];
        var request = new RuntimeDispatchRequest
        {
            WorkspaceId = turn.WorkspaceId, UserId = turn.UserId, SessionId = "stage-" + stage.RunId,
            AgentInstanceId = stage.AgentId, AgentTemplateId = "general-assistant", WorkingDirectory = turn.Directory,
            MessageText = turn.Prompt, MaxRounds = stage.MaxRounds, MaxElapsedSeconds = stage.TimeoutSeconds,
            ExecutionDeadlineUtc = stage.StartedAtUtc?.AddSeconds(stage.TimeoutSeconds),
            AllowAgentCreation = false, AllowSubDelegation = false, LlmConfig = config,
            LlmProfile = new() { ProviderId = route.ProviderId, ModelId = route.ModelId, ProfileId = "stage." + stage.RunId },
            ToolDefinitions = definitions, PreloadToolIds = names,
            CapabilityPolicy = new()
            {
                AllowFileWrite = writer, AllowShellExecution = writer, AllowNetworkAccess = true,
                EnforceToolAllowlist = true, AllowedToolNames = names.Union(gated).ToArray(),
                DefaultToolNames = names.Except(gated).ToArray(), RequiresGrantToolNames = gated
            }
        };
        RuntimeDispatchResult result;
        try { result = await loop.ExecuteAsync(request, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && calls.WaitingForFirstOutput && !tools.Called)
        {
            throw new StageInfrastructureException("no_output_timeout");
        }
        if (tools.ScopeViolation) throw new StageException("stage.write_scope_conflict");
        if (calls.Failure != null) throw new StageInfrastructureException(calls.Failure);
        if (ct.IsCancellationRequested && calls.WaitingForFirstOutput && !tools.Called)
            throw new StageInfrastructureException("no_output_timeout");
        ct.ThrowIfCancellationRequested();
        if (!result.IsSuccess || string.IsNullOrWhiteSpace(result.ReplyText))
            throw new StageException("stage.execution_failed");
        return result.ReplyText;
    }

    // The ordinary loop merges dynamic tools into its catalog. Freeze the wire surface as well as
    // enforcing it at invocation time. Provider failure codes never come from model-generated text.
    private sealed class StageCalls(ILlmInvocationService inner, LlmToolDefinition[] definitions,
        LlmConfig config, int limit, Func<CancellationToken, Task<bool>> shouldPause) : ILlmInvocationService
    {
        private int rounds;
        private bool output;
        public bool WaitingForFirstOutput => rounds > 0 && !output;
        public string? Failure { get; private set; }

        public async Task<LlmInvocationResult> InvokeAsync(LlmInvocationRequest request, CancellationToken ct = default)
        {
            if (++rounds > limit || Failure != null)
                return new() { Success = false, Error = "stage.round_limit" };
            if (await shouldPause(ct))
                throw new StageException("stage.budget_exhausted");
            var result = await inner.InvokeAsync(request with { Tools = definitions, ConfigOverride = config }, ct);
            output |= result.ToolCalls.Count > 0 || !string.IsNullOrEmpty(result.ReplyText) ||
                !string.IsNullOrEmpty(result.ReasoningContent);
            if (!result.Success && result.ErrorCode is "rate_limited" or "insufficient_balance" or "circuit_open")
                Failure = result.ErrorCode;
            if (!result.Success && result.ErrorCode == "provider_timeout" && !output)
                Failure = "no_output_timeout";
            // The stage wire contract is raw JSON. The buffered loop expects its DONE envelope.
            if (result.Success && result.ToolCalls.Count == 0 && result.ReplyText is { } text)
            {
                try
                {
                    using var json = JsonDocument.Parse(text);
                    if (json.RootElement.ValueKind == JsonValueKind.Object &&
                        (json.RootElement.TryGetProperty("items", out _) || json.RootElement.TryGetProperty("decision", out _)))
                        return result with { ReplyText = JsonSerializer.Serialize(new { status = "DONE", message = text }) };
                }
                catch (JsonException) { /* Normal AgentLoop completion policy handles free text. */ }
            }
            return result;
        }

        public IAsyncEnumerable<StreamDelta> InvokeStreamAsync(LlmInvocationRequest request, CancellationToken ct = default)
            => throw new NotSupportedException("Stages use buffered AgentLoop execution.");
    }
}
