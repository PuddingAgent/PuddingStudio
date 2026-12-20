using System.Text.Json;
using PuddingCode.Models;
using PuddingCode.Platform;

namespace PuddingCoreTests;

[TestClass]
[TestCategory("Component.PuddingCore")]
public sealed class ExactTokenizerRequestMeasurementTests
{
    private static void RequireExactTokenizer()
    {
        if (!ContextUsageSnapshotStore.DescribeTokenization().Models.Any(m => m.IsExact))
            Assert.Inconclusive("Run with PUDDING_TOKENIZER_ASSETS pointing to the DeepSeek vocabulary directory.");
    }

    [TestMethod]
    public void ProductionCountTokens_MatchesIndependentUnicodeVectors()
    {
        RequireExactTokenizer();
        using var document = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "unicode-regressions.json")));
        foreach (var vector in document.RootElement.GetProperty("vectors").EnumerateArray())
            Assert.AreEqual(vector.GetProperty("ids").GetArrayLength(),
                ContextUsageSnapshotStore.CountTokens(vector.GetProperty("text").GetString(), "deepseek-flash"));
    }

    [TestMethod]
    public void DeepSeekToolOverhead_OnlyForNonEmptyResponsesSchemas_UsesProjectedProperties()
    {
        RequireExactTokenizer();
        const string model = "deepseek-flash";
        var store = new ContextUsageSnapshotStore();
        var regular = new LlmToolDefinition
        {
            Name = "lookup", Description = "查询",
            Parameters = new([new("name", "string", "名称")], []),
        };
        var raw = new LlmToolDefinition
        {
            Name = "pick", Description = "选择",
            Parameters = new([], [], JsonSerializer.SerializeToElement(new
            {
                type = "object", properties = new { a = new { type = "string" }, b = new { type = "number" } },
            })),
        };
        const string wire = """
            [{"type":"function","name":"lookup","description":"查询","parameters":{"type":"object","properties":{"name":{"type":"string","description":"名称"}},"required":[]}},{"type":"function","name":"pick","description":"选择","parameters":{"type":"object","properties":{"a":{"type":"string"},"b":{"type":"number"}}}}]
            """;
        var snapshot = store.MeasureLlmRequest("tools", [], [regular, raw], model, "responses");
        Assert.AreEqual(ContextUsageSnapshotStore.CountTokens(wire, model) + 208 + 4 * (2 + 3), snapshot.ToolDefinitionTokens);
        Assert.AreEqual(snapshot.ToolDefinitionTokens, snapshot.RawEstimatedTokens);
        Assert.AreEqual(0, store.MeasureLlmRequest("empty", [], [], model, "responses").UsedTokens);
        Assert.AreEqual(0, store.MeasureLlmRequest("none", [], null, model, "responses").UsedTokens);
        var other = store.MeasureLlmRequest("other", [], [regular], model, "anthropic");
        Assert.AreEqual(store.MeasureLlmRequest("base", [], [regular], model).UsedTokens, other.UsedTokens);
    }

    [TestMethod]
    public void WarmCompactionMeasurement_HandlesEmojiInLongContentAndReasoning()
    {
        RequireExactTokenizer();
        // Independent Rust tokenizer: five tokens per line. Newline closes each split.
        var content = string.Concat(Enumerable.Repeat("你好 world 😀\n", 4000));
        var store = new ContextUsageSnapshotStore();
        var measured = store.MeasureLlmRequest("unicode-request",
            [new ChatMessage(ChatRole.User, content),
             new ChatMessage(ChatRole.Assistant, content, ReasoningContent: content)],
            tools: null, modelId: "deepseek-flash");

        Assert.AreEqual(60008, measured.RawEstimatedTokens); // 3 x 20,000 + 2 message envelopes
        Assert.AreEqual(20000, measured.ReasoningTokens);
        Assert.AreEqual(40008, measured.ConversationTokens);
        Assert.IsFalse(store.TryGet("unicode-request", out _), "Pre-compaction measurement must not publish a candidate.");
    }
}
