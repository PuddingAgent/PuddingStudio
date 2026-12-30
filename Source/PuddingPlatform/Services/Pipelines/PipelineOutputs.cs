using PuddingCode.Pipelines;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;
using PuddingPipelineRouting;
using PuddingWorkspaceIsolation.Contracts;
using System.Text.Json;

namespace PuddingPlatform.Services.Pipelines;

internal static class PipelineOutputs
{
    internal static PipelineOperatorOutput? ResolveOperator(PipelineNodeSpec node, PipelineOperatorEvalResult result)
        => !result.Succeeded ? null : node.Kind.ToLowerInvariant() switch
        {
            "judge" when result.Probability is >= 0 and <= 1 => PipelineOperatorOutput.Judge(node.Config,result.Probability.Value,result.Confidence),
            "scorer" when result.Score.HasValue && double.IsFinite(result.Score.Value) => PipelineOperatorOutput.Scorer(node.Config,result.Score.Value,result.Confidence),
            "classifier" => PipelineOperatorOutput.Classifier(node.Config,result.SelectedLabel,result.Confidence),
            _ => null
        };

    internal static readonly JsonSerializerOptions SchemaOptions = new(PipelineDslJson.Options)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    internal static string? ValidateOutput(PipelineNodeSpec node, string outputJson)
    {
        if (string.IsNullOrWhiteSpace(node.OutputSchemaJson)) return null;
        try
        {
            var declaration = JsonSerializer.Deserialize<JsonElement>(node.OutputSchemaJson);
            if (declaration.ValueKind == JsonValueKind.True) return null;
            if (declaration.ValueKind == JsonValueKind.False) return "输出 schema 为 false";
            var schema = declaration.Deserialize<PuddingCode.Tools.Definitions.JsonSchema>(SchemaOptions)!;
            var output = JsonSerializer.Deserialize<JsonElement>(outputJson);
            var field = node.Kind switch
            {
                PipelineNodeKinds.SubAgent or PipelineNodeKinds.MainAgent => "structuredOutput",
                PipelineNodeKinds.Transform => "value",
                _ => null
            };
            if (field is not null) output = output.GetProperty(field);
            return schema.Validate(output).FirstOrDefault();
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException or System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            return ex.Message;
        }
    }

    internal static string DefaultOutput(PipelineNodeSpec node, TaskPipelineRunRecord run, WorkspaceIsolationSnapshot snapshot,
        string reply, PipelineVerificationOutcome outcome, PipelineNodeAgentTurnResult? turn)
    {
        object value = node.Kind switch
        {
            PipelineNodeKinds.Tool => new { result = ChildPipelineStore.ParseJsonOrText(reply) },
            PipelineNodeKinds.HumanGate => new { decision = "pending", comment = "", editedHandoff = "" },
            PipelineNodeKinds.EventEmit => new { eventType = node.EmitEventType ?? $"workflow.{node.NodeId}.emitted", payload = ChildPipelineStore.TryParseJson(run.InputPayloadJson) },
            PipelineNodeKinds.Checker => new { decision = outcome.FinalDecision.ToString(), reasonCode = outcome.ReasonCode, summary = outcome.Summary },
            _ => new { summary = reply, changedFiles = snapshot.ChangedFiles, headCommitSha = snapshot.HeadCommitSha,
                verificationDecision = outcome.FinalDecision.ToString(), subAgentRunId = turn?.SubAgentRunId, structuredOutput = ChildPipelineStore.TryParseJson(reply) }
        };
        return JsonSerializer.Serialize(value);
    }
}
