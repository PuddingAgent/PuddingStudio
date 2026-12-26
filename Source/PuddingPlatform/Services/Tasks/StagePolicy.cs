using PuddingCode.Configuration;
using PuddingCode.Tasks;

namespace PuddingPlatform.Services.Tasks;

internal static class StagePolicy
{
    internal const string Standard = "standard_dev_6";
    internal static readonly string[] Keys = ["research", "plan", "implement", "verify", "approve", "archive"];
    private static readonly string[] Titles = ["调研", "规划", "实施", "测试与独立验收", "用户确认", "归档"];
    private static readonly string[] DefaultPools = ["pool_lightweight", "pool_reasoning", "pool_coding", "pool_reviewer"];

    internal static DispatchPolicyTemplateDto[] Defaults(string ws)
    {
        DispatchPolicyTemplateDto Template(string id, string name)
        {
            var steps = Keys.Select((key, index) =>
            {
                var human = key == "approve" || (key is "research" or "plan" && id is Standard or "research_only");
                var enabled = id switch
                {
                    "research_only" => key is "research" or "archive",
                    "quick_fix_fast" => key != "plan",
                    _ => true
                };
                string[] pools = key switch
                {
                    "implement" => ["pool_coding"],
                    "verify" => ["pool_coding", "pool_reviewer"],
                    "approve" or "archive" => [],
                    "research" when id == "docs_lightweight" => DefaultPools,
                    _ => ["pool_coding", "pool_reasoning"]
                };
                return new DispatchPolicyStepConfigDto(key, Titles[index], enabled, human,
                    human ? "human_checkpoint" : "auto_gate", pools,
                    key == "research" && id == "docs_lightweight" ? [] : ["*flash*"], [], "", []);
            }).ToArray();
            return new(id, ws, name, null, true, id == Standard, steps, 1, DateTimeOffset.UnixEpoch);
        }
        return [Template(Standard, "标准研发"), Template("quick_fix_fast", "快速修复"),
            Template("research_only", "纯调研"), Template("docs_lightweight", "轻量文档")];
    }

    internal static void Validate(DispatchPolicyStepConfigDto[]? steps)
    {
        if (steps is not { Length: 6 } || steps.Any(x => x == null) ||
            !steps.Select(x => x.StageKey).SequenceEqual(Keys) || !steps[0].Enabled || !steps[5].Enabled ||
            steps[2].Enabled != steps[3].Enabled || (steps[2].Enabled && !steps[4].Enabled) ||
            (!steps[4].Enabled && (steps[1].Enabled || !steps[0].RequireHumanApproval)) || !steps[4].RequireHumanApproval ||
            steps[4].GateMode != "human_checkpoint" || steps[5].RequireHumanApproval ||
            steps[5].GateMode != "auto_gate") throw new StageException("stage.invalid_template");
        foreach (var x in steps)
            if (x.MaxRounds is < 1 or > 100 || x.TimeoutSeconds is < 1 or > 86400 ||
                x.AllowedPoolIds == null || x.AllowedPoolIds.Any(a => !ModelPoolRules.IsValidId(a)) ||
                x.AllowedPoolIds.Distinct().Count() != x.AllowedPoolIds.Length ||
                x.StageKey is not ("approve" or "archive") && x.AllowedPoolIds.Length == 0 ||
                x.AgentAcquisitionMode is not ("inherit_pool" or "reuse_then_spawn" or "always_spawn_task_bound" or "reuse_resident_only") ||
                x.PreferredAgentIds == null || x.RulePackIds == null || x.ExcludedModelPatterns == null ||
                x.ExcludedModelPatterns.Any(string.IsNullOrWhiteSpace) || x.StageKey != "archive" && x.AutoPush ||
                x.GateMode is not ("auto_gate" or "agent_review" or "human_checkpoint" or "auto_then_agent" or "auto_then_human"))
                throw new StageException("stage.invalid_template");
    }

    internal static StageChecklistItemDto[] Checklist(string key, IEnumerable<VerificationRulePackDto> packs)
    {
        List<StageChecklistItemDto> list = [];
        void Add(string code, string title) => list.Add(new($"{key}.{code}", $"{key}.{code}", title, "builtin", null, true));
        switch (key)
        {
            case "research":
                Add("codebase_located", "定位项目代码和具体改动位置");
                Add("feasibility_assessed", "评估需求合理性、影响面和边界");
                Add("external_references", "对比多源外部资料与开源方案，列出来源与结论");
                Add("evidence_attached", "把资料与代码证据附到任务卡或评论");
                Add("requirement_aligned", "复述需求并与用户对齐");
                break;
            case "plan":
                Add("scope", "依据调研拆分阶段和子任务，明确写入范围");
                Add("tests", "确定验收方式与回归测试规模");
                Add("roles", "明确实施与独立验收分工");
                Add("design", "提交完整设计方案");
                break;
            case "implement":
                Add("code", "按方案在隔离分支完成编码");
                Add("unit_tests", "完成并通过单元测试");
                Add("delivery", "提交分支、提交号、改动摘要与测试回执");
                break;
            case "verify":
                Add("session_comments_completed", "对照评论和上轮交付核对是否完成");
                Add("design_plan_implemented", "逐项核对设计方案");
                Add("code_quality", "检查代码质量");
                Add("no_out_of_scope_diff", "核对变更没有超出约定范围");
                Add("architecture_cleanliness", "检查组件边界和编译期依赖方向");
                Add("security_and_standards", "检查安全与仓库规范");
                Add("custom_rule_packs_passed", "逐项通过自定义验收规则");
                Add("unit_tests_passed", "确认单元测试通过");
                Add("regression_tests_passed", "确认回归测试通过");
                foreach (var pack in packs)
                    foreach (var rule in pack.ChecklistItems)
                        list.Add(new($"{pack.PackId}:{rule.Code}", rule.Code, rule.Title, "rule_pack", pack.PackId, rule.Required));
                break;
        }
        return list.ToArray();
    }
}

public sealed record TaskStage(string StageId, string TaskId, string TemplateId, DispatchPolicyStepConfigDto Config,
    string Status, int Round = 1, int Version = 1, string? AgentId = null, string? LastRollbackReason = null,
    string? DeliveryId = null, StageRequest? Delivery = null, DateTimeOffset? StartedAtUtc = null,
    string? RunId = null, string? WaitingReason = null, string? ModelId = null,
    string? PoolId = null, string? SourceKind = null, string? ProviderId = null, ModelParameters? ModelParameters = null,
    string? MemberId = null, bool TaskBound = false, string[]? AttemptedMembers = null, bool GlobalPool = false)
{
    public string StageKey => Config.StageKey;
    public string Title => Config.Title;
    public bool RequireHumanApproval => Config.RequireHumanApproval;
    public string GateMode => Config.GateMode;
    public string AgentAcquisitionMode => Config.AgentAcquisitionMode;
    public string[] AllowedPoolIds => Config.AllowedPoolIds;
    public string[] PreferredAgentIds => Config.PreferredAgentIds;
    public string[] ExcludedModelPatterns => Config.ExcludedModelPatterns;
    public string[] RulePackIds => Config.RulePackIds;
    public string PromptTemplate => Config.PromptTemplate;
    public int MaxRounds => Config.MaxRounds;
    public int TimeoutSeconds => Config.TimeoutSeconds;
    public bool AutoPush => Config.AutoPush;
    public bool Enabled => Config.Enabled;

    // A rollback re-enters ready. Approval is not a model execution step.
    internal bool AwaitsHuman => Status == "waiting_human" || StageKey == "approve" && Status == "ready";
}

public sealed record StageActor(string Id, bool Human = false);
public sealed record StageSlot(string SlotId, string AgentId, string Role);
public sealed record StageBatchResult(string TaskId, bool Updated, string? Code, int? Version);
