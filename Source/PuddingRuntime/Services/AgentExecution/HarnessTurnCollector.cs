using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PuddingCode.Models;
using PuddingCode.Runtime;
using PuddingHarnessAudit;
using PuddingRuntime.Services.AgentLoop;
using PuddingRuntime.Services.Skills;

namespace PuddingRuntime.Services;

/// <summary>Turn-local, serial observer. Only typed facts cross the queue boundary.</summary>
internal sealed class HarnessTurnCollector(string sessionId, string? provider, string? model, Action<HarnessTurn> enqueue)
{
    // Developer builds often have the same InformationalVersion ("1.0.0"). The deterministic
    // module ID distinguishes different binaries without invoking git on the hot path.
    private static readonly string Version = (typeof(HarnessTurnCollector).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown")
        + "." + typeof(HarnessTurnCollector).Module.ModuleVersionId.ToString("N")[..12];

    private readonly List<RoundUsage> _rounds = [];
    private readonly List<ToolUse> _tools = [];
    private readonly List<ToolSpill> _spills = [];
    private readonly List<HookIntervention> _interventions = [];
    private readonly List<GuardrailHit> _guardrails = [];
    private readonly HashSet<string> _rules = [];
    private readonly HashSet<string> _changes = [];
    private readonly List<(int Index, string Path, string? Command)> _pending = [];
    private string? _lastCommand;
    private string? _inFlightTool;
    private int _requestHooks;
    internal PromptPrefixSnapshot? LastPrefix { get; set; }
    private ToolExposure? _exposure;
    private int _retries;
    private bool _steering;
    private AgentLoopStopReason _stop = AgentLoopStopReason.Failed;
    internal HashSet<string> GuidanceEvaluations { get; } = [];
    internal string[] GuidanceHits { get; set; } = [];

    // IDs are labels, never endpoint URLs, paths, free-form exception messages or arguments.
    private static string Label(string? value) =>
        value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':' or '+')
            ? value : "unknown";

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public void Stop(AgentLoopStopReason reason) => _stop = reason;
    public void Retry() => _retries++;
    public void Change(string reason) => _changes.Add(reason);
    public void Evaluated(string rule) => _rules.Add(rule);
    public void CostFeedback()
    {
        const string hook = nameof(ModelCostFeedbackHook);
        _rules.Add(hook + "/cost_feedback");
        _interventions.Add(new(_rounds.Count + 1, hook, "cost_feedback", false, "request"));
        _requestHooks++;
        Change("cost_feedback");
    }
    public void Steering(int count)
    {
        if (count <= 0) return;
        _steering = true;
        Change("steering");
    }

    public void Guard(string name, bool hit, int? round = null)
    {
        _rules.Add(name);
        if (hit) _guardrails.Add(new(round ?? Math.Max(1, _rounds.Count), name));
    }

    public void Request(PromptPrefixSnapshot prefix, int available, int visible, int evicted)
    {
        _exposure = new(available, visible, evicted, 0);
        if (prefix.PrefixChangeReason is { } reason)
            Change(reason switch
            {
                PrefixChangeReasons.CompactionCheckpoint => "compaction",
                PrefixChangeReasons.ToolSpecChanged => "toolExposure",
                _ => Label(reason)
            });
        bool? changed = null;
        if (LastPrefix is { } prev)
        {
            changed = prev.PrefixHash != prefix.PrefixHash || prev.HistoryAnchorHash != prefix.HistoryAnchorHash;
            if (prev.ToolSpecHash != prefix.ToolSpecHash) Change("toolExposure");
            if (prev.SystemPromptHash != prefix.SystemPromptHash) Change("system_prompt_changed");
            if (prev.HistoryAnchorHash != prefix.HistoryAnchorHash) Change("history_anchor_changed");
        }
        LastPrefix = prefix;
        _rounds.Add(new(_rounds.Count + 1, null, null, changed, [.. _changes]) { HookCount = _requestHooks });
        _requestHooks = 0;
        _changes.Clear();
        _pending.RemoveAll(p => _rounds.Count - _spills[p.Index].Round > 2);
    }

    public void Usage(TokenUsageDto? usage)
    {
        if (usage == null || _rounds.Count == 0) return;
        _rounds[^1] = _rounds[^1] with { PromptTokens = usage.PromptTokens, CachedTokens = usage.PromptCacheHitTokens };
    }

    public void BeginTool(string tool) => _inFlightTool = Label(tool);

    public void Tool(string tool, string? args, SkillResult result, bool blocked)
    {
        _inFlightTool = null;
        Guard("tool_blocked", blocked);
        Guard("execution_stalled", result.Metadata?.GetValueOrDefault("runtime_status") is "execution_stalled");
        _lastCommand = null;
        string? path = null;
        string? command = null;
        try
        {
            if (args is { Length: <= 65536 } && tool is "file_read" or "shell" or "terminal_start" or "terminal_execute")
            {
                using var doc = JsonDocument.Parse(args);
                var property = tool == "file_read" ? "path" : "command";
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var field in doc.RootElement.EnumerateObject())
                    {
                        if (field.Value.ValueKind != JsonValueKind.String ||
                            !field.Name.Equals(property, StringComparison.OrdinalIgnoreCase)) continue;
                        if (tool == "file_read") path = field.Value.GetString()?.Replace('\\', '/');
                        else command = field.Value.GetString();
                    }
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            // A malformed escape can fail GetString even when parsing the document succeeded.
            path = command = null;
        }
        if (!string.IsNullOrWhiteSpace(command))
            _lastCommand = Hash(string.Join(' ', command.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));

        _tools.Add(new(_rounds.Count, Label(tool), result.Success, result.Success ? null : Fingerprint(result, command)));
        foreach (var (index, relative, previousCommand) in _pending)
        {
            var spill = _spills[index];
            if (_rounds.Count - spill.Round is < 1 or > 2) continue;
            if (result.Success && path != null && (path.Equals(relative, StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/" + relative, StringComparison.OrdinalIgnoreCase)))
                _spills[index] = spill with { ReadBack = true };
            else if (!blocked && _lastCommand != null && previousCommand == _lastCommand && tool == spill.Tool)
                _spills[index] = spill with { Reran = true };
        }
    }

    private static string Fingerprint(SkillResult result, string? command)
    {
        var error = result.Error ?? "";
        bool Has(string token) => error.AsSpan()[..Math.Min(4096, error.Length)].Contains(token, StringComparison.OrdinalIgnoreCase)
            || result.Output.AsSpan()[..Math.Min(4096, result.Output?.Length ?? 0)].Contains(token, StringComparison.OrdinalIgnoreCase);
        if (command?.Contains("&&", StringComparison.Ordinal) == true && (Has("&&") || Has("InvalidEndOfLine")))
            return "shell_and_and";
        if (Has("permission") || Has("denied") || Has("拒绝访问")) return "permission";
        if (Has("timeout") || Has("timed out") || Has("超时")) return "timeout";
        if (Has("not found") || Has("不存在") || Has("找不到")) return "not_found";
        if (Has("syntax") || Has("ParserError") || Has("语法")) return "syntax";
        if (Has("argument") || Has("parameter") || Has("参数")) return "arguments";
        return $"exit_{result.ExitCode}";
    }

    public void Spill(string tool, string relativePath, int originalBytes, int inlineBytes, int limitBytes)
    {
        if (_rounds.Count == 0) return;
        _rounds[^1] = _rounds[^1] with { SpillCount = _rounds[^1].SpillCount + 1 };
        _pending.Add((_spills.Count, relativePath, _lastCommand));
        _spills.Add(new(_rounds.Count, Label(tool), originalBytes, inlineBytes, limitBytes, false, false));
    }

    public void Transform(IAgentLoopHook hook, string tool, bool changed, bool accepted)
    {
        var hookName = Label(hook.GetType().Name);
        if (!changed) return;
        Guard("hook_append_budget", !accepted);
        string[] ids = hook is ToolGuidanceHook && GuidanceHits.Length > 0 ? GuidanceHits : ["transform"];
        if (_rounds.Count > 0)
            _rounds[^1] = _rounds[^1] with { HookCount = _rounds[^1].HookCount + ids.Length };
        foreach (var id in ids)
            _interventions.Add(new(_rounds.Count, hookName, Label(id), accepted, Label(tool),
                _tools.LastOrDefault()?.ErrorFingerprint));
        if (accepted) Change("hook_injection");
    }

    public void Finish(AgentTurnTimingCollector timing)
    {
        try
        {
            if (_inFlightTool != null && _stop == AgentLoopStopReason.Failed)
                _tools.Add(new(_rounds.Count, _inFlightTool, false, "execution_interrupted"));
            foreach (var id in GuidanceEvaluations) _rules.Add(nameof(ToolGuidanceHook) + "/" + Label(id));
            var stages = new Dictionary<string, long>();
            if (timing.ContextStagesMs != null)
                foreach (var (key, value) in timing.ContextStagesMs) stages[Label(key)] = value;
            enqueue(new()
            {
                SchemaVersion = 1, CompletedAt = DateTimeOffset.UtcNow, SessionKey = Hash(sessionId),
                ProviderId = Label(provider), ModelId = Label(model), HarnessVersion = Label(Version),
                StopReason = _stop.ToString(), HistoryLoadMs = timing.HistoryLoadMs,
                ContextAssembleMs = timing.ContextAssembleMs, ContextStagesMs = stages,
                LlmPrepareMs = timing.LlmPrepareMs, CompactionMs = timing.CompactionMs,
                ModelMs = timing.ModelMs, ToolMs = timing.ToolMs, ProviderTtftMs = timing.ProviderTtftMs,
                ProviderTtftSource = timing.ProviderTtftSource, RequestTrimmedRounds = timing.RequestTrimmedRounds,
                Rounds = [.. _rounds], Tools = [.. _tools], ToolSpills = [.. _spills],
                ToolExposure = _exposure == null ? null : _exposure with { SearchCalls = _tools.Count(t => t.Tool == "search_tools") },
                Steering = _steering, Retries = _retries, GuardrailHits = [.. _guardrails],
                HookInterventions = [.. _interventions], EvaluatedRules = [.. _rules]
            });
        }
        catch (Exception) { /* A failed observer must not change the turn outcome. */ }
    }
}
