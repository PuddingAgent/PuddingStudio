using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Configuration;
using PuddingRuntime.Services.Skills;
using PuddingRuntime.Services.Skills.Telemetry;

namespace PuddingRuntimeTests.Services;

/// <summary>
/// 缺陷卡 c3dd89b5：Skill 自动注入的关键词匹配误命中（停用词/短词）+ 单回合注入字节上限。
/// 覆盖：停用词不命中 / 2 字母短词不命中 / 整词边界 / 正对照仍命中 / 超字节上限跳过但仍写遥测。
/// </summary>
[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class SkillEnforcerKeywordFilterTests
{
    private static readonly DateTimeOffset FixedUtc = new(2026, 9, 21, 10, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public async Task StopwordKeyword_ShouldNotMatch()
    {
        using var temp = new TempDataRoot();
        var files = await CreateSkillsAsync(temp,
            ("skill-stopword", "Zeta Fixture", ["in", "the", "not", "id", "os", "的", "了", "我们"]));
        var enforcer = new SkillEnforcerService(
            files, NullLogger<SkillEnforcerService>.Instance, CreateSink(temp.TelemetryDirectory));

        // 消息逐字包含所有停用词，但一个都不应命中
        Assert.IsNull(await enforcer.EnforceAsync("agent-1", "in the not id os 的 了 我们"));

        // 停用词不命中时不应写遥测
        var shards = Directory.Exists(temp.TelemetryDirectory)
            ? Directory.EnumerateFiles(temp.TelemetryDirectory, "*.jsonl").ToList()
            : [];
        Assert.AreEqual(0, shards.Count);
    }

    [TestMethod]
    public async Task TwoLetterAsciiKeyword_ShouldNotMatch()
    {
        using var temp = new TempDataRoot();
        var files = await CreateSkillsAsync(temp,
            ("skill-short", "Zeta Fixture", ["ai", "js", "go"]));
        var enforcer = new SkillEnforcerService(files, NullLogger<SkillEnforcerService>.Instance);

        // 2 字母短词原样出现在消息里，也不得命中（原 bug 的直接来源）
        Assert.IsNull(await enforcer.EnforceAsync("agent-1", "use ai and js to go now"));
    }

    [TestMethod]
    public async Task WholeWordAsciiKeyword_ShouldMatchOnWordBoundary_AndRejectEmbeddedSubstring()
    {
        using var temp = new TempDataRoot();
        var files = await CreateSkillsAsync(temp, ("skill-cat", "Zeta Fixture", ["cat"]));
        var enforcer = new SkillEnforcerService(files, NullLogger<SkillEnforcerService>.Instance);

        // 正对照：整词出现必须命中
        var hit = await enforcer.EnforceAsync("agent-1", "please use cat now");
        Assert.IsNotNull(hit);
        Assert.AreEqual("skill-cat", hit[0].SkillId);

        // 子串嵌入长词中不得命中
        Assert.IsNull(await enforcer.EnforceAsync("agent-1", "please concatenate the lists"));
        Assert.IsNull(await enforcer.EnforceAsync("agent-1", "category catalog"));

        // CJK 紧邻视为词边界：中文语境「用cat处理」仍应命中
        var cjkAdjacent = await enforcer.EnforceAsync("agent-1", "用cat处理");
        Assert.IsNotNull(cjkAdjacent);
        Assert.AreEqual("skill-cat", cjkAdjacent[0].SkillId);
    }

    [TestMethod]
    public async Task CjkKeyword_ShouldStillMatch_AndChineseStopwordShouldNot()
    {
        using var temp = new TempDataRoot();
        var files = await CreateSkillsWithMarkdownAsync(temp,
            ("skill-cn", "Zeta Fixture", ["关键词"], "# 中文技能\n\n正文"),
            ("skill-zh-stop", "Yeta Fixture", ["的"], "# 停用词技能\n\n正文"));
        var enforcer = new SkillEnforcerService(files, NullLogger<SkillEnforcerService>.Instance);

        // 正对照：正常中文关键词仍命中
        var hit = await enforcer.EnforceAsync("agent-1", "请帮我检查这个关键词配置");
        Assert.IsNotNull(hit);
        Assert.HasCount(1, hit);
        Assert.AreEqual("skill-cn", hit[0].SkillId);

        // 中文停用词「的」命中消息但不得触发注入
        Assert.IsNull(await enforcer.EnforceAsync("agent-1", "这里有问题"));
    }

    [TestMethod]
    public async Task MatchedKeywords_ShouldRecordOnlyKeywordsThatPassedFilter()
    {
        using var temp = new TempDataRoot();
        var files = await CreateSkillsAsync(temp, ("skill-kw", "Zeta Fixture", ["in", "alpha"]));
        var enforcer = new SkillEnforcerService(
            files, NullLogger<SkillEnforcerService>.Instance, CreateSink(temp.TelemetryDirectory));

        var result = await enforcer.EnforceAsync("agent-1", "in alpha");
        Assert.IsNotNull(result);

        var path = Path.Combine(temp.TelemetryDirectory, "skill-usage-20260921.jsonl");
        using var doc = JsonDocument.Parse(File.ReadAllText(path).TrimEnd('\n'));
        var keywords = doc.RootElement.GetProperty("matchedKeywords")
            .EnumerateArray()
            .Select(e => e.GetString())
            .ToArray();
        CollectionAssert.AreEquivalent(new[] { "alpha" }, keywords);
        Assert.AreEqual("injected", doc.RootElement.GetProperty("outcome").GetString());
    }

    [TestMethod]
    public async Task ByteBudget_ShouldSkipOversizedSkill_AndStillWriteTelemetry()
    {
        using var temp = new TempDataRoot();
        var hugeContent = "# Big\n\n" + new string('x', SkillEnforcerService.MaxInjectionBytesPerTurn);
        var files = await CreateSkillsWithMarkdownAsync(temp,
            ("big-skill", "Zeta Fixture", ["bigalpha"], hugeContent),
            ("small-skill", "Yeta Fixture", ["smallalpha"], "# Small\n\ncompact-body"));
        var enforcer = new SkillEnforcerService(
            files, NullLogger<SkillEnforcerService>.Instance, CreateSink(temp.TelemetryDirectory));

        var result = await enforcer.EnforceAsync("agent-1", "bigalpha smallalpha");
        Assert.IsNotNull(result);
        Assert.HasCount(1, result);
        Assert.AreEqual("small-skill", result[0].SkillId);

        var path = Path.Combine(temp.TelemetryDirectory, "skill-usage-20260921.jsonl");
        var lines = File.ReadAllLines(path);
        Assert.AreEqual(2, lines.Length, "命中但超限也要留一条遥测记录");

        var records = lines
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .ToDictionary(el => el.GetProperty("skillId").GetString()!);

        var big = records["big-skill"];
        Assert.AreEqual("skippedByBudget", big.GetProperty("outcome").GetString());
        Assert.IsFalse(big.GetProperty("injected").GetBoolean());
        Assert.AreEqual(0, big.GetProperty("contentBytes").GetInt32());
        StringAssert.Contains(big.GetProperty("failureReason").GetString(), "budget");

        var small = records["small-skill"];
        Assert.AreEqual("injected", small.GetProperty("outcome").GetString());
        Assert.IsTrue(small.GetProperty("injected").GetBoolean());
        Assert.AreEqual(
            Encoding.UTF8.GetByteCount("# Small\n\ncompact-body"),
            small.GetProperty("contentBytes").GetInt32());
    }

    [TestMethod]
    public async Task ByteBudget_TwoMediumSkills_OnlyOneInjected_TotalWithinLimit()
    {
        using var temp = new TempDataRoot();
        var medium = "# Medium\n\n" + new string('y', 20 * 1024);
        var files = await CreateSkillsWithMarkdownAsync(temp,
            ("med-a", "Zeta Fixture", ["medalpha"], medium),
            ("med-b", "Yeta Fixture", ["medbeta"], medium));
        var enforcer = new SkillEnforcerService(
            files, NullLogger<SkillEnforcerService>.Instance, CreateSink(temp.TelemetryDirectory));

        var result = await enforcer.EnforceAsync("agent-1", "medalpha medbeta");
        Assert.IsNotNull(result);
        Assert.HasCount(1, result, "两个 20KB 技能总字节超过 32KB 上限，只能注入一个");

        var totalBytes = result.Sum(r => Encoding.UTF8.GetByteCount(r.MarkdownContent));
        Assert.IsTrue(totalBytes <= SkillEnforcerService.MaxInjectionBytesPerTurn);

        var path = Path.Combine(temp.TelemetryDirectory, "skill-usage-20260921.jsonl");
        var records = File.ReadAllLines(path)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .ToList();
        Assert.AreEqual(2, records.Count);
        Assert.AreEqual(1, records.Count(r => r.GetProperty("outcome").GetString() == "injected"));
        Assert.AreEqual(1, records.Count(r => r.GetProperty("outcome").GetString() == "skippedByBudget"));
    }

    // ───────────────────────── helpers（与 Services 下既有测试同形） ─────────────────────────

    private static JsonlSkillUsageTelemetrySink CreateSink(string directory) =>
        new(directory, NullLogger<JsonlSkillUsageTelemetrySink>.Instance, () => FixedUtc);

    private static async Task<AgentSkillFileService> CreateSkillsWithMarkdownAsync(
        TempDataRoot temp,
        params (string SkillId, string Name, string[] Keywords, string Markdown)[] skills)
    {
        var files = new AgentSkillFileService(temp.Paths);
        foreach (var (skillId, name, keywords, markdown) in skills)
        {
            await files.CreateAsync("agent-1", new AgentSkillCreateRequest
            {
                SkillId = skillId,
                Name = name,
                Keywords = keywords,
                SkillMarkdown = markdown,
            });
        }

        return files;
    }

    private static async Task<AgentSkillFileService> CreateSkillsAsync(
        TempDataRoot temp,
        params (string SkillId, string Name, string[] Keywords)[] skills)
    {
        var files = new AgentSkillFileService(temp.Paths);
        foreach (var (skillId, name, keywords) in skills)
        {
            await files.CreateAsync("agent-1", new AgentSkillCreateRequest
            {
                SkillId = skillId,
                Name = name,
                Keywords = keywords,
                SkillMarkdown = "# Test Skill\n\ncontent-body",
            });
        }

        return files;
    }

    private sealed class TempDataRoot : IDisposable
    {
        public TempDataRoot()
        {
            Root = Path.Combine(Path.GetTempPath(), "pudding-skill-keyword-filter-tests", Guid.NewGuid().ToString("N"));
            Paths = PuddingDataPaths.FromRoot(Root);
            TelemetryDirectory = Path.Combine(Root, "telemetry");
        }

        public string Root { get; }

        public PuddingDataPaths Paths { get; }

        public string TelemetryDirectory { get; }

        public void Dispose()
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
    }
}
