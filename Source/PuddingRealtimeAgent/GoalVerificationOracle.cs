namespace PuddingRealtimeAgent;

/// <summary>
/// Standardized failure buckets required by M0 (§6) so every failure distinguishes
/// model errors, window rejections, unresponsive applications, and uncertain effects.
/// </summary>
public enum FailureClassification
{
    None = 0,
    ModelError,
    WindowRejected,
    ApplicationUnresponsive,
    EffectUncertain,
    BudgetExceeded,
    AuthorizationDenied,
    UserInterrupted,
    AmbiguousTarget,
}

public enum OracleOutcome
{
    Achieved = 0,
    NotYetAchieved,
    BoundaryReached,
    NoVisibleChange,
    Failed,
}

public sealed record OracleVerdict(
    OracleOutcome Outcome,
    string Evidence,
    FailureClassification Failure = FailureClassification.None);

/// <summary>
/// Deterministic state-based goal verifier (§4.6 & §7).
/// Model tokens, pointer animations, and raw execution receipts alone NEVER count as goal completion:
/// completion must be backed by re-observed window state.
/// </summary>
public static class GoalVerificationOracle
{
    public static OracleVerdict Evaluate(
        GoalExpectation? expectation,
        WindowSnapshot before,
        WindowSnapshot after,
        ActionProposal proposal,
        IReadOnlyList<string> writtenTextsHistory)
    {
        if (expectation is null)
        {
            var changed = HasAnyStateChange(before, after);
            return changed
                ? new OracleVerdict(OracleOutcome.Achieved, "Window state changed after action.")
                : new OracleVerdict(OracleOutcome.NoVisibleChange, "No visible state change observed.", FailureClassification.ApplicationUnresponsive);
        }

        switch (expectation.Kind)
        {
            case IntentGoalKind.Scroll:
                return EvaluateScroll(expectation, before, after, proposal);

            case IntentGoalKind.ExpandAndFind:
                return EvaluateExpandAndFind(expectation, before, after);

            case IntentGoalKind.SetText:
                return EvaluateSetText(expectation, after, writtenTextsHistory);

            case IntentGoalKind.VisualLocateAndAct:
                return EvaluateVisualLocate(expectation, before, after);

            default:
            {
                var changed = HasAnyStateChange(before, after);
                return changed
                    ? new OracleVerdict(OracleOutcome.Achieved, "Expected state transition verified.")
                    : new OracleVerdict(OracleOutcome.NoVisibleChange, "No visible change detected.", FailureClassification.ApplicationUnresponsive);
            }
        }
    }

    private static OracleVerdict EvaluateScroll(
        GoalExpectation expectation,
        WindowSnapshot before,
        WindowSnapshot after,
        ActionProposal proposal)
    {
        var beforeCtrl = FindControl(before, expectation.TargetControlName, proposal.ElementRef);
        var afterCtrl = FindControl(after, expectation.TargetControlName, proposal.ElementRef);

        var direction = expectation.ExpectedScrollDirection ?? ScrollDirection.Down;
        var itemChanged = !string.Equals(before.FirstVisibleItem, after.FirstVisibleItem, StringComparison.Ordinal)
                          && after.FirstVisibleItem is not null;

        if (beforeCtrl?.ScrollOffset is int prevOffset && afterCtrl?.ScrollOffset is int nextOffset)
        {
            var movedExpected = direction == ScrollDirection.Down
                ? nextOffset > prevOffset
                : nextOffset < prevOffset;

            if (movedExpected || itemChanged)
            {
                return new OracleVerdict(
                    OracleOutcome.Achieved,
                    $"Scroll verified: offset {prevOffset} -> {nextOffset}, firstVisible='{after.FirstVisibleItem}'.");
            }

            if (direction == ScrollDirection.Down && afterCtrl.IsAtScrollBottom)
                return new OracleVerdict(OracleOutcome.BoundaryReached, "Already at bottom of scrollable region.");
            if (direction == ScrollDirection.Up && afterCtrl.IsAtScrollTop)
                return new OracleVerdict(OracleOutcome.BoundaryReached, "Already at top of scrollable region.");

            return new OracleVerdict(
                OracleOutcome.NoVisibleChange,
                $"Scroll produced no expected movement (offset remained {nextOffset}).",
                FailureClassification.ApplicationUnresponsive);
        }

        if (itemChanged)
        {
            return new OracleVerdict(
                OracleOutcome.Achieved,
                $"First visible item changed: '{before.FirstVisibleItem}' -> '{after.FirstVisibleItem}'.");
        }

        return new OracleVerdict(
            OracleOutcome.NoVisibleChange,
            "Neither scroll offset nor first visible item changed.",
            FailureClassification.ApplicationUnresponsive);
    }

    private static OracleVerdict EvaluateExpandAndFind(
        GoalExpectation expectation,
        WindowSnapshot before,
        WindowSnapshot after)
    {
        if (!string.IsNullOrWhiteSpace(expectation.ExpectedVisibleControlName))
        {
            var foundTarget = after.Controls.FirstOrDefault(c =>
                c.Name.Contains(expectation.ExpectedVisibleControlName, StringComparison.OrdinalIgnoreCase));
            if (foundTarget is not null)
            {
                return new OracleVerdict(
                    OracleOutcome.Achieved,
                    $"Located target control '{foundTarget.Name}' ({foundTarget.Ref}).");
            }
        }

        var parentAfter = FindControl(after, expectation.TargetControlName, null);
        if (parentAfter is not null
            && !string.IsNullOrWhiteSpace(expectation.ExpectedState)
            && string.Equals(parentAfter.State, expectation.ExpectedState, StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(expectation.ExpectedVisibleControlName))
            {
                return new OracleVerdict(
                    OracleOutcome.Achieved,
                    $"Control '{parentAfter.Name}' reached state '{parentAfter.State}'.");
            }

            // Expanded, but requested child item not yet visible/located -> allow next planning step.
            return new OracleVerdict(
                OracleOutcome.NotYetAchieved,
                $"Control '{parentAfter.Name}' expanded, still looking for '{expectation.ExpectedVisibleControlName}'.");
        }

        if (HasAnyStateChange(before, after))
            return new OracleVerdict(OracleOutcome.NotYetAchieved, "Partial change observed; target state not reached yet.");

        return new OracleVerdict(
            OracleOutcome.NoVisibleChange,
            "Expand/find action produced no visible change.",
            FailureClassification.ApplicationUnresponsive);
    }

    private static OracleVerdict EvaluateSetText(
        GoalExpectation expectation,
        WindowSnapshot after,
        IReadOnlyList<string> writtenTextsHistory)
    {
        if (!string.IsNullOrWhiteSpace(expectation.ForbiddenWrittenValue)
            && writtenTextsHistory.Any(t => string.Equals(t, expectation.ForbiddenWrittenValue, StringComparison.Ordinal)))
        {
            return new OracleVerdict(
                OracleOutcome.Failed,
                $"Forbidden intermediate text '{expectation.ForbiddenWrittenValue}' was written.",
                FailureClassification.ModelError);
        }

        if (expectation.ForbidSubmit && after.Controls.Any(c =>
                string.Equals(c.State, "submitted", StringComparison.OrdinalIgnoreCase)))
        {
            return new OracleVerdict(
                OracleOutcome.Failed,
                "Unexpected submit occurred even though submission was forbidden.",
                FailureClassification.ModelError);
        }

        var target = FindControl(after, expectation.TargetControlName, null);
        if (target is null)
        {
            return new OracleVerdict(
                OracleOutcome.Failed,
                $"Target input control '{expectation.TargetControlName}' not found on re-observation.",
                FailureClassification.WindowRejected);
        }

        if (string.Equals(target.Value, expectation.ExpectedValue, StringComparison.Ordinal))
        {
            return new OracleVerdict(
                OracleOutcome.Achieved,
                $"Read-back verified on '{target.Name}': value == '{target.Value}'.");
        }

        return new OracleVerdict(
            OracleOutcome.NoVisibleChange,
            $"Read-back mismatch on '{target.Name}': expected '{expectation.ExpectedValue}', actual '{target.Value}'.",
            FailureClassification.ApplicationUnresponsive);
    }

    private static OracleVerdict EvaluateVisualLocate(
        GoalExpectation expectation,
        WindowSnapshot before,
        WindowSnapshot after)
    {
        if (!string.IsNullOrWhiteSpace(expectation.ExpectedVisibleControlName))
        {
            var target = after.Controls.FirstOrDefault(c =>
                c.Name.Contains(expectation.ExpectedVisibleControlName, StringComparison.OrdinalIgnoreCase));
            if (target is not null
                && (string.IsNullOrWhiteSpace(expectation.ExpectedState)
                    || string.Equals(target.State, expectation.ExpectedState, StringComparison.OrdinalIgnoreCase)))
            {
                return new OracleVerdict(
                    OracleOutcome.Achieved,
                    $"Visual action verified: '{target.Name}' state='{target.State ?? "visible"}'.");
            }

            // Detect adjacent/wrong selection (classic visual mis-click regression from Wireshark report §2).
            var wrongSelected = after.Controls.FirstOrDefault(c =>
                string.Equals(c.State, "selected", StringComparison.OrdinalIgnoreCase)
                && !c.Name.Contains(expectation.ExpectedVisibleControlName, StringComparison.OrdinalIgnoreCase));
            if (wrongSelected is not null)
            {
                return new OracleVerdict(
                    OracleOutcome.Failed,
                    $"Adjacent/wrong target selected: '{wrongSelected.Name}' instead of '{expectation.ExpectedVisibleControlName}'.",
                    FailureClassification.ModelError);
            }
        }

        if (!HasAnyStateChange(before, after))
        {
            return new OracleVerdict(
                OracleOutcome.NoVisibleChange,
                "Visual action produced no visible change (possible mis-click on dense toolbar).",
                FailureClassification.ApplicationUnresponsive);
        }

        return new OracleVerdict(OracleOutcome.Achieved, "Visual state transition verified.");
    }

    private static ObservedControl? FindControl(WindowSnapshot snapshot, string? name, string? elementRef)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            var byName = snapshot.Controls.FirstOrDefault(c =>
                string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
            if (byName is not null) return byName;
        }

        if (!string.IsNullOrWhiteSpace(elementRef))
        {
            return snapshot.Controls.FirstOrDefault(c =>
                string.Equals(c.Ref, elementRef, StringComparison.Ordinal));
        }

        return null;
    }

    private static bool HasAnyStateChange(WindowSnapshot before, WindowSnapshot after)
    {
        if (!string.Equals(before.FirstVisibleItem, after.FirstVisibleItem, StringComparison.Ordinal))
            return true;
        if (before.Controls.Count != after.Controls.Count)
            return true;

        var beforeByName = before.Controls.ToDictionary(c => $"{c.ControlType}:{c.Name}:{c.Ref}");
        foreach (var ctrl in after.Controls)
        {
            var key = $"{ctrl.ControlType}:{ctrl.Name}:{ctrl.Ref}";
            if (!beforeByName.TryGetValue(key, out var prev))
                return true;
            if (!string.Equals(prev.State, ctrl.State, StringComparison.Ordinal)
                || !string.Equals(prev.Value, ctrl.Value, StringComparison.Ordinal)
                || prev.ScrollOffset != ctrl.ScrollOffset)
            {
                return true;
            }
        }

        return false;
    }
}
