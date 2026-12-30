using PuddingGrep;

namespace PuddingGrepTests;

[TestClass]
[TestCategory("Component.PuddingGrep")]
public sealed class PreparedGrepTests
{
    [TestMethod]
    public void LiteralPreservesOrdinalCaseAndCancellation()
    {
        var matcher = GrepMatcher.ForLiteral("A.", false);
        Assert.AreEqual(GrepMatchOutcome.NoMatch, matcher.TryMatch("ax", default));
        Assert.AreEqual(GrepMatchOutcome.Matched, matcher.TryMatch("a.", default));
        Assert.Throws<OperationCanceledException>(() => matcher.TryMatch("A.", new(true)));
        Assert.AreEqual(GrepMatchOutcome.NoMatch, matcher.TryMatch(null, new(true)));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ZeroWidthMatchDoesNotNeedASpan(bool nonBacktracking)
    {
        var matcher = GrepMatcher.ForRegex("^$", true, TimeSpan.FromMilliseconds(250), nonBacktracking);
        Assert.AreEqual(GrepMatchOutcome.Matched, matcher.TryMatch("", default));
        Assert.AreEqual(GrepMatchOutcome.NoMatch, matcher.TryMatch("item", default));
    }

    [TestMethod]
    public void NonBacktrackingIsEnforcedOnlyWhenRequested()
    {
        const string pattern = "(?=a)";
        var timeout = TimeSpan.FromMilliseconds(250);
        Assert.Throws<NotSupportedException>(() => GrepMatcher.ForRegex(pattern, true, timeout, nonBacktracking: true));
        Assert.AreEqual(GrepMatchOutcome.Matched, GrepMatcher.ForRegex(pattern, true, timeout).TryMatch("a", default));
        Assert.Throws<ArgumentException>(() => GrepMatcher.ForRegex("[", true, timeout));
    }

    [TestMethod]
    public void TimeoutIsNotANegativeMatch()
    {
        var matcher = GrepMatcher.ForRegex("^(a+)+$", true, TimeSpan.FromMilliseconds(1));
        Assert.AreEqual(GrepMatchOutcome.Timeout, matcher.TryMatch(new string('a', 8192) + "!", default));
    }
}
