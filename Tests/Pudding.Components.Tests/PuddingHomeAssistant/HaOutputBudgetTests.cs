using System.Text.Json;
using PuddingHomeAssistant.Contracts;
using PuddingHomeAssistant.Policy;

namespace PuddingHomeAssistantTests;

[TestClass]
[TestCategory("Component.PuddingHomeAssistant")]
[TestCategory("Domain.Extensions")]
public sealed class HaOutputBudgetTests
{
    private static HaState State(string entityId, string state = "on", int attributeBytes = 0)
    {
        Dictionary<string, JsonElement>? attrs = null;
        if (attributeBytes > 0)
        {
            attrs = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["blob"] = JsonDocument.Parse($"\"{new string('x', attributeBytes)}\"").RootElement.Clone(),
            };
        }

        return new HaState(entityId, state, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, attrs);
    }

    [DataTestMethod]
    [DataRow(null, 50)]
    [DataRow(0, 50)]
    [DataRow(-5, 50)]
    [DataRow(1, 1)]
    [DataRow(499, 499)]
    [DataRow(500, 500)]
    [DataRow(501, 500)]
    [DataRow(100000, 500)]
    public void NormalizeLimit_ClampsToBounds(int? requested, int expected)
    {
        Assert.AreEqual(expected, HaOutputBudget.NormalizeLimit(requested));
    }

    [TestMethod]
    public void Project_FiltersByDomain_AndReportsTotals()
    {
        var states = new[]
        {
            State("light.a"), State("light.b"), State("switch.c"),
        };

        var page = HaOutputBudget.Project(states, 10, domains: ["light"]);

        Assert.AreEqual(2, page.Total);
        Assert.AreEqual(2, page.Returned);
        Assert.IsFalse(page.Truncated);
        CollectionAssert.AreEqual(new[] { "light.a", "light.b" }, page.Items.Select(x => x.EntityId).ToArray());
    }

    [TestMethod]
    public void Project_EntityIdTakesPriorityOverDomains()
    {
        var states = new[] { State("light.a"), State("light.b"), State("switch.c") };
        var page = HaOutputBudget.Project(states, 10, domains: ["switch"], entityId: "light.b");

        Assert.AreEqual(1, page.Total);
        Assert.AreEqual("light.b", page.Items[0].EntityId);
    }

    [TestMethod]
    public void Project_TruncatesWithExplicitFlags()
    {
        var states = Enumerable.Range(0, 100).Select(i => State($"light.l{i}")).ToArray();
        var page = HaOutputBudget.Project(states, 50);

        Assert.AreEqual(100, page.Total);
        Assert.AreEqual(50, page.Returned);
        Assert.IsTrue(page.Truncated);
    }

    [TestMethod]
    public void Project_OmitsAttributesUnlessRequested()
    {
        var states = new[] { State("light.a", attributeBytes: 32) };

        var withoutAttributes = HaOutputBudget.Project(states, 10);
        Assert.IsNull(withoutAttributes.Items[0].Attributes);

        var withAttributes = HaOutputBudget.Project(states, 10, fields: ["state", "attributes"]);
        Assert.IsNotNull(withAttributes.Items[0].Attributes);
    }

    [TestMethod]
    public void Project_StaysWithinByteBudget_WhenAttributesAreHuge()
    {
        // 20 条 × 20 KiB attributes，远超 256 KiB 预算
        var states = Enumerable.Range(0, 20)
            .Select(i => State($"light.big{i}", attributeBytes: 20 * 1024))
            .ToArray();

        var page = HaOutputBudget.Project(states, 500, fields: ["attributes"]);

        Assert.IsTrue(page.EstimatedBytes <= HaOutputBudget.MaxBytes,
            $"EstimatedBytes={page.EstimatedBytes} 超过预算 {HaOutputBudget.MaxBytes}");
        Assert.IsTrue(page.Returned < states.Length, "应当在字节预算处被截断");
        Assert.IsTrue(page.Truncated);
        Assert.AreEqual(states.Length, page.Total);
    }

    [TestMethod]
    public void Project_EmptyInput_IsNotTruncated()
    {
        var page = HaOutputBudget.Project([], 10);
        Assert.AreEqual(0, page.Total);
        Assert.AreEqual(0, page.Returned);
        Assert.IsFalse(page.Truncated);
    }

    private static HaState NamedState(string entityId, string friendlyName)
    {
        var attrs = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["friendly_name"] = JsonSerializer.SerializeToElement(friendlyName),
        };

        return new HaState(entityId, "on", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, attrs);
    }

    [TestMethod]
    public void Project_AlwaysCarriesFriendlyNameEvenWithoutAttributes()
    {
        // 实体 ID 不可读（light.linp_cn_889128040_...），不带 friendly_name 时
        // 调用方无法判断它是“主卧室灯光”还是“阳台灯”，而挑错实体就等同于挑错设备。
        var states = new[] { NamedState("light.linp_cn_889128040_t2dbw1_s_8_indicator_light", "主卧室灯光  指示灯") };

        var page = HaOutputBudget.Project(states, 10);

        Assert.IsNull(page.Items[0].Attributes, "默认不得回传 attributes");
        Assert.AreEqual("主卧室灯光  指示灯", page.Items[0].Name);
    }

    [TestMethod]
    public void Project_OmitsNameWhenFriendlyNameIsAbsentOrNotAString()
    {
        var noName = new HaState("light.a", "on", null, null,
            new Dictionary<string, JsonElement>(StringComparer.Ordinal));
        var numericName = new HaState("light.b", "on", null, null,
            new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["friendly_name"] = JsonSerializer.SerializeToElement(42),
            });
        var blankName = new HaState("light.c", "on", null, null,
            new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["friendly_name"] = JsonSerializer.SerializeToElement("   "),
            });

        var page = HaOutputBudget.Project([noName, numericName, blankName], 10);

        Assert.IsNull(page.Items[0].Name);
        Assert.IsNull(page.Items[1].Name, "非字符串的 friendly_name 不得被当成名称");
        Assert.IsNull(page.Items[2].Name, "纯空白不得被当成名称");
    }

    [TestMethod]
    public void ResolveName_ReturnsNullForNullAttributes()
    {
        Assert.IsNull(HaOutputBudget.ResolveName(null));
    }

    private static HaState Classed(string entityId, string deviceClass, string friendlyName)
    {
        var attrs = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["device_class"] = JsonSerializer.SerializeToElement(deviceClass),
            ["friendly_name"] = JsonSerializer.SerializeToElement(friendlyName),
        };

        return new HaState(entityId, "1", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, attrs);
    }

    [TestMethod]
    public void Project_FiltersByDeviceClass()
    {
        var states = new[]
        {
            Classed("sensor.a_temp", "temperature", "主卧温度"),
            Classed("sensor.b_hum", "humidity", "主卧湿度"),
            Classed("sensor.c_batt", "battery", "主卧电量"),
            new HaState("sensor.d_plain", "1", null, null, null),
        };

        var page = HaOutputBudget.Project(states, 10, deviceClasses: ["temperature", "humidity"]);

        Assert.AreEqual(2, page.Total);
        CollectionAssert.AreEqual(
            new[] { "sensor.a_temp", "sensor.b_hum" },
            page.Items.Select(x => x.EntityId).ToArray());
    }

    [TestMethod]
    public void Project_FiltersByNameContainsCaseInsensitively()
    {
        var states = new[]
        {
            Classed("sensor.a", "temperature", "客厅空气净化器  温度"),
            Classed("sensor.b", "temperature", "北卧室温湿度计  温度"),
            Classed("sensor.c", "humidity", "客厅湿度"),
        };

        var page = HaOutputBudget.Project(states, 10, nameContains: "客厅");

        Assert.AreEqual(2, page.Total);
        CollectionAssert.AreEqual(
            new[] { "sensor.a", "sensor.c" },
            page.Items.Select(x => x.EntityId).ToArray());
    }

    [TestMethod]
    public void Project_AfterCursorPaginatesWithoutGapsOrDuplicates()
    {
        var states = Enumerable.Range(0, 5).Select(i => State($"sensor.s{i}")).ToArray();

        var first = HaOutputBudget.Project(states, 2);
        Assert.AreEqual(2, first.Returned);
        Assert.IsTrue(first.Truncated);
        CollectionAssert.AreEqual(new[] { "sensor.s0", "sensor.s1" }, first.Items.Select(x => x.EntityId).ToArray());
        Assert.AreEqual("sensor.s1", first.NextAfter);
        Assert.AreEqual(5, first.Total, "第一页的 total 是过滤后的全集");

        var second = HaOutputBudget.Project(states, 2, after: first.NextAfter);
        CollectionAssert.AreEqual(new[] { "sensor.s2", "sensor.s3" }, second.Items.Select(x => x.EntityId).ToArray());
        Assert.AreEqual("sensor.s3", second.NextAfter);
        Assert.AreEqual(5, second.Total, "total 是过滤后的全集，不随分页变化（回归：曾随游标递减为剩余数）");

        var third = HaOutputBudget.Project(states, 2, after: second.NextAfter);
        Assert.AreEqual(1, third.Returned);
        Assert.IsFalse(third.Truncated);
        Assert.IsNull(third.NextAfter, "最后一页不得给游标，否则调用方会无限循环");
        Assert.AreEqual(5, third.Total, "最后一页的 total 仍是全集");
    }

    [TestMethod]
    public void Project_OrdersByEntityIdSoCursorIsStable()
    {
        // 输入乱序：HA 不保证返回顺序稳定，游标必须基于排序后的全序。
        var states = new[] { State("sensor.c"), State("sensor.a"), State("sensor.b") };

        var page = HaOutputBudget.Project(states, 10);

        CollectionAssert.AreEqual(
            new[] { "sensor.a", "sensor.b", "sensor.c" },
            page.Items.Select(x => x.EntityId).ToArray());
    }
}
