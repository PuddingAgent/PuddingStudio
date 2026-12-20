using PuddingRuntime.Services.AgentLoop;

namespace PuddingRuntimeTests.Services;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class AgentExecutionOutcomePolicyTests
{
    private const string CompleteReportContainingFailureState = """
        SUMMARY:
        The delegated exploration completed and produced a concrete result for the parent Agent.
        CHANGES:
        none because the exploration was read-only.
        EVIDENCE:
        The first command failed. After the fix the test report reads TOTAL 31 PASSED 31 FAILED 0.
        RISKS:
        Runtime behavior can change when the projection implementation is modified.
        BLOCKERS:
        none because every required source artifact was available.
        """;

    [TestMethod]
    public void CompleteCanonicalReport_IsNotDowngradedByRecoverableToolFailure()
    {
        var shouldDowngrade = AgentExecutionOutcomePolicy.ShouldDowngradeSuccessfulExecution(
            currentlySuccessful: true,
            toolFailureCount: 1,
            trailingToolFailureCount: 1,
            finalReply: CompleteReportContainingFailureState);

        Assert.IsFalse(shouldDowngrade);
    }

    [TestMethod]
    public void MarkdownReport_WithoutDeclaredContract_SurvivesTrailingToolFailure()
    {
        var markdown = System.Text.RegularExpressions.Regex.Replace(
            CompleteReportContainingFailureState, @"(?m)^([A-Z]+):", "## $1");
        Assert.IsTrue(CanonicalWorkReport.TryValidate(markdown, out var error), error);
        Assert.IsFalse(AgentExecutionOutcomePolicy.ShouldDowngradeSuccessfulExecution(true, 1, 1, markdown));
    }

    [TestMethod]
    [DataRow("31 passed, 0 failed", 0, false)]
    [DataRow("0 FAILED; FAILED 0; failed: 0; failed = 0; 失败 0; 0 失败", 1, false)]
    [DataRow("Failed: 0", 1, false)]
    [DataRow("The review covered the Failed and Completed enum values.", 1, false)]
    [DataRow("The command failed on the first attempt. All 31 tests passed on retry.", 0, false)]
    [DataRow("31 passed, 0 failed. The upload command failed.", 1, true)]
    [DataRow("Execution failed because the requested file could not be read.", 1, true)]
    [DataRow("Execution failed because the requested file could not be read.", 0, true)]
    [DataRow("Execution failed because the file was locked. All tests passed on retry.", 0, false)]
    [DataRow("Command timed out while reading the file.", 1, true)]
    [DataRow("Failed to read the file.", 1, true)]
    [DataRow("FAILED", 1, true)]
    [DataRow("运行失败：无法读取文件。", 1, true)]
    public void PlainReply_UsesFailureStatementsAndTrailingToolResults(string reply, int trailingFailures, bool expected)
    {
        Assert.AreEqual(expected, AgentExecutionOutcomePolicy.ShouldDowngradeSuccessfulExecution(true, 1, trailingFailures, reply));
    }

    [TestMethod]
    public void TruncatedProviderOutput_AllowsExactlyOneBoundedRecoveryRound()
    {
        Assert.IsTrue(AgentOutputTruncationPolicy.IsTruncated("length"));
        Assert.IsTrue(AgentOutputTruncationPolicy.IsTruncated("incomplete"));
        Assert.IsTrue(AgentOutputTruncationPolicy.ShouldRetry(0, round: 0, maxRounds: 25));
        Assert.IsFalse(AgentOutputTruncationPolicy.ShouldRetry(1, round: 1, maxRounds: 25));
        Assert.IsFalse(AgentOutputTruncationPolicy.ShouldRetry(0, round: 0, maxRounds: 1));
    }

    [TestMethod]
    public void TruncationRecoveryPrompt_RequiresImmediateActionWithoutReasoningReplay()
    {
        var prompt = AgentOutputTruncationPolicy.RecoveryPrompt(hadDisplayableContent: false);

        StringAssert.Contains(prompt, "single best next tool");
        StringAssert.Contains(prompt, "Do not continue or restate");
    }
}
