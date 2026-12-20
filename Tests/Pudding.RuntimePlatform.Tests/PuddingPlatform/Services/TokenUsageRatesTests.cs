using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingPlatform.Services;

namespace PuddingPlatformTests.Services;

[TestClass]
[TestCategory("Component.PuddingPlatform")]
public class TokenUsageRatesTests
{
    internal static PuddingFileLlmConfigService Config(string url = "https://api.deepseek.com/v1",
        decimal input = 2m, decimal hit = 0.04m, decimal output = 8m, string model = "deepseek-flash")
        => new(new PuddingLlmProvidersConfig
        {
            Providers = [new()
            {
                ProviderId = "deepseek", BaseUrl = url,
                Models = [new()
                {
                    ModelId = model, PricePer1MInputTokens = input,
                    PricePer1MCacheHitTokens = hit, PricePer1MOutputTokens = output
                }]
            }]
        });

    private static TokenUsageRates Rates(PuddingFileLlmConfigService config, string provider = "deepseek")
        => TokenUsageRates.FromModel(config, config.GetAllModels().Single(), provider);

    private static readonly TokenUsageDto Sample = new()
    {
        PromptTokens = 277295, PromptCacheMissTokens = 107567, PromptCacheHitTokens = 169728,
        CompletionTokens = 242, TotalTokens = 277537
    };

    [TestMethod]
    [DataRow("2026-12-11T08:59:59+08:00", true)]
    [DataRow("2026-12-11T01:00:00Z", false)]
    [DataRow("2026-12-11T11:59:59+08:00", false)]
    [DataRow("2026-12-11T12:00:00+08:00", true)]
    [DataRow("2026-12-11T13:59:59+08:00", true)]
    [DataRow("2026-12-11T14:00:00+08:00", false)]
    [DataRow("2026-12-11T17:59:59+08:00", false)]
    [DataRow("2026-12-11T10:00:00Z", true)]
    [DataRow("2026-12-12T08:43:59Z", true)]
    [DataRow("2026-12-13T10:30:00+08:00", true)]
    [DataRow("2026-10-01T10:30:00+08:00", true)]
    [DataRow("2027-02-08T10:30:00+08:00", true)]
    [DataRow("2026-09-06T10:30:00+08:00", false)]
    public void UsesEachInvocationTime(string instant, bool offPeak)
    {
        var rates = Rates(Config());
        var at = DateTimeOffset.Parse(instant);
        var result = rates.Normalize(new(), Sample, at);
        var multiplier = offPeak ? 0.5m : 1m;
        Assert.AreEqual(0.215134m * multiplier, result.InputCost);
        Assert.AreEqual(0.00678912m * multiplier, result.CacheHitCost);
        Assert.AreEqual(0.001936m * multiplier, result.OutputCost);
        Assert.AreEqual(0.22385912m * multiplier, result.TotalCost);
        var expected = (result.InputCost, result.CacheHitCost, result.OutputCost, result.TotalCost);
        Assert.AreEqual(expected, rates.RecordedCosts(at, 107567, 169728, 242,
            result.InputCost, result.CacheHitCost, result.OutputCost, result.TotalCost));
        Assert.AreEqual(expected, rates.RecordedCosts(at, 107567, 169728, 242,
            0.215134m, 0.00678912m, 0.001936m, 0.22385912m));
    }

    [TestMethod]
    public void ComparesAtLedgerScaleWithoutDiscardingARealPriceDifference()
    {
        var rates = Rates(Config());
        var at = DateTimeOffset.Parse("2026-12-08T12:47:32Z");
        Assert.AreEqual((0.000493m, 0.00053248m, 0.00094m, 0.00196548m),
            rates.RecordedCosts(at, 493, 26624, 235, 0.0009859999999999999m, 0.00106496m, 0.00188m, 0.00393096m));
        Assert.AreEqual(0.0039309601m,
            rates.RecordedCosts(at, 493, 26624, 235, 0.0009860001m, 0.00106496m, 0.00188m, 0.0039309601m).Total);
    }

    [TestMethod]
    public void ProtectsCustomPricesOtherEndpointsAndUnverifiedCharges()
    {
        var weekend = DateTimeOffset.Parse("2026-12-12T08:43:59Z");
        Assert.AreEqual(0.22385912m, Rates(Config("https://api.deepseek.com.example.org"))
            .Normalize(new(), Sample, weekend).TotalCost);
        Assert.AreEqual(0.22385912m, Rates(Config(), "proxy").Normalize(new(), Sample, weekend).TotalCost);
        Assert.AreEqual(0.22385912m, Rates(Config(model: "unrelated")).Normalize(new(), Sample, weekend).TotalCost);
        Assert.AreEqual(0.11192956m, Rates(Config(input: 1m, hit: 0.02m, output: 4m))
            .Normalize(new(), Sample, weekend).TotalCost);
        Assert.AreEqual(0.556526m, Rates(Config(hit: 0)).Normalize(new(), Sample, weekend).TotalCost);
        Assert.AreEqual(0.21707m, Rates(Config()).RecordedCosts(weekend, 107567, 169728, 242,
            0.215134m, 0m, 0.001936m, 0.21707m).Total);
        Assert.AreEqual(0.31m, Rates(Config()).RecordedCosts(weekend, 107567, 169728, 242,
            0.215134m, 0.00678912m, 0.001936m, 0.31m).Total);
        Assert.AreEqual(0.003267m, Rates(Config(input: 9m, hit: 0.3m, output: 27m, model: "deepseek-v4-pro"))
            .Normalize(new(), new TokenUsageDto { CompletionTokens = 242 }, weekend).TotalCost);
    }
}
