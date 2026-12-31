#:property PublishAot=false
#:property JsonSerializerIsReflectionEnabledByDefault=true
#:project ../Source/PuddingCore/PuddingCore.csproj
// Offline, isolated measurement of the tool catalog cost inside MeasureLlmRequest.
// Run this identical file in both trees. Report allocation deltas, not private working set.
using PuddingCode.Models;
using PuddingCode.Platform;
using System.Diagnostics;
using System.Globalization;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var definitions = Enumerable.Range(0, 104).Select(i => new LlmToolDefinition
{
    Name = $"tool_{i}",
    Description = string.Concat(Enumerable.Repeat($"tool {i:D3} accepts a text query. ", 48)),
    Parameters = new ToolParameterSchema([new("query", "string", "search terms")], ["query"])
}).ToList();
var store = new ContextUsageSnapshotStore();
var history = Enumerable.Range(0, 239).Select(i => new ChatMessage(
    i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
    $"message {i} " + string.Concat(Enumerable.Repeat("the quick brown fox jumps over the lazy dog. ", 90)))).ToList();
// Use the same probe on the pre-change commit where dispatch used ToList().
var factory = typeof(ContextUsageSnapshotStore).GetMethod("CreateTurnToolList");
List<LlmToolDefinition> NewTurn() =>
    (List<LlmToolDefinition>?)factory?.Invoke(null, [definitions]) ?? definitions.ToList();

var warm = NewTurn();
for (var i = 0; i < 3; i++)
    store.MeasureLlmRequest("offline", history, warm, "model", "openai");

var tools = NewTurn();
var times = new List<double>();
var allocated = GC.GetTotalAllocatedBytes(true);
for (int i = 0; i < 20; i++)
{
    var start = Stopwatch.GetTimestamp();
    var usage = store.MeasureLlmRequest("offline", history, tools, "model", "openai");
    times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    if (i == 19)
        Console.WriteLine($"tokens={usage.RawEstimatedTokens} toolBytes={usage.ToolDefinitionUtf8Bytes} hash={usage.ToolDefinitionHash}");
}
var delta = GC.GetTotalAllocatedBytes(true) - allocated;
times.Sort();
Console.WriteLine($"20 calls; allocated={delta} bytes; median={(times[9]+times[10])/2:F2} ms; P95={times[18]:F2} ms");
