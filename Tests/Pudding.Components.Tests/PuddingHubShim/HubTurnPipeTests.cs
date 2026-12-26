using System.Diagnostics;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PuddingAgentHub.Contracts;
using PuddingHubShim;

namespace PuddingHubShimTests;

[TestClass]
[TestCategory("Component.PuddingHubShim")]
[TestCategory("Domain.Governance")]
public sealed class HubTurnPipeTests
{
    [TestMethod]
    public async Task McpWorkerUsesBoundEndpointAndCannotUseItAfterCancellation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var turn = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        int allowed = -1;
        await using var pipe = new HubTurnPipe((name, args, ct) =>
            name == "hub_list_peers" ? Task.FromResult(JsonSerializer.SerializeToElement(new[] { "测试" }))
            : name == "hub_send_message" && args.TryGetProperty("to", out var to) && to.GetString() == "budget"
                ? throw new HubException(HubError.MessageBudgetExceeded) { RemainingMessageBudget = 0, RemainingHopBudget = 2 }
            : throw new HubException(HubError.Forbidden), pid => pid == Volatile.Read(ref allowed), turn.Token);
        var start = new ProcessStartInfo("node") { RedirectStandardInput = true, RedirectStandardOutput = true,
            UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardInputEncoding = new System.Text.UTF8Encoding(false) };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "PuddingHubShim", "pudding-hub.mjs"));
        start.ArgumentList.Add("mcp");
        start.ArgumentList.Add(pipe.Name);
        using var worker = Process.Start(start)!;
        Volatile.Write(ref allowed, worker.Id);
        try
        {
            async Task<JsonElement> Call(string method, object parameters)
            {
                await worker.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 7, method, @params = parameters }));
                return JsonSerializer.Deserialize<JsonElement>((await worker.StandardOutput.ReadLineAsync(timeout.Token))!).GetProperty("result");
            }
            var tools = (await Call("tools/list", new { })).GetProperty("tools");
            Assert.AreEqual(13, tools.GetArrayLength());
            foreach (var (name, readOnly) in new[] { ("hub_peek_peer", true), ("hub_steer_peer", false) })
            {
                var tool = tools.EnumerateArray().Single(t => t.GetProperty("name").GetString() == name);
                Assert.AreEqual(readOnly, tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
                Assert.Contains("peer_id", tool.GetProperty("inputSchema").GetProperty("required").ToString());
            }
            Assert.IsTrue(tools.EnumerateArray().Any(t => t.GetProperty("name").GetString() == "hub_set_wait"));
            Assert.IsTrue(tools.EnumerateArray().Any(t => t.GetProperty("name").GetString() == "ask_user_question"));
            var list = await Call("tools/call", new { name = "hub_list_peers", arguments = new { } });
            var peers = JsonSerializer.Deserialize<string[]>(list.GetProperty("content")[0].GetProperty("text").GetString()!);
            Assert.AreEqual("测试", peers![0]);
            var denied = await Call("tools/call", new { name = "hub_send_message", arguments = new { to = "other" } });
            Assert.AreEqual("Forbidden", denied.GetProperty("content")[0].GetProperty("text").GetString());
            var budgetDenied = await Call("tools/call", new { name = "hub_send_message", arguments = new { to = "budget" } });
            var budgetText = budgetDenied.GetProperty("content")[0].GetProperty("text").GetString()!;
            StringAssert.StartsWith(budgetText, "MessageBudgetExceeded");
            StringAssert.Contains(budgetText, "remainingMessageBudget=0");
            StringAssert.Contains(budgetText, "remainingHopBudget=2");
            await turn.CancelAsync();
            var closed = await Call("tools/call", new { name = "hub_list_peers", arguments = new { } });
            Assert.IsTrue(closed.GetProperty("isError").GetBoolean());
            Assert.AreEqual("TurnClosed", closed.GetProperty("content")[0].GetProperty("text").GetString());
        }
        finally { worker.StandardInput.Close(); if (!worker.HasExited) worker.Kill(true); }
    }
}
