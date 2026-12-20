using PuddingCliQuota;

namespace PuddingCliQuotaTests;

[TestClass]
[TestCategory("Component.PuddingCliQuota")]
[TestCategory("Domain.Foundation")]
public sealed class AgyUsageParserTests
{
    public const string SampleAgyOutput =
        "Gemini Models\tWeekly Limit Remaining\t11%\t2026-12-21T06:03:56Z\r\n" +
        "Gemini Models\tFive Hour Limit Remaining\t22%\t2026-12-19T06:50:33Z\r\n" +
        "Claude and GPT models\tWeekly Limit Remaining\t0%\t2026-12-24T13:47:59Z\r\n" +
        "Claude and GPT models\tFive Hour Limit Remaining\tdisabled\r\n";

    [TestMethod]
    public void Parse_ValidFourLineOutput_ReturnsTwoGroupsWithLimitsAndDisabled()
    {
        var result = AgyUsageParser.Parse(SampleAgyOutput);

        Assert.IsTrue(result.Success, result.Error);
        Assert.HasCount(2, result.Groups);

        var gemini = result.Groups[0];
        Assert.AreEqual("Gemini Models", gemini.GroupName);
        Assert.HasCount(2, gemini.Limits);
        Assert.AreEqual("Weekly Limit Remaining", gemini.Limits[0].Window);
        Assert.AreEqual(AgyUsageParser.WindowWeekly, gemini.Limits[0].WindowKind);
        Assert.AreEqual(11, gemini.Limits[0].RemainingPercent);
        Assert.IsFalse(gemini.Limits[0].IsDisabled);
        Assert.AreEqual(DateTimeOffset.Parse("2026-12-21T06:03:56Z"), gemini.Limits[0].ResetAtUtc);

        Assert.AreEqual("Five Hour Limit Remaining", gemini.Limits[1].Window);
        Assert.AreEqual(AgyUsageParser.WindowFiveHour, gemini.Limits[1].WindowKind);
        Assert.AreEqual(22, gemini.Limits[1].RemainingPercent);
        Assert.IsFalse(gemini.Limits[1].IsDisabled);
        Assert.AreEqual(DateTimeOffset.Parse("2026-12-19T06:50:33Z"), gemini.Limits[1].ResetAtUtc);

        var claude = result.Groups[1];
        Assert.AreEqual("Claude and GPT models", claude.GroupName);
        Assert.HasCount(2, claude.Limits);
        Assert.AreEqual(0, claude.Limits[0].RemainingPercent);
        Assert.IsFalse(claude.Limits[0].IsDisabled);
        Assert.AreEqual(DateTimeOffset.Parse("2026-12-24T13:47:59Z"), claude.Limits[0].ResetAtUtc);

        Assert.IsTrue(claude.Limits[1].IsDisabled);
        Assert.IsNull(claude.Limits[1].RemainingPercent, "disabled 窗口绝不能伪造为 0%");
        Assert.IsNull(claude.Limits[1].ResetAtUtc);
    }

    [TestMethod]
    public void Parse_StripsAnsiCodesAndBlankLines()
    {
        var stdout = "\n\u001b[32mGemini Models\u001b[0m\tWeekly Limit Remaining\t100%\t2026-12-25T00:00:00Z\n   \n";
        var result = AgyUsageParser.Parse(stdout);

        Assert.IsTrue(result.Success, result.Error);
        Assert.HasCount(1, result.Groups);
        Assert.AreEqual("Gemini Models", result.Groups[0].GroupName);
        Assert.AreEqual(100, result.Groups[0].Limits[0].RemainingPercent);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   \r\n  ")]
    public void Parse_EmptyOrWhitespace_FailsWithoutFabricating(string? stdout)
    {
        var result = AgyUsageParser.Parse(stdout);

        Assert.IsFalse(result.Success);
        Assert.HasCount(0, result.Groups);
        Assert.IsFalse(string.IsNullOrWhiteSpace(result.Error));
    }

    [TestMethod]
    [DataRow("Gemini Models  Weekly Limit Remaining  11%")]
    [DataRow("Gemini Models\tWeekly Limit Remaining\t-5%\t2026-12-21T06:03:56Z")]
    [DataRow("Gemini Models\tWeekly Limit Remaining\t101%\t2026-12-21T06:03:56Z")]
    [DataRow("Gemini Models\tWeekly Limit Remaining\tabc%\t2026-12-21T06:03:56Z")]
    [DataRow("Gemini Models\tWeekly Limit Remaining\t11%\tnot-a-timestamp")]
    [DataRow("\tWeekly Limit Remaining\t11%\t2026-12-21T06:03:56Z")]
    public void Parse_MalformedLines_FailWithoutFabricating(string stdout)
    {
        var result = AgyUsageParser.Parse(stdout);

        Assert.IsFalse(result.Success);
        Assert.HasCount(0, result.Groups);
        Assert.IsFalse(string.IsNullOrWhiteSpace(result.Error));
    }

    [TestMethod]
    public void Boundary_PuddingCliQuota_HasNoPuddingProjectReferences()
    {
        var referenced = typeof(CliQuotaService).Assembly.GetReferencedAssemblies();
        var puddingRefs = referenced
            .Where(a => a.Name is not null && a.Name.StartsWith("Pudding", StringComparison.OrdinalIgnoreCase))
            .Select(a => a.Name)
            .ToList();

        Assert.HasCount(0, puddingRefs, $"PuddingCliQuota 必须为零依赖叶子，但发现了引用: {string.Join(", ", puddingRefs)}");
    }
}
