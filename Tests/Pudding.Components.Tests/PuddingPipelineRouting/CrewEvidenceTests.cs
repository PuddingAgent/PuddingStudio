using PuddingPipelineRouting;

namespace PuddingPipelineRoutingTests;

[TestClass, TestCategory("Component.PuddingPipelineRouting"), TestCategory("Domain.Governance")]
public sealed class CrewEvidenceTests
{
    [TestMethod]
    public void VerdictBindsEachCriterionAndEvidenceToIndependentReceiver()
    {
        var packet = new CrewEvidence("writer", "sha", "bundle", ["a", "b"]);
        const string ok = """{"commit":"sha","bundle":"bundle","approved":true,"supported":["a","b"]}""";
        Assert.IsTrue(packet.Accept("reviewer", ok));
        Assert.IsFalse(packet.Accept("writer", ok));
        Assert.IsFalse(packet.Accept("reviewer", "通过"));
        foreach (var bad in new[] { ok.Replace("sha", "old"), ok.Replace("bundle\"", "wrong\""),
            ok.Replace("true", "false"), ok.Replace("\"a\"", "\"b\""), ok.Replace(",\"b\"", "") })
            Assert.IsFalse(packet.Accept("reviewer", bad));
    }

    [TestMethod]
    public async Task MergeIsSerialAndReleasesAfterFailure()
    {
        var active = 0;
        var processed = 0;
        async Task Work(CancellationToken ct)
        {
            Assert.AreEqual(1, Interlocked.Increment(ref active));
            await Task.Yield();
            Interlocked.Decrement(ref active);
            Interlocked.Increment(ref processed);
        }
        var queue = new SerialMergeQueue();
        await Assert.ThrowsExactlyAsync<IOException>(() =>
            queue.RunAsync(_ => throw new IOException(), default));
        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => queue.RunAsync(Work, default)));
        Assert.AreEqual(12, processed);
    }
}
