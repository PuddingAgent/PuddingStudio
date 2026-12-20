namespace PuddingRealtimeAgent;

/// <summary>M4-3. Only finalized short text can reach the in-process classifier.</summary>
public sealed record LocalIntentModelOptions(bool Enabled = false);

/// <summary>A direction hint, never a tool call, target, snapshot or authorization.</summary>
public readonly record struct LocalIntentPrediction(ScrollDirection? Direction, double Score);

public interface ILocalIntentModel
{
    Task<LocalIntentPrediction> PredictAsync(string text, CancellationToken ct);
}

/// <summary>
/// Frozen nearest-neighbour model over character bigrams. Dice similarity is a ranking
/// score, not a probability. Opposite-direction ties abstain. No per-session state.
/// </summary>
public sealed class BigramScrollIntentModel : ILocalIntentModel
{
    private static readonly (ScrollDirection Label, HashSet<int> Features)[] Examples =
    [
        (ScrollDirection.Down, Bigrams("往下翻一页")),
        (ScrollDirection.Down, Bigrams("向下滑一屏")),
        (ScrollDirection.Down, Bigrams("下滑一下")),
        (ScrollDirection.Down, Bigrams("向下滚一页")),
        (ScrollDirection.Up, Bigrams("往上翻一页")),
        (ScrollDirection.Up, Bigrams("向上滑一屏")),
        (ScrollDirection.Up, Bigrams("上滑一下")),
        (ScrollDirection.Up, Bigrams("向上滚一页")),
    ];

    public Task<LocalIntentPrediction> PredictAsync(string text, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var input = Bigrams(text);
        ScrollDirection? direction = null;
        double best = 0;
        foreach (var (label, features) in Examples)
        {
            var score = 2.0 * features.Count(input.Contains) / (features.Count + input.Count);
            if (score > best)
            {
                direction = label;
                best = score;
            }
            else if (score == best && direction != label)
            {
                direction = null;
            }
        }

        return Task.FromResult(new LocalIntentPrediction(direction, best));
    }

    private static HashSet<int> Bigrams(string text)
    {
        var result = new HashSet<int>();
        for (var i = 1; i < text.Length; i++)
            result.Add((text[i - 1] << 16) | text[i]);
        return result;
    }
}

internal static class LocalIntentRouting
{
    internal const double MinimumScore = 0.70;

    // Reject negation, compound requests, arbitrary payloads and visual targets before inference.
    // Keep this separate from the model: a high score alone can never authorize an action.
    private static readonly System.Text.RegularExpressions.Regex Candidate = new(
        @"\A(?:请|帮我|麻烦)?(?<text>(?:向|往)?[上下](?:翻|滑动?|滚动?)(?:一页|一屏|一下)?)。?\z",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static string? CandidateText(string instruction, WindowSnapshot snapshot, GoalExpectation? goal)
    {
        if (instruction.Length > 24 || snapshot.IsVisualOnly || snapshot.Visual is not null
            || snapshot.IsIncomplete || snapshot.ActivePopupTitle is not null
            || goal is { Kind: not IntentGoalKind.Scroll })
            return null;

        var match = Candidate.Match(instruction.Trim());
        return match.Success ? match.Groups["text"].Value : null;
    }

    internal static LocalMatchResult Resolve(
        LocalIntentPrediction prediction, string text, WindowSnapshot snapshot,
        int version, string actionId, GoalExpectation? goal)
    {
        // Validate the stated direction and target even when the classifier abstains.
        var down = text.TrimStart('向', '往').StartsWith('下');
        var direction = down ? ScrollDirection.Down : ScrollDirection.Up;
        if (prediction.Direction is { } predicted && predicted != direction
            || goal?.ExpectedScrollDirection is { } expected && expected != direction)
            return new(LocalMatchKind.Ambiguous);

        var action = down ? "scroll_down" : "scroll_up";
        var targets = snapshot.Controls.Where(c => c.SupportsAction(action)).Take(2).ToArray();
        if (targets.Length != 1 || goal?.TargetControlName is { } name && name != targets[0].Name)
            return new(LocalMatchKind.Ambiguous);
        if (LocalIntentMatcher.IsHighRiskAction(action, targets[0]))
            return new(LocalMatchKind.HighRiskBlocked);
        if (prediction.Direction is null || prediction.Score < MinimumScore)
            return new(LocalMatchKind.NoLocalMatch);

        var result = LocalIntentMatcher.TryMatch(down ? "向下滚动" : "向上滚动", snapshot, version, actionId);
        return result.Proposal is { } proposal
            ? result with { Proposal = proposal with { Source = "local_model" } }
            : result;
    }
}
