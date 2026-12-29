using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Pudding.Ptc;

namespace Pudding.PtcTests;

[TestClass]
[TestCategory("Component.Pudding.Ptc")]
[TestCategory("Domain.Extensions")]
[DoNotParallelize]
public sealed class PtcProtocolTests
{
    [TestMethod]
    public void ComponentHasNoProjectOrPackageDependency()
    {
        // Coverlet instrumentation may add the .NET Standard framework facade.
        foreach (var dependency in typeof(PtcCatalog).Assembly.GetReferencedAssemblies())
            Assert.IsTrue(dependency.Name!.StartsWith("System.", StringComparison.Ordinal)
                || dependency.Name is "Microsoft.Win32.Primitives" or "netstandard", dependency.Name);
        Assert.IsFalse(AppDomain.CurrentDomain.GetAssemblies().Any(a =>
            a.GetName().Name is "Microsoft.CodeAnalysis" or "Microsoft.Build" or "PuddingRuntime" or "PuddingHost"));
    }

    [TestMethod]
    public void NativeArgumentsAreNestedInsideAClosedEnvelope()
    {
        var input = PtcType.Object(new("name", PtcType.Text), new("args", PtcType.JsonObject));
        var catalog = new PtcCatalog([new("call", input, PtcType.Text)]);
        StringAssert.Contains(catalog.Sdk, "args: Record<string, unknown>");
        Assert.IsTrue(input.Accepts(JsonSerializer.SerializeToElement(new { name = "test", args = new { ids = new[] { 2 } } })));
        Assert.IsFalse(input.Accepts(JsonSerializer.SerializeToElement(new { name = "test", args = "{}", session = "other" })));
        Assert.IsFalse(input.Accepts(JsonSerializer.SerializeToElement(new { name = "test", args = "wrong" })));
        Assert.IsFalse(input.Accepts(JsonSerializer.SerializeToElement(new { name = "test", args = new { }, session = "other" })));
        Assert.Throws<ArgumentException>(() => new PtcCatalog([new("call", PtcType.JsonObject, PtcType.Text)]));
    }

    [TestMethod]
    public void SdkMatchesFrozenStrictSchema()
    {
        var input = PtcType.Object(new PtcField("path", PtcType.Text), new PtcField("limit", PtcType.Integer, true));
        var output = PtcType.List(PtcType.Boolean);
        var source = new List<PtcBinding> { new("read", input, output) };
        var first = new PtcCatalog(source);
        source.Clear();
        Assert.AreEqual("read", first.Names.Single());
        StringAssert.Contains(first.Sdk, "read(args: { limit?: number; path: string }): Promise<boolean[]>");
        var reordered = PtcType.Object(new PtcField("limit", PtcType.Integer, true), new PtcField("path", PtcType.Text));
        Assert.AreEqual(first.Hash, new PtcCatalog([new("read", reordered, output)]).Hash);
        Assert.AreNotEqual(first.Hash, new PtcCatalog([new("read", input, PtcType.Text)]).Hash);
        foreach (var bad in new[] { "{}", "[]", "{\"path\":\"a\",\"path\":\"b\"}",
            "{\"path\":\"a\",\"limit\":9007199254740992}", "{\"path\":\"a\",\"LIMIT\":2}" })
            Assert.IsFalse(input.Accepts(JsonSerializer.Deserialize<JsonElement>(bad)));
        Assert.IsTrue(input.Accepts(JsonSerializer.SerializeToElement(new { path = "file" })));
        Assert.IsTrue(output.Accepts(JsonSerializer.SerializeToElement(new[] { true, false })));
    }

    [TestMethod]
    [DataRow("Run_Code")]
    [DataRow("then")]
    [DataRow("constructor")]
    [DataRow("__proto__")]
    [DataRow("x\\ny")]
    public void RejectsReservedNames(string name)
    {
        Assert.Throws<ArgumentException>(() => new PtcCatalog([new(name, PtcType.Object(), PtcType.Text)]));
    }

    [TestMethod]
    public async Task FrameLengthAndDuplicateKeysAreCheckedBeforeDispatch()
    {
        foreach (var n in new[] { -1, 0, int.MaxValue, PtcProtocol.MaxFrame + 1 })
        {
            byte[] length = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(length, n);
            await Assert.ThrowsAsync<InvalidDataException>(() => PtcProtocol.ReadAsync(new MemoryStream(length), default));
        }
        using var bad = new MemoryStream();
        byte[] bytes = Encoding.UTF8.GetBytes("{\"a\":1,\"a\":2}");
        bad.Write(BitConverter.GetBytes(bytes.Length));
        bad.Write(bytes);
        bad.Position = 0;
        await Assert.ThrowsAsync<JsonException>(() => PtcProtocol.ReadAsync(bad, default));
        using var good = new MemoryStream();
        await PtcProtocol.WriteAsync(good, new { name = "你好" }, default);
        good.Position = 0;
        Assert.AreEqual("你好", PtcProtocol.Text(await PtcProtocol.ReadAsync(good, default), "name"));
    }

    [TestMethod]
    public async Task ForgedFramesNeverDispatch()
    {
        foreach (object frame in new object[]
        {
            new { type = "call", seq = 2, name = "read", args = new { id = 4 } },
            new { type = "call", seq = 1, name = "read", args = new { id = 4 }, session = "other" },
            new { type = "result", seq = 1, ok = true },
            new { type = "finish", ok = 1 },
            new { type = "finish", ok = false },
            new { type = "finish", ok = true, fault = "Runtime" },
            new { type = "finish", ok = false, fault = "PRIVATE_ERROR" },
            new { type = "finish", ok = false, fault = "0" },
            new { type = "finish", ok = false, fault = "Runtime", message = "PRIVATE_ERROR" }
        })
        {
            using var f = new PtcFixture();
            f.Frame(frame);
            Assert.AreEqual(PtcStatus.ProtocolError, (await f.Run()).Status);
            Assert.IsEmpty(f.Accepted);
        }
    }

    [TestMethod]
    public async Task RefusesExpiredOrOversizedProgramBeforeLaunch()
    {
        using var f = new PtcFixture();
        var expired = PtcFixture.Program() with { Deadline = DateTimeOffset.UtcNow.AddSeconds(-1) };
        Assert.AreEqual(PtcStatus.Timeout, (await f.Runner.RunAsync(expired, f)).Status);
        Assert.AreEqual(PtcStatus.InvalidArguments, (await f.Run(new(ProgramBytes: 1))).Status);
        Assert.IsFalse(f.Stopped);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => f.Run(new(Parallelism: 0)));
    }

    [TestMethod]
    public async Task DispatchBudgetIsAtomic()
    {
        var budget = new PtcBudget(7);
        var attempts = await Task.WhenAll(Enumerable.Range(0, 60).Select(_ => Task.Run(budget.TrySpend)));
        Assert.AreEqual(7, attempts.Count(spent => spent));
        Assert.AreEqual(0, budget.Remaining);
    }

    [TestMethod]
    public async Task CumulativeValueLimitStopsBeforeSecondReply()
    {
        using var f = new PtcFixture();
        f.Call(1);
        f.Call(2);
        Assert.AreEqual(PtcStatus.OutputLimit, (await f.Run(new(TotalValueBytes: 1))).Status);
        Assert.AreEqual(1, await f.NextReply());
        Assert.IsFalse(f.Replies.Reader.TryPeek(out _));
    }
}
