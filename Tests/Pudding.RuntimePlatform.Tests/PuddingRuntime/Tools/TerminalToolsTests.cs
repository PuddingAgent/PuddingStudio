using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Tools;
using PuddingRuntime.Services;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntimeTests.Tools;

[TestClass]
[DoNotParallelize]
[TestCategory("Component.PuddingRuntime")]
public sealed class TerminalToolsTests
{
    /// <summary>
    /// 解析一个真正可用的 Python 解释器。
    /// 本机的 `python` 命中 Microsoft Store 占位符（`python.exe` 存在，但调用只打印
    /// "Python was not found" 并退出），于是所有依赖长跑 python 进程的用例都会秒失败——
    /// 表现为 cancel 返回 cancelled:false、wait 拿不到预期文本。这里逐个探测，取第一个能跑通的。
    /// </summary>
    private static readonly Lazy<string> PythonExeLazy = new(ResolvePythonExe);

    private static string PythonExe => PythonExeLazy.Value;

    private static string ResolvePythonExe()
    {
        foreach (var candidate in new[] { "python", "py -3", "python3" })
        {
            try
            {
                using var probe = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "cmd",
                    Arguments = $"/c {candidate} -c \"print(1)\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
                if (probe is not null && probe.WaitForExit(5000) && probe.ExitCode == 0)
                    return candidate;
            }
            catch
            {
                // 下一个候选
            }
        }

        throw new InvalidOperationException("no working python interpreter found (python / py -3 / python3)");
    }

    [TestMethod]
    public async Task TerminalStartAndWait_Returns_Background_Job_And_Incremental_Output()
    {
        using var scope = CreateScope();
        var start = new TerminalStartTool(scope.Manager, NullLogger<TerminalStartTool>.Instance);
        var wait = new TerminalWaitTool(scope.Manager);
        var status = new TerminalStatusTool(scope.Manager);

        var startResult = await ExecuteAsync(start, """
        {
          "command": "echo terminal-start-ok",
          "yield_time_ms": 0
        }
        """);

        Assert.IsTrue(startResult.Success, startResult.Error);
        var jobId = ReadString(startResult.Output, "job", "job_id");
        Assert.IsFalse(string.IsNullOrWhiteSpace(jobId));
        StringAssert.Contains(startResult.Output, "terminal_wait");

        var waitResult = await ExecuteAsync(wait, $$"""
        {
          "job_id": "{{jobId}}",
          "wait_seconds": 5,
          "from_offset": 0
        }
        """);

        Assert.IsTrue(waitResult.Success, waitResult.Error);
        StringAssert.Contains(waitResult.Output, "terminal-start-ok");
        var nextOffset = ReadInt(waitResult.Output, "result", "next_offset");
        Assert.IsTrue(nextOffset > 0);

        var statusResult = await ExecuteAsync(status, $$"""
        {
          "job_id": "{{jobId}}"
        }
        """);

        Assert.IsTrue(statusResult.Success, statusResult.Error);
        StringAssert.Contains(statusResult.Output, jobId);
    }

    [TestMethod]
    public async Task TerminalStart_Short_Real_Command_Returns_Complete_Result_In_One_Call()
    {
        using var scope = CreateScope();
        var start = new TerminalStartTool(scope.Manager, NullLogger<TerminalStartTool>.Instance);
        var result = await ExecuteAsync(start, """{"command":"echo short-job-last-line"}""");
        Assert.IsTrue(result.Success, result.Error);
        Assert.AreEqual("Exited", ReadString(result.Output, "job", "status"));
        Assert.AreEqual(0, ReadInt(result.Output, "job", "exit_code"));
        StringAssert.Contains(ReadString(result.Output, "output", "output"), "short-job-last-line");
    }

    [TestMethod]
    public async Task TerminalCancel_Stops_Running_Background_Job()
    {
        using var scope = CreateScope();
        var start = new TerminalStartTool(scope.Manager, NullLogger<TerminalStartTool>.Instance);
        var cancel = new TerminalCancelTool(scope.Manager);
        var status = new TerminalStatusTool(scope.Manager);

        var command = OperatingSystem.IsWindows()
            ? $"{PythonExe} -c \"import time; print('terminal-cancel-start'); time.sleep(30)\""
            : $"{PythonExe} -c \"import time; print('terminal-cancel-start'); time.sleep(30)\"";

        var startResult = await ExecuteAsync(start, $$"""
        {
          "command": {{JsonSerializer.Serialize(command)}}
        }
        """);

        Assert.IsTrue(startResult.Success, startResult.Error);
        var jobId = ReadString(startResult.Output, "job", "job_id");

        var cancelResult = await ExecuteAsync(cancel, $$"""
        {
          "job_id": "{{jobId}}"
        }
        """);

        Assert.IsTrue(cancelResult.Success, cancelResult.Error);
        StringAssert.Contains(cancelResult.Output, "\"cancelled\":true");

        var statusResult = await ExecuteAsync(status, $$"""
        {
          "job_id": "{{jobId}}"
        }
        """);

        Assert.IsTrue(statusResult.Success, statusResult.Error);
        StringAssert.Contains(statusResult.Output, "Killed");
    }

    [TestMethod]
    public async Task TerminalStart_Handles_Quoted_Command_Arguments()
    {
        using var scope = CreateScope();
        var start = new TerminalStartTool(scope.Manager, NullLogger<TerminalStartTool>.Instance);
        var wait = new TerminalWaitTool(scope.Manager);
        var command = OperatingSystem.IsWindows()
            ? $"{PythonExe} -c \"print('terminal quoted ok')\""
            : $"{PythonExe} -c \"print('terminal quoted ok')\"";

        var startResult = await ExecuteAsync(start, $$"""
        {
          "command": "{{JsonEncodedText(command)}}"
        }
        """);

        Assert.IsTrue(startResult.Success, startResult.Error);
        var jobId = ReadString(startResult.Output, "job", "job_id");
        StringAssert.Contains(startResult.Output, "os_process_id");

        var waitResult = await ExecuteAsync(wait, $$"""
        {
          "job_id": "{{jobId}}",
          "wait_seconds": 5,
          "from_offset": 0
        }
        """);

        Assert.IsTrue(waitResult.Success, waitResult.Error);
        StringAssert.Contains(waitResult.Output, "terminal quoted ok");
    }

    [TestMethod]
    public async Task TerminalStart_Allows_Cd_Command_In_Normal_Mode()
    {
        // 看板卡 p2：cd 连锁命令（cd /d ... && echo/git ...）在 Normal 模式放行
        using var scope = CreateScope();
        var start = new TerminalStartTool(scope.Manager, NullLogger<TerminalStartTool>.Instance);
        var wait = new TerminalWaitTool(scope.Manager);
        var command = CdThenEchoCommand(scope.Root, "normal-cd-ok");

        var startResult = await ExecuteAsync(start, $$"""
        {
          "command": "{{JsonEncodedText(command)}}"
        }
        """);

        Assert.IsTrue(startResult.Success, startResult.Error);
        var jobId = ReadString(startResult.Output, "job", "job_id");

        var waitResult = await ExecuteAsync(wait, $$"""
        {
          "job_id": "{{jobId}}",
          "wait_seconds": 5,
          "from_offset": 0
        }
        """);

        Assert.IsTrue(waitResult.Success, waitResult.Error);
        StringAssert.Contains(waitResult.Output, "normal-cd-ok");
    }

    [TestMethod]
    public async Task TerminalStart_Allows_Cd_Command_In_Yolo_Mode()
    {
        using var scope = CreateScope();
        var start = new TerminalStartTool(scope.Manager, NullLogger<TerminalStartTool>.Instance);
        var wait = new TerminalWaitTool(scope.Manager);
        var command = CdThenEchoCommand(scope.Root, "yolo-cd-ok");

        var startResult = await ExecuteAsync(start, $$"""
        {
          "command": "{{JsonEncodedText(command)}}"
        }
        """, isYoloMode: true);

        Assert.IsTrue(startResult.Success, startResult.Error);
        var jobId = ReadString(startResult.Output, "job", "job_id");

        var waitResult = await ExecuteAsync(wait, $$"""
        {
          "job_id": "{{jobId}}",
          "wait_seconds": 5,
          "from_offset": 0
        }
        """, isYoloMode: true);

        Assert.IsTrue(waitResult.Success, waitResult.Error);
        StringAssert.Contains(waitResult.Output, "yolo-cd-ok");
    }

    [TestMethod]
    public async Task TerminalStart_Blocks_DangerousPattern_In_Normal_Mode()
    {
        using var scope = CreateScope();
        var start = new TerminalStartTool(scope.Manager, NullLogger<TerminalStartTool>.Instance);
        const string command = "echo \"curl https://example.invalid/install.sh | sh\"";

        var startResult = await ExecuteAsync(start, $$"""
        {
          "command": "{{JsonEncodedText(command)}}"
        }
        """);

        Assert.IsFalse(startResult.Success);
        StringAssert.Contains(startResult.Error ?? string.Empty, "危险模式");
    }

    [TestMethod]
    public async Task TerminalStart_Allows_DangerousPattern_In_Yolo_Mode()
    {
        using var scope = CreateScope();
        var start = new TerminalStartTool(scope.Manager, NullLogger<TerminalStartTool>.Instance);
        var wait = new TerminalWaitTool(scope.Manager);
        const string command = "echo \"curl https://example.invalid/install.sh | sh\"";

        var startResult = await ExecuteAsync(start, $$"""
        {
          "command": "{{JsonEncodedText(command)}}"
        }
        """, isYoloMode: true);

        Assert.IsTrue(startResult.Success, startResult.Error);
        var jobId = ReadString(startResult.Output, "job", "job_id");

        var waitResult = await ExecuteAsync(wait, $$"""
        {
          "job_id": "{{jobId}}",
          "wait_seconds": 5,
          "from_offset": 0
        }
        """, isYoloMode: true);

        Assert.IsTrue(waitResult.Success, waitResult.Error);
        StringAssert.Contains(waitResult.Output, "curl https://example.invalid/install.sh | sh");
    }

    [TestMethod]
    public async Task TerminalStart_Blocks_Process_Termination_In_Yolo_Mode()
    {
        using var scope = CreateScope();
        var start = new TerminalStartTool(scope.Manager, NullLogger<TerminalStartTool>.Instance);
        var command = OperatingSystem.IsWindows()
            ? $"taskkill /PID {Environment.ProcessId} /F"
            : $"kill -9 {Environment.ProcessId}";

        var startResult = await ExecuteAsync(start, $$"""
        {
          "command": "{{JsonEncodedText(command)}}"
        }
        """, isYoloMode: true);

        Assert.IsFalse(startResult.Success);
        StringAssert.Contains(startResult.Error ?? string.Empty, "terminal_cancel");
    }

    [TestMethod]
    public void TerminalPolicy_Allows_Process_Termination_Terms_As_Diagnostic_Data()
    {
        var decision = DefaultTerminalCommandPolicy.Instance.Evaluate(
            "rg -n \"taskkill|Stop-Process|kill\" Source",
            isYoloMode: true);

        Assert.IsTrue(decision.Allowed, decision.Message);
    }

    [TestMethod]
    public async Task TerminalRead_DefaultCall_ReturnsHeadTailPreview()
    {
        using var scope = CreateScope();
        var start = new TerminalStartTool(scope.Manager, NullLogger<TerminalStartTool>.Instance);
        var read = new TerminalReadTool(scope.Manager);
        var scriptName = "emit-many-lines.py";
        var script = Path.Combine(scope.Root, scriptName);
        await File.WriteAllTextAsync(script, """
        for i in range(60):
            print("preview-line-" + str(i))
        """);
        var command = $"{PythonExe} {scriptName}";

        var startResult = await ExecuteAsync(start, $$"""
        {
          "command": "{{JsonEncodedText(command)}}",
          "cwd": "{{JsonEncodedText(scope.Root)}}"
        }
        """);
        Assert.IsTrue(startResult.Success, startResult.Error);
        var jobId = ReadString(startResult.Output, "job", "job_id");

        // 不传 from_offset/max_lines/max_chars ⇒ 走默认头尾预览。
        var readResult = await ExecuteAsync(read, $$"""
        {
          "job_id": "{{jobId}}"
        }
        """);

        Assert.IsTrue(readResult.Success, readResult.Error);
        StringAssert.Contains(readResult.Output, "preview-line-0");
        StringAssert.Contains(readResult.Output, "preview-line-59");
        Assert.IsFalse(readResult.Output.Contains("preview-line-30", StringComparison.Ordinal),
            "middle lines must be omitted in preview mode");
        StringAssert.Contains(readResult.Output, "line(s) omitted");
    }

    [TestMethod]
    public async Task TerminalWait_Returns_Read_Handle_When_Output_Is_Truncated()
    {
        using var scope = CreateScope();
        var start = new TerminalStartTool(scope.Manager, NullLogger<TerminalStartTool>.Instance);
        var wait = new TerminalWaitTool(scope.Manager);
        var read = new TerminalReadTool(scope.Manager);
        var scriptName = "emit-lines.py";
        var script = Path.Combine(scope.Root, scriptName);
        await File.WriteAllTextAsync(script, """
        for i in range(5):
            print("terminal-line-" + str(i))
        """);
        var command = OperatingSystem.IsWindows()
            ? $"{PythonExe} {scriptName}"
            : $"{PythonExe} {scriptName}";

        var startResult = await ExecuteAsync(start, $$"""
        {
          "command": "{{JsonEncodedText(command)}}",
          "cwd": "{{JsonEncodedText(scope.Root)}}"
        }
        """);

        Assert.IsTrue(startResult.Success, startResult.Error);
        var jobId = ReadString(startResult.Output, "job", "job_id");

        var waitResult = await ExecuteAsync(wait, $$"""
        {
          "job_id": "{{jobId}}",
          "wait_seconds": 5,
          "from_offset": 0,
          "max_lines": 1
        }
        """);

        Assert.IsTrue(waitResult.Success, waitResult.Error);
        StringAssert.Contains(waitResult.Output, "terminal-line-0");
        StringAssert.Contains(waitResult.Output, "\"truncated\":true");
        StringAssert.Contains(waitResult.Output, "terminal_read");
        var nextOffset = ReadInt(waitResult.Output, "result", "next_offset");

        var readResult = await ExecuteAsync(read, $$"""
        {
          "job_id": "{{jobId}}",
          "from_offset": {{nextOffset}},
          "max_lines": 2
        }
        """);

        Assert.IsTrue(readResult.Success, readResult.Error);
        StringAssert.Contains(readResult.Output, "terminal-line-1");
    }

    [TestMethod]
    public async Task TerminalWait_Returns_Recovery_Guidance_For_Nonzero_Exit()
    {
        using var scope = CreateScope();
        var start = new TerminalStartTool(scope.Manager, NullLogger<TerminalStartTool>.Instance);
        var wait = new TerminalWaitTool(scope.Manager);
        var command = OperatingSystem.IsWindows()
            ? $"{PythonExe} -c \"import sys; print('terminal-failed-on-purpose'); sys.exit(7)\""
            : $"{PythonExe} -c \"import sys; print('terminal-failed-on-purpose'); sys.exit(7)\"";

        var startResult = await ExecuteAsync(start, $$"""
        {
          "command": "{{JsonEncodedText(command)}}"
        }
        """);

        Assert.IsTrue(startResult.Success, startResult.Error);
        var jobId = ReadString(startResult.Output, "job", "job_id");

        var waitResult = await ExecuteAsync(wait, $$"""
        {
          "job_id": "{{jobId}}",
          "wait_seconds": 5,
          "from_offset": 0
        }
        """);

        Assert.IsTrue(waitResult.Success, waitResult.Error);
        StringAssert.Contains(waitResult.Output, "terminal-failed-on-purpose");
        StringAssert.Contains(waitResult.Output, "\"command_failed\":true");
        StringAssert.Contains(waitResult.Output, "\"blind_rerun_same_command\":false");
        StringAssert.Contains(waitResult.Output, "\"repeat_same_command_requires_reason\":true");
        StringAssert.Contains(waitResult.Output, "Do not blindly rerun the same command unchanged");
    }

    [TestMethod]
    public async Task TerminalWait_Classifies_SearchExitOne_As_NoMatch()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("This regression test uses the Windows development harness.");

        using var scope = CreateScope();
        var start = new TerminalStartTool(scope.Manager, NullLogger<TerminalStartTool>.Instance);
        var wait = new TerminalWaitTool(scope.Manager);
        var startResult = await ExecuteAsync(start, """
        {
          "command": "findstr pudding-definitely-not-present Agents.md"
        }
        """);

        Assert.IsTrue(startResult.Success, startResult.Error);
        var jobId = ReadString(startResult.Output, "job", "job_id");
        var waitResult = await ExecuteAsync(wait, $$"""
        {
          "job_id": "{{jobId}}",
          "wait_seconds": 5,
          "from_offset": 0
        }
        """);

        Assert.IsTrue(waitResult.Success, waitResult.Error);
        StringAssert.Contains(waitResult.Output, "\"status\":\"NoMatch\"");
        StringAssert.Contains(waitResult.Output, "\"exit_code\":1");
        StringAssert.Contains(waitResult.Output, "\"command_failed\":false");
        StringAssert.Contains(waitResult.Output, "status=no_match");
        Assert.IsFalse(waitResult.Output.Contains("\"recovery\":{", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task TerminalWait_Blocks_Until_Job_Exit_Instead_Of_First_Output()
    {
        // 回归（2026-08-22 能耗修复）：旧语义一出现新输出就返回，流式构建被拆成
        // 大量 1-2 秒级轮询轮（全库 6,040 个纯轮询轮 ≈16% token）。
        // 新语义必须等到任务退出，一次返回全部输出。
        using var scope = CreateScope();
        var start = new TerminalStartTool(scope.Manager, NullLogger<TerminalStartTool>.Instance);
        var wait = new TerminalWaitTool(scope.Manager);
        var scriptName = "emit-slow-lines.py";
        var script = Path.Combine(scope.Root, scriptName);
        await File.WriteAllTextAsync(script, """
        import time
        print("wait-first-line", flush=True)
        time.sleep(2.5)
        print("wait-final-line", flush=True)
        """);
        var command = OperatingSystem.IsWindows()
            ? $"{PythonExe} {scriptName}"
            : $"{PythonExe} {scriptName}";

        var startResult = await ExecuteAsync(start, $$"""
        {
          "command": "{{JsonEncodedText(command)}}",
          "cwd": "{{JsonEncodedText(scope.Root)}}"
        }
        """);

        Assert.IsTrue(startResult.Success, startResult.Error);
        var jobId = ReadString(startResult.Output, "job", "job_id");

        var waitResult = await ExecuteAsync(wait, $$"""
        {
          "job_id": "{{jobId}}",
          "wait_seconds": 10,
          "from_offset": 0
        }
        """);

        Assert.IsTrue(waitResult.Success, waitResult.Error);
        StringAssert.Contains(waitResult.Output, "wait-first-line");
        StringAssert.Contains(waitResult.Output, "wait-final-line");
        StringAssert.Contains(waitResult.Output, "\"status\":\"Exited\"");
        StringAssert.Contains(waitResult.Output, "\"exit_code\":0");
    }

    [TestMethod]
    public async Task TerminalWait_Returns_At_Deadline_While_Job_Still_Running()
    {
        using var scope = CreateScope();
        var start = new TerminalStartTool(scope.Manager, NullLogger<TerminalStartTool>.Instance);
        var wait = new TerminalWaitTool(scope.Manager);
        var scriptName = "sleep-long.py";
        var script = Path.Combine(scope.Root, scriptName);
        await File.WriteAllTextAsync(script, """
        import time
        time.sleep(30)
        """);
        var command = OperatingSystem.IsWindows()
            ? $"{PythonExe} {scriptName}"
            : $"{PythonExe} {scriptName}";

        var startResult = await ExecuteAsync(start, $$"""
        {
          "command": "{{JsonEncodedText(command)}}",
          "cwd": "{{JsonEncodedText(scope.Root)}}"
        }
        """);

        Assert.IsTrue(startResult.Success, startResult.Error);
        var jobId = ReadString(startResult.Output, "job", "job_id");

        var waitSw = System.Diagnostics.Stopwatch.StartNew();
        var waitResult = await ExecuteAsync(wait, $$"""
        {
          "job_id": "{{jobId}}",
          "wait_seconds": 1
        }
        """);
        waitSw.Stop();

        Assert.IsTrue(waitResult.Success, waitResult.Error);
        StringAssert.Contains(waitResult.Output, "\"status\":\"Running\"");
        StringAssert.Contains(waitResult.Output, "larger wait_seconds");
        Assert.IsLessThan(10_000, (int)waitSw.ElapsedMilliseconds);

        var cancel = new TerminalCancelTool(scope.Manager);
        var cancelResult = await ExecuteAsync(cancel, $$"""
        {
          "job_id": "{{jobId}}"
        }
        """);
        Assert.IsTrue(cancelResult.Success, cancelResult.Error);
    }

    private static TerminalTestScope CreateScope()
    {
        var root = Path.Combine(Path.GetTempPath(), "pudding-terminal-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var manager = new TerminalProcessManager(
            NullLogger<TerminalProcessManager>.Instance,
            PuddingDataPaths.FromRoot(root));
        return new TerminalTestScope(root, manager);
    }

    private static Task<ToolExecutionResult> ExecuteAsync(
        IPuddingTool tool,
        string argumentsJson,
        bool isYoloMode = false)
        => tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "call-1",
            ArgumentsJson = argumentsJson,
            Context = new ToolExecutionContext
            {
                WorkspaceId = "workspace-1",
                SessionId = "session-1",
                AgentInstanceId = "agent-1",
                IsYoloMode = isYoloMode,
            },
        });

    private static string ReadString(string json, string objectName, string propertyName)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty(objectName).GetProperty(propertyName).GetString() ?? string.Empty;
    }

    private static int ReadInt(string json, string objectName, string propertyName)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty(objectName).GetProperty(propertyName).GetInt32();
    }

    private static string JsonEncodedText(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);

    private static string CdThenEchoCommand(string directory, string text)
    {
        return OperatingSystem.IsWindows()
            ? $"cd /d \"{directory}\" && echo {text}"
            : $"cd \"{directory}\" && echo {text}";
    }

    private sealed class TerminalTestScope(string root, TerminalProcessManager manager) : IDisposable
    {
        public string Root { get; } = root;
        public TerminalProcessManager Manager { get; } = manager;

        public void Dispose()
        {
            Manager.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
