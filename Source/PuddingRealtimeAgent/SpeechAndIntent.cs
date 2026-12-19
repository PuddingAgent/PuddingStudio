namespace PuddingRealtimeAgent;

public enum SpeechEventKind
{
    TranscriptDelta = 0,
    Completed,
    Canceled,
    Failed,
    TextSubmitted,
}

/// <summary>
/// Incremental speech or direct text event.
/// Matches PuddingSpeech sentence-id replacement semantics without depending on PuddingSpeech.
/// </summary>
public sealed record SpeechStreamEvent(
    SpeechEventKind Kind,
    int? SentenceId = null,
    string? Text = null,
    bool IsFinal = false,
    string? ErrorCode = null,
    double AudioSecondsDelta = 0);

public enum SpeechTurnState
{
    Idle = 0,
    Listening,
    Finalized,
    Canceled,
    FailedDraft,
}

public sealed record SpeechUpdateResult(
    SpeechTurnState State,
    string PreviewText,
    string ConfirmedText,
    string? FinalizedText,
    bool StopRequested,
    string? DraftText = null,
    string? ErrorCode = null);

/// <summary>
/// Pure reducer for sentence-id speech transcript replacement.
/// Enforces §4.2:
/// - Incremental deltas update preview only; single-sentence IsFinal does NOT finalize a turn.
/// - Only Completed or TextSubmitted produces a finalized instruction eligible for side effects.
/// - Canceled discards all text.
/// - Failed retains confirmed (IsFinal) text as draft only and never auto-executes.
/// - Stop phrases can trigger immediate interruption even while listening.
/// </summary>
public sealed class SpeechTranscriptReducer
{
    private static readonly string[] StopPhrases =
    [
        "停一下",
        "停止",
        "别动",
        "停下来",
        "暂停一下",
        "先停",
    ];

    private readonly SortedDictionary<int, (string Text, bool IsFinal)> _sentences = [];

    public SpeechTurnState State { get; private set; } = SpeechTurnState.Idle;

    public string PreviewText => string.Concat(_sentences.Values.Select(v => v.Text));

    public string ConfirmedText => string.Concat(_sentences.Values.Where(v => v.IsFinal).Select(v => v.Text));

    public double AccumulatedSpeechSeconds { get; private set; }

    public void Reset()
    {
        _sentences.Clear();
        State = SpeechTurnState.Idle;
        AccumulatedSpeechSeconds = 0;
    }

    public SpeechUpdateResult Apply(SpeechStreamEvent evt)
    {
        if (evt.AudioSecondsDelta > 0)
            AccumulatedSpeechSeconds += evt.AudioSecondsDelta;

        switch (evt.Kind)
        {
            case SpeechEventKind.TranscriptDelta:
            {
                var sentenceId = evt.SentenceId ?? 0;
                var text = evt.Text ?? string.Empty;

                // Replace temporary text for the same SentenceId; once a sentence is final with identical text, keep idempotent.
                if (_sentences.TryGetValue(sentenceId, out var existing) && existing.IsFinal && existing.Text == text)
                {
                    // No-op duplicate final segment.
                }
                else
                {
                    _sentences[sentenceId] = (text, evt.IsFinal);
                }

                State = SpeechTurnState.Listening;
                var preview = PreviewText;
                var stopRequested = ContainsStopPhrase(text) || ContainsStopPhrase(preview);
                return new SpeechUpdateResult(State, preview, ConfirmedText, null, stopRequested);
            }

            case SpeechEventKind.Completed:
            {
                var finalized = !string.IsNullOrWhiteSpace(evt.Text)
                    ? evt.Text.Trim()
                    : (!string.IsNullOrWhiteSpace(ConfirmedText) ? ConfirmedText.Trim() : PreviewText.Trim());

                if (string.IsNullOrWhiteSpace(finalized))
                {
                    State = SpeechTurnState.Canceled;
                    _sentences.Clear();
                    return new SpeechUpdateResult(State, string.Empty, string.Empty, null, false, ErrorCode: "voice_no_speech");
                }

                State = SpeechTurnState.Finalized;
                var stopRequested = ContainsStopPhrase(finalized);
                return new SpeechUpdateResult(State, finalized, finalized, finalized, stopRequested);
            }

            case SpeechEventKind.TextSubmitted:
            {
                var finalized = (evt.Text ?? string.Empty).Trim();
                _sentences.Clear();
                if (string.IsNullOrWhiteSpace(finalized))
                {
                    State = SpeechTurnState.Idle;
                    return new SpeechUpdateResult(State, string.Empty, string.Empty, null, false);
                }

                _sentences[0] = (finalized, true);
                State = SpeechTurnState.Finalized;
                var stopRequested = ContainsStopPhrase(finalized);
                return new SpeechUpdateResult(State, finalized, finalized, finalized, stopRequested);
            }

            case SpeechEventKind.Canceled:
            {
                // Cancellation discards the entire transcript and leaves no draft.
                _sentences.Clear();
                State = SpeechTurnState.Canceled;
                return new SpeechUpdateResult(State, string.Empty, string.Empty, null, false);
            }

            case SpeechEventKind.Failed:
            {
                // Failed recognition retains only confirmed text as a non-executable draft.
                var draft = ConfirmedText.Trim();
                State = SpeechTurnState.FailedDraft;
                return new SpeechUpdateResult(
                    State,
                    PreviewText,
                    ConfirmedText,
                    null,
                    false,
                    DraftText: string.IsNullOrEmpty(draft) ? null : draft,
                    ErrorCode: evt.ErrorCode ?? "voice_failed");
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(evt), evt.Kind, "Unsupported speech event kind.");
        }
    }

    public static bool ContainsStopPhrase(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        return StopPhrases.Any(phrase => trimmed.Contains(phrase, StringComparison.Ordinal));
    }
}

public enum IntentGoalKind
{
    Scroll = 0,
    ExpandAndFind,
    SetText,
    VisualLocateAndAct,
    Stop,
    Custom,
}

public enum ScrollDirection
{
    Down = 0,
    Up,
}

/// <summary>Deterministic expected UI outcome used by GoalVerificationOracle after re-observation.</summary>
public sealed record GoalExpectation(
    IntentGoalKind Kind,
    string? TargetControlName = null,
    string? ExpectedState = null,
    string? ExpectedValue = null,
    bool ForbidSubmit = false,
    ScrollDirection? ExpectedScrollDirection = null,
    string? ExpectedVisibleControlName = null,
    bool StopAfterLocate = false,
    string? ForbiddenWrittenValue = null);

/// <summary>
/// Single action proposal produced by local rules or the planner model.
/// Bound to intentVersion and snapshotId by the coordinator before commit.
/// </summary>
public sealed record ActionProposal(
    int IntentVersion,
    string ActionId,
    string SnapshotId,
    string Action,
    string? ElementRef = null,
    string? Text = null,
    int? TargetId = null,
    int? ImageX = null,
    int? ImageY = null,
    GoalExpectation? Expected = null,
    bool IsComplete = true,
    string? Source = null,
    ThumbnailRect? TargetRegion = null)
{
    public bool IsVisualAction =>
        string.Equals(Action, "image_click", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Action, "image_scroll_down", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Action, "image_scroll_up", StringComparison.OrdinalIgnoreCase);

    public bool IsWriteAction =>
        string.Equals(Action, "set_value", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Action, "message_type", StringComparison.OrdinalIgnoreCase);

    public bool IsReadOnlyAction =>
        string.Equals(Action, "locate", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Action, "highlight", StringComparison.OrdinalIgnoreCase);
}

public enum PlannerStreamEventKind
{
    Progress = 0,
    Proposal,
    Completed,
    Error,
}

public sealed record PlannerStreamEvent(
    PlannerStreamEventKind Kind,
    string? ProgressText = null,
    ActionProposal? Proposal = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    int? IntentVersion = null,
    int InputTokens = 0,
    int OutputTokens = 0);

public sealed record PlannerRequest(
    int IntentVersion,
    string Instruction,
    WindowSnapshot Snapshot,
    bool CanSendImage,
    string? LastActionSummary,
    GoalExpectation? ExpectedGoal);

/// <summary>Port for streaming model planning and visual localization (e.g., DeepSeek Flash adapter in M2).</summary>
public interface IRealtimePlanner
{
    IAsyncEnumerable<PlannerStreamEvent> PlanAsync(PlannerRequest request, CancellationToken ct);
}

public enum ActionExecutionCompletion
{
    Verified = 0,
    Dispatched,
    Blocked,
    Failed,
    Unknown,
}

/// <summary>Receipt returned by the window action executor after a single action attempt.</summary>
public sealed record ActionExecutionReceipt(
    string ActionId,
    ActionExecutionCompletion Completion,
    string? ErrorCode = null,
    bool HasSideEffect = false,
    bool ObservedChange = false,
    string? Message = null,
    bool ReceiptLost = false);

/// <summary>Port for executing a single validated action against the bound window.</summary>
public interface IWindowActionExecutor
{
    Task<ActionExecutionReceipt> ExecuteAsync(
        SessionBinding binding,
        WindowSnapshot snapshot,
        ActionProposal proposal,
        CancellationToken ct);
}

public enum ApprovalOutcome
{
    Approved = 0,
    Rejected,
    Expired,
    Canceled,
}

public sealed record ApprovalRequest(
    int IntentVersion,
    string ActionId,
    string Instruction,
    ActionProposal Proposal,
    bool PreviewMode);

/// <summary>Optional confirmation/preview gate before dispatching an action.</summary>
public interface IActionApprovalGate
{
    Task<ApprovalOutcome> ConfirmAsync(ApprovalRequest request, CancellationToken ct);
}
