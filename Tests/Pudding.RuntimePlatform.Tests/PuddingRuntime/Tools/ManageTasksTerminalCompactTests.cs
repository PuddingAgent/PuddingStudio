using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Tasks;
using PuddingCode.Tools;
using PuddingRuntime.Services.TaskTools;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntimeTests.Tools;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class ManageTasksTerminalCompactTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);
    private static readonly PuddingDataPaths Paths = PuddingDataPaths.FromRoot(Path.GetTempPath());

    private static async Task<JsonElement> Run(IPuddingTool tool, string json)
    {
        var result = await tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "call", ArgumentsJson = json,
            Context = new ToolExecutionContext { WorkspaceId = "ws", SessionId = "s", AgentInstanceId = "agent" }
        });
        Assert.IsTrue(result.Success, result.Error);
        using var doc = JsonDocument.Parse(result.Output!);
        return doc.RootElement.Clone();
    }

    private static ManageTasksTool Board(TaskAdminListResult page)
    {
        var service = new Mock<IWorkspaceTaskAdminService>();
        service.Setup(x => x.ListTasksAsync(It.IsAny<TaskAdminListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(page);
        return new(service.Object, Options.Create(new WorkspaceTaskFeatureOptions { Enabled = true }),
            NullLogger<ManageTasksTool>.Instance, new TestTaskGrant());
    }

    private static TaskAdminListItem Card(int i) => new()
    {
        TaskId = $"{i:x32}", Title = $"Build worker {i}", Status = "Ready", Priority = "p1",
        BoardColumn = "Todo", Version = i + 1, UpdatedAtUtc = Now.AddMinutes(i),
        ExecutionWindow = "inherit", TaskType = "coding", AutoDispatchEnabled = true,
        RequiredCapabilityIds = ["cap-file-read", "cap-file-write", "cap-shell", "cap-search", "cap-git"],
        RequiredProviderId = "local-cli-provider", RequiredModelId = "coding-model"
    };

    // Same line and character caps as TerminalProcessManager.ReadOutput.
    private static ITerminalProcessManager Terminal(string[] lines, int exit = 0, string command = "dotnet build")
    {
        var process = new TerminalProcessInfo
        {
            ProcessId = "build", SessionId = "s", Command = command, StartedAt = Now,
            ExitCode = exit, Status = exit == 0 ? TerminalProcessStatus.Exited : TerminalProcessStatus.Failed
        };
        var manager = new Mock<ITerminalProcessManager>();
        manager.Setup(x => x.ListProcesses("s")).Returns([process]);
        manager.Setup(x => x.ReadOutputAsync("build", It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, int start, int? limit, int? chars, CancellationToken _) =>
            {
                var left = Math.Clamp(chars ?? 20000, 1, 200000);
                var slice = lines.Skip(start).Take(Math.Clamp(limit ?? 200, 1, 1000))
                    .TakeWhile(line => (left -= line.Length + Environment.NewLine.Length) >= 0).ToArray();
                var next = Math.Min(lines.Length, start + slice.Length);
                return Task.FromResult<TerminalOutputSnapshot?>(new()
                {
                    Process = process, Offset = start, NextOffset = next, TotalLines = lines.Length,
                    Lines = slice, Truncated = next < lines.Length
                });
            });
        return manager.Object;
    }

    [TestMethod]
    public async Task ManageTasks_CompactList_KeepsPagingHierarchyAndVersion()
    {
        var card = Card(1) with { IsContainer = true, ParentTaskId = "parent", ChildCount = 8, CompletedChildCount = 3,
            DueAtUtc = Now, PreferredAgentId = "a", ActiveAssignmentId = "assignment" };
        var tool = Board(new TaskAdminListResult { Total = 3, NextCursor = "cursor", Items = [card] });
        var page = await Run(tool, """{"action":"list","include_child_summary":true}""");
        Assert.AreEqual(3, page.GetProperty("total").GetInt32());
        Assert.AreEqual("cursor", page.GetProperty("next_cursor").GetString());
        var item = page.GetProperty("items")[0];
        Assert.IsFalse(item.TryGetProperty("required_capability_ids", out _));
        var verbose = (await Run(tool, """{"action":"list","verbose":true}""")).GetProperty("items")[0];
        Assert.HasCount(5, verbose.GetProperty("required_capability_ids").EnumerateArray().ToArray());
        Assert.AreEqual(verbose.GetProperty("updated_at_utc").GetDateTimeOffset(),
            item.GetProperty("updated_at_utc").GetDateTimeOffset());
        foreach (var field in new[] { "task_id", "title", "status", "priority", "board_column", "version",
            "preferred_agent_id", "active_assignment_id", "auto_dispatch_enabled", "due_at_utc", "parent_task_id",
            "is_container", "child_count", "completed_child_count" })
            Assert.AreEqual(verbose.GetProperty(field).GetRawText(), item.GetProperty(field).GetRawText(), field);
    }

    [TestMethod]
    public async Task TerminalWait_Tail_RecoversErrorsAndOriginalOffset()
    {
        var lines = Enumerable.Range(0, 1300).Select(i => $"line-{i}").ToArray();
        lines[0] = "error already seen";
        lines[853] = "file.cs: error CS1234";
        var manager = Terminal(lines, 1);
        var tool = new TerminalWaitTool(manager, Paths);
        var result = (await Run(tool, """{"job_id":"build","from_offset":2}""")).GetProperty("result");
        CollectionAssert.AreEqual(lines[^80..], result.GetProperty("output").GetString()!.Split('\n'));
        Assert.AreEqual("file.cs: error CS1234", result.GetProperty("error_summary")[0].GetString());
        Assert.AreEqual(Path.Combine(Paths.TerminalLogsRoot, "build.log"), result.GetProperty("log_path").GetString());
        Assert.AreEqual(1220, result.GetProperty("offset").GetInt32());
        Assert.AreEqual(1300, result.GetProperty("next_offset").GetInt32());
        Assert.IsTrue(result.GetProperty("truncated").GetBoolean());
        Assert.IsTrue(result.GetProperty("command_failed").GetBoolean());
        Assert.IsFalse(result.TryGetProperty("lines", out _));
        var args = result.GetProperty("handle").GetProperty("read_args");
        Assert.AreEqual(2, args.GetProperty("from_offset").GetInt32());
        var read = (await Run(new TerminalReadTool(manager), args.GetRawText())).GetProperty("result");
        Assert.AreEqual("line-2", read.GetProperty("lines")[0].GetString());
        var full = (await Run(tool, """{"job_id":"build","full":true,"from_offset":2}""")).GetProperty("result");
        Assert.IsFalse(full.GetProperty("truncated").GetBoolean());
        Assert.AreEqual(string.Join(Environment.NewLine, lines[2..]), full.GetProperty("output").GetString());
    }

    [TestMethod]
    public async Task TerminalWait_SearchDiagnosticBeforeTail_IsStillFailure()
    {
        string[] lines = ["file: No such file or directory", .. Enumerable.Repeat("context", 81)];
        var tool = new TerminalWaitTool(Terminal(lines, 1, "rg missing file"), Paths);
        var result = (await Run(tool, """{"job_id":"build"}""")).GetProperty("result");
        Assert.AreEqual("Failed", result.GetProperty("job").GetProperty("status").GetString());
        Assert.IsTrue(result.GetProperty("command_failed").GetBoolean());
        Assert.AreEqual(lines[0], result.GetProperty("error_summary")[0].GetString());
    }

    [TestMethod]
    public async Task DefaultOutputs_P95_Bytes()
    {
        var lists = new List<int>();
        var waits = new List<int>();
        for (int i = 1; i <= 40; i++)
        {
            var page = new TaskAdminListResult
            {
                Items = Enumerable.Range(1, 10 + i).Select(Card).ToArray(),
                Total = 100, NextCursor = $"{i}|{i:x32}"
            };
            var lines = Enumerable.Range(1, 200 + 10 * i)
                .Select(n => $"  Project{n} -> bin/Debug/net10.0/Project{n}.dll").ToArray();
            lines[5] = "Program.cs(7): error CS1002: ; expected";
            var list = await Run(Board(page), """{"action":"list"}""");
            var wait = await Run(new TerminalWaitTool(Terminal(lines), Paths), """{"job_id":"build"}""");
            lists.Add(Encoding.UTF8.GetByteCount(list.GetRawText()));
            waits.Add(Encoding.UTF8.GetByteCount(wait.GetRawText()));
        }
        var listP95 = lists.Order().ElementAt(37);
        var waitP95 = waits.Order().ElementAt(37);
        Console.WriteLine($"UTF8 P95 n=40 list={listP95} wait={waitP95}");
        // Same fixture on ca3bdbc, UTF-8 bytes, nearest rank 38/40.
        Assert.IsLessThanOrEqualTo(24730, listP95 * 2, $"list={listP95}");
        Assert.IsLessThanOrEqualTo(9621, waitP95 * 2, $"wait={waitP95}");
    }
}
