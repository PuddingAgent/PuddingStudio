using System.Text.RegularExpressions;

namespace PuddingRealtimeAgent;

/// <summary>Per-instruction and per-session hard guardrails (§5 数据范围与费用).</summary>
public sealed record SessionBudget(
    int MaxModelRequests = 5,
    int MaxOutboundImages = 10,
    TimeSpan? MaxAutoProcessingDuration = null,
    TimeSpan? ControlSnapshotTtl = null,
    TimeSpan? GrantTtl = null,
    int MaxStepsPerInstruction = 5,
    decimal? MaxEstimatedCost = null,
    CostPricingRates? PricingRates = null)
{
    public TimeSpan EffectiveAutoProcessingLimit => MaxAutoProcessingDuration ?? TimeSpan.FromSeconds(60);
    public TimeSpan EffectiveControlSnapshotTtl => ControlSnapshotTtl ?? TimeSpan.FromSeconds(45);
    public TimeSpan EffectiveGrantTtl => GrantTtl ?? TimeSpan.FromMinutes(3);
}

/// <summary>Observed usage metrics separated between automated work and human waiting time (§7).</summary>
public sealed record BudgetUsage(
    int ModelRequests,
    int OutboundImages,
    long OutboundImageBytes,
    TimeSpan AutoProcessingDuration,
    TimeSpan HumanWaitDuration,
    double SpeechSeconds,
    int InputTokens = 0,
    int OutputTokens = 0,
    decimal EstimatedCost = 0m)
{
    public TimeSpan TotalDuration => AutoProcessingDuration + HumanWaitDuration;
    // All inference consumes the request cap. Only cloud requests accrue provider charges.
    public int LocalModelRequests { get; init; }
    public int CloudModelRequests => Math.Max(0, ModelRequests - LocalModelRequests);
    public TimeSpan LocalModelDuration { get; init; }
}

public enum LocalMatchKind
{
    NoLocalMatch = 0,
    Matched,
    Ambiguous,
    AlreadyAtBoundary,
    HighRiskBlocked,
    NeedMoreContext,
}

public sealed record LocalMatchResult(
    LocalMatchKind Kind,
    ActionProposal? Proposal = null,
    string? Reason = null,
    IReadOnlyList<string>? CandidateRefs = null);

/// <summary>
/// Deterministic local rule matcher for unambiguous short commands (§1 & §4.4).
/// Never invokes a model or sends screenshots.
/// </summary>
public static class LocalIntentMatcher
{
    private static readonly string[] HighRiskActionNames =
    [
        "submit",
        "send",
        "pay",
        "checkout",
        "delete",
        "remove",
        "password",
        "run_command",
    ];

    private static readonly string[] HighRiskInstructionTerms =
    [
        "付款",
        "支付",
        "转账",
        "提交订单",
        "下单",
        "删除",
        "清空全部",
        "输入密码",
        "填密码",
        "发送消息",
        "确认发送",
    ];

    private static readonly string[] NegatedSubmitTerms =
    [
        "先别提交",
        "不要提交",
        "别提交",
        "不提交",
        "先不发送",
        "不要发送",
    ];

    private static readonly Regex TextInputPattern = new(
        @"在(?<target>[^\s，。、；：""'“”]+?)(?:里|中)?(?:输入|填入|写|改为|改成)[""'“”]?(?<value>[^，。；\r\n""'“”]+?)[""'”]?$",
        RegexOptions.Compiled);

    public static bool IsHighRiskInstruction(string instruction)
    {
        if (string.IsNullOrWhiteSpace(instruction)) return false;

        var normalized = instruction.Trim();
        foreach (var term in HighRiskInstructionTerms)
        {
            if (normalized.Contains(term, StringComparison.Ordinal))
                return true;
        }

        // "提交" without an explicit negation ("先别提交") is left to the user in v1 (§1).
        if (normalized.Contains("提交", StringComparison.Ordinal)
            && !NegatedSubmitTerms.Any(neg => normalized.Contains(neg, StringComparison.Ordinal)))
        {
            return true;
        }

        return false;
    }

    public static bool IsHighRiskAction(string action, ObservedControl? targetControl = null)
    {
        if (HighRiskActionNames.Any(h => string.Equals(h, action, StringComparison.OrdinalIgnoreCase)))
            return true;

        if (targetControl is not null)
        {
            if (targetControl.IsProtected || targetControl.IsSensitive)
                return true;
            if (targetControl.ControlType.Contains("Password", StringComparison.OrdinalIgnoreCase)
                || targetControl.Name.Contains("密码", StringComparison.Ordinal)
                || targetControl.Name.Contains("付款", StringComparison.Ordinal)
                || targetControl.Name.Contains("删除", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public static LocalMatchResult TryMatch(
        string instruction,
        WindowSnapshot snapshot,
        int intentVersion,
        string actionId)
    {
        if (string.IsNullOrWhiteSpace(instruction))
            return new LocalMatchResult(LocalMatchKind.NoLocalMatch, Reason: "empty_instruction");

        var text = instruction.Trim();

        if (IsHighRiskInstruction(text))
            return new LocalMatchResult(LocalMatchKind.HighRiskBlocked, Reason: "high_risk_left_to_user");

        // Multi-step or visual-locate instructions delegate to the planner when needed.
        if (snapshot.IsVisualOnly)
            return new LocalMatchResult(LocalMatchKind.NoLocalMatch, Reason: "visual_snapshot_requires_planner");

        // 1. Scroll short commands: "向下滚动一页" / "向上滚动一页" / "往下滚" / "往上滚"
        var isScrollDown = text.Contains("向下滚动", StringComparison.Ordinal) || text.Contains("往下滚", StringComparison.Ordinal);
        var isScrollUp = text.Contains("向上滚动", StringComparison.Ordinal) || text.Contains("往上滚", StringComparison.Ordinal);
        if (isScrollDown ^ isScrollUp)
        {
            var requiredAction = isScrollDown ? "scroll_down" : "scroll_up";
            var scrollables = snapshot.Controls
                .Where(c => c.SupportsAction(requiredAction) && !c.IsProtected)
                .ToArray();

            if (scrollables.Length == 0)
            {
                return snapshot.IsIncomplete
                    ? new LocalMatchResult(LocalMatchKind.NeedMoreContext, Reason: "control_tree_incomplete")
                    : new LocalMatchResult(LocalMatchKind.NoLocalMatch, Reason: "no_scrollable_control");
            }

            if (scrollables.Length > 1)
            {
                return new LocalMatchResult(
                    LocalMatchKind.Ambiguous,
                    Reason: "multiple_scrollable_regions",
                    CandidateRefs: scrollables.Select(c => c.Ref).ToArray());
            }

            var target = scrollables[0];
            if (isScrollDown && target.IsAtScrollBottom)
                return new LocalMatchResult(LocalMatchKind.AlreadyAtBoundary, Reason: "already_at_bottom");
            if (isScrollUp && target.IsAtScrollTop)
                return new LocalMatchResult(LocalMatchKind.AlreadyAtBoundary, Reason: "already_at_top");

            var expected = new GoalExpectation(
                IntentGoalKind.Scroll,
                TargetControlName: target.Name,
                ExpectedScrollDirection: isScrollDown ? ScrollDirection.Down : ScrollDirection.Up);

            var proposal = new ActionProposal(
                intentVersion,
                actionId,
                snapshot.SnapshotId,
                requiredAction,
                ElementRef: target.Ref,
                Expected: expected,
                IsComplete: true,
                Source: "local_rule");

            return new LocalMatchResult(LocalMatchKind.Matched, proposal);
        }

        // 2. Single-target text input with optional "改成X" self-correction resolution and optional "先别提交"
        var textMatch = TryMatchTextWrite(text, snapshot, intentVersion, actionId);
        if (textMatch is not null)
            return textMatch;

        // 3. Simple single-target expand (only when there is no second follow-up search/find clause)
        if ((text.StartsWith("展开", StringComparison.Ordinal) || text.Contains("展开", StringComparison.Ordinal))
            && !text.Contains("找", StringComparison.Ordinal)
            && !text.Contains("定位", StringComparison.Ordinal))
        {
            var expandable = snapshot.Controls
                .Where(c => c.SupportsAction("expand") && !string.IsNullOrWhiteSpace(c.Name) && text.Contains(c.Name, StringComparison.Ordinal))
                .ToArray();

            if (expandable.Length == 1)
            {
                var target = expandable[0];
                if (string.Equals(target.State, "expanded", StringComparison.OrdinalIgnoreCase))
                    return new LocalMatchResult(LocalMatchKind.AlreadyAtBoundary, Reason: "already_expanded");

                var expected = new GoalExpectation(
                    IntentGoalKind.ExpandAndFind,
                    TargetControlName: target.Name,
                    ExpectedState: "expanded");

                return new LocalMatchResult(
                    LocalMatchKind.Matched,
                    new ActionProposal(
                        intentVersion,
                        actionId,
                        snapshot.SnapshotId,
                        "expand",
                        ElementRef: target.Ref,
                        Expected: expected,
                        IsComplete: true,
                        Source: "local_rule"));
            }

            if (expandable.Length > 1)
            {
                return new LocalMatchResult(
                    LocalMatchKind.Ambiguous,
                    Reason: "multiple_expand_targets",
                    CandidateRefs: expandable.Select(c => c.Ref).ToArray());
            }
        }

        return new LocalMatchResult(LocalMatchKind.NoLocalMatch, Reason: "requires_planner");
    }

    private static LocalMatchResult? TryMatchTextWrite(
        string instruction,
        WindowSnapshot snapshot,
        int intentVersion,
        string actionId)
    {
        var forbidSubmit = NegatedSubmitTerms.Any(t => instruction.Contains(t, StringComparison.Ordinal));
        var cleaned = instruction;
        foreach (var neg in NegatedSubmitTerms)
            cleaned = cleaned.Replace(neg, string.Empty, StringComparison.Ordinal);
        cleaned = cleaned.Trim(' ', '，', ',', '。', '；', ';');

        // Handle explicit inline self-correction such as "在搜索框输入周报……改成月报"
        string? forbiddenOldValue = null;
        string? finalValue = null;
        string? targetName = null;

        var correctionIdx = cleaned.LastIndexOf("改成", StringComparison.Ordinal);
        if (correctionIdx < 0)
            correctionIdx = cleaned.LastIndexOf("改为", StringComparison.Ordinal);

        if (correctionIdx > 0)
        {
            var beforeCorrection = cleaned[..correctionIdx].Trim(' ', '…', '.', '，', ',');
            finalValue = cleaned[(correctionIdx + 2)..].Trim(' ', '，', ',', '。', '"', '\'', '“', '”');
            var beforeMatch = TextInputPattern.Match(beforeCorrection);
            if (beforeMatch.Success)
            {
                targetName = beforeMatch.Groups["target"].Value.Trim();
                forbiddenOldValue = beforeMatch.Groups["value"].Value.Trim();
            }
        }
        else
        {
            var match = TextInputPattern.Match(cleaned);
            if (match.Success)
            {
                targetName = match.Groups["target"].Value.Trim();
                finalValue = match.Groups["value"].Value.Trim();
            }
        }

        if (string.IsNullOrWhiteSpace(targetName) || string.IsNullOrWhiteSpace(finalValue))
            return null;

        var candidates = snapshot.Controls
            .Where(c => c.SupportsAction("set_value")
                        && !string.IsNullOrWhiteSpace(c.Name)
                        && (string.Equals(c.Name, targetName, StringComparison.OrdinalIgnoreCase)
                            || c.Name.Contains(targetName, StringComparison.OrdinalIgnoreCase)
                            || targetName.Contains(c.Name, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        if (candidates.Length == 0)
        {
            return snapshot.IsIncomplete
                ? new LocalMatchResult(LocalMatchKind.NeedMoreContext, Reason: "control_tree_incomplete")
                : new LocalMatchResult(LocalMatchKind.NoLocalMatch, Reason: "input_control_not_found");
        }

        if (candidates.Length > 1)
        {
            return new LocalMatchResult(
                LocalMatchKind.Ambiguous,
                Reason: "multiple_input_controls",
                CandidateRefs: candidates.Select(c => c.Ref).ToArray());
        }

        var control = candidates[0];
        if (IsHighRiskAction("set_value", control))
            return new LocalMatchResult(LocalMatchKind.HighRiskBlocked, Reason: "protected_or_sensitive_control");

        var expected = new GoalExpectation(
            IntentGoalKind.SetText,
            TargetControlName: control.Name,
            ExpectedValue: finalValue,
            ForbidSubmit: forbidSubmit,
            ForbiddenWrittenValue: forbiddenOldValue);

        var proposal = new ActionProposal(
            intentVersion,
            actionId,
            snapshot.SnapshotId,
            "set_value",
            ElementRef: control.Ref,
            Text: finalValue,
            Expected: expected,
            IsComplete: true,
            Source: "local_rule");

        return new LocalMatchResult(LocalMatchKind.Matched, proposal);
    }
}

public sealed record ProposalValidationResult(bool IsValid, string? ErrorCode = null, string? Message = null)
{
    public static ProposalValidationResult Valid() => new(true);
    public static ProposalValidationResult Invalid(string errorCode, string message) => new(false, errorCode, message);
}

/// <summary>
/// Validates every action proposal before dispatch (§4.4 & §4.5):
/// rejects incomplete proposals, missing/invalid text, conflicting element/image targeting,
/// out-of-bounds visual coordinates, unsupported control actions, and high-risk mutations.
/// </summary>
public static class ProposalValidator
{
    public static ProposalValidationResult Validate(
        ActionProposal proposal,
        WindowSnapshot snapshot,
        CapabilityGrant grant,
        DateTimeOffset nowUtc)
    {
        if (!proposal.IsComplete)
            return ProposalValidationResult.Invalid("incomplete_proposal", "Action proposal is not complete.");

        if (string.IsNullOrWhiteSpace(proposal.ActionId))
            return ProposalValidationResult.Invalid("missing_action_id", "ActionId is required.");

        if (string.IsNullOrWhiteSpace(proposal.Action))
            return ProposalValidationResult.Invalid("missing_action", "Action name is required.");

        if (!string.Equals(proposal.SnapshotId, snapshot.SnapshotId, StringComparison.Ordinal))
            return ProposalValidationResult.Invalid("snapshot_mismatch", "Proposal snapshot does not match active snapshot.");

        if (grant.IsExpired(nowUtc))
            return ProposalValidationResult.Invalid("permission_expired", "Capability grant has expired.");

        if (!proposal.IsReadOnlyAction && !snapshot.IsControl)
            return ProposalValidationResult.Invalid("read_only_snapshot", "Control snapshot (control=true) is required for actions.");

        if (!proposal.IsReadOnlyAction && snapshot.IsExpired(nowUtc))
            return ProposalValidationResult.Invalid("snapshot_expired", "Control snapshot has expired.");

        if (proposal.IsWriteAction)
        {
            if (proposal.Text is null || proposal.Text.Length > 4000 || proposal.Text.Contains('\0'))
                return ProposalValidationResult.Invalid("invalid_text", "Text payload is null, too long, or contains NUL.");
            if (string.Equals(proposal.Action, "message_type", StringComparison.OrdinalIgnoreCase) && proposal.Text.Length == 0)
                return ProposalValidationResult.Invalid("invalid_text", "message_type requires non-empty text.");
        }
        else if (proposal.Text is not null)
        {
            return ProposalValidationResult.Invalid("unexpected_text", "Non-text action must not include text payload.");
        }

        if (LocalIntentMatcher.IsHighRiskAction(proposal.Action))
            return ProposalValidationResult.Invalid("high_risk_action", "High-risk actions are reserved for the user.");

        if (proposal.IsVisualAction)
        {
            if (!grant.HasRequired(RealtimeCapabilities.CaptureWindowImage | RealtimeCapabilities.ControlWindow))
                return ProposalValidationResult.Invalid("missing_visual_control_grant", "Visual control requires capture + control grant.");

            if (!string.IsNullOrWhiteSpace(proposal.ElementRef))
                return ProposalValidationResult.Invalid("choose_control_or_image", "Visual action cannot also specify element_ref.");

            if (!snapshot.IsVisualOnly || snapshot.Visual is not { CanPoint: true } visual)
                return ProposalValidationResult.Invalid("visual_cannot_point", "Snapshot does not provide a pointable visual frame.");

            if (visual.IsSensitiveBlocked)
                return ProposalValidationResult.Invalid("sensitive_region_blocked", "Visual frame is blocked due to sensitive region.");

            var hasTargetId = proposal.TargetId.HasValue;
            var hasCoords = proposal.ImageX.HasValue || proposal.ImageY.HasValue;
            if (hasTargetId == hasCoords)
                return ProposalValidationResult.Invalid("invalid_image_target", "Visual action must specify either target_id OR (image_x, image_y), mutually exclusively.");

            if (hasTargetId)
            {
                if (!visual.HasTarget(proposal.TargetId!.Value))
                    return ProposalValidationResult.Invalid("unknown_target_id", "Specified visual target_id does not exist in snapshot.");
            }
            else
            {
                if (!proposal.ImageX.HasValue || !proposal.ImageY.HasValue
                    || !visual.IsInBounds(proposal.ImageX.Value, proposal.ImageY.Value))
                {
                    return ProposalValidationResult.Invalid("out_of_bounds_coordinates", "Visual coordinates are incomplete or outside image bounds.");
                }
            }

            return ProposalValidationResult.Valid();
        }

        // Control-tree path
        if (proposal.TargetId.HasValue || proposal.ImageX.HasValue || proposal.ImageY.HasValue)
            return ProposalValidationResult.Invalid("choose_control_or_image", "Control action must not include image target or coordinates.");

        if (string.IsNullOrWhiteSpace(proposal.ElementRef))
            return ProposalValidationResult.Invalid("missing_element_ref", "Control action requires element_ref.");

        if (!proposal.IsReadOnlyAction && !grant.HasRequired(RealtimeCapabilities.ControlWindow))
            return ProposalValidationResult.Invalid("missing_control_grant", "ControlWindow grant is required.");

        var matches = snapshot.Controls
            .Where(c => string.Equals(c.Ref, proposal.ElementRef, StringComparison.Ordinal))
            .ToArray();

        if (matches.Length == 0)
            return ProposalValidationResult.Invalid("control_not_found", "Referenced control does not exist in snapshot.");
        if (matches.Length > 1)
            return ProposalValidationResult.Invalid("ambiguous_control", "Referenced control is ambiguous.");

        var control = matches[0];
        if (LocalIntentMatcher.IsHighRiskAction(proposal.Action, control))
            return ProposalValidationResult.Invalid("protected_or_sensitive_control", "Target control is protected or sensitive.");

        if (!proposal.IsReadOnlyAction && !control.SupportsAction(proposal.Action))
            return ProposalValidationResult.Invalid("unsupported_control_action", $"Control '{control.Ref}' does not support action '{proposal.Action}'.");

        return ProposalValidationResult.Valid();
    }
}
