using PuddingRuntime.Services.AgentLoop;
using PuddingRuntime.Services.Skills;

namespace PuddingRuntimeTests.Services.AgentLoop;

/// <summary>
/// ToolGuidanceHook 的契约：只追加文本、不改成功位与退出码、解析失败必静默。
/// <para>
/// 这个 Hook 会对**每一次** shell 调用执行，所以「不该提示时确实不提示」和
/// 「该提示时确实提示了」同等重要 —— 前者防止噪声，后者防止它是摆设。
/// </para>
/// </summary>
[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class ToolGuidanceHookTests
{
    private static AgentLoopContext Ctx() => new()
    {
        SessionId = "s",
        AgentInstanceId = "a",
        WorkspaceId = "w",
        AgentTemplateId = "t",
        UserMessage = "hi",
        MaxRounds = 10,
    };

    private static SkillResult Ok(string output, int exitCode = 0) => new()
    {
        Success = true,
        Output = output,
        ExitCode = exitCode,
    };

    [TestMethod]
    public async Task Cmd_unix_command_gets_note_appended()
    {
        var hook = new ToolGuidanceHook();
        var result = Ok("file1\r\nfile2");

        var transformed = await hook.OnToolResultTransformingAsync(
            Ctx(), 0, "shell",
            """{"command":"dir /b | tail -5","shell":"cmd"}""",
            result);

        StringAssert.Contains(transformed.Output, "NOTE:");
        StringAssert.Contains(transformed.Output, "tail");
        StringAssert.StartsWith(transformed.Output, "file1", "原有输出必须留在最前面");
    }

    [TestMethod]
    public async Task Success_and_exit_code_are_never_changed()
    {
        var hook = new ToolGuidanceHook();
        var result = Ok("out", exitCode: 3);

        var transformed = await hook.OnToolResultTransformingAsync(
            Ctx(), 0, "shell",
            """{"command":"findstr /c:\"静态上下文\" a.cs","shell":"cmd"}""",
            result);

        Assert.AreEqual(result.Success, transformed.Success, "引导层不得改成功位");
        Assert.AreEqual(result.ExitCode, transformed.ExitCode, "引导层不得改退出码");
        Assert.AreEqual(result.Error, transformed.Error);
        StringAssert.Contains(transformed.Output, "NOTE:", "该命中的规则仍要命中");
    }

    [TestMethod]
    public async Task Non_shell_tool_is_untouched()
    {
        var hook = new ToolGuidanceHook();
        var result = Ok("content");

        var transformed = await hook.OnToolResultTransformingAsync(
            Ctx(), 0, "file_read", """{"command":"dir | tail"}""", result);

        Assert.AreSame(result, transformed, "非 shell 工具应原样返回（短路，不解析参数）");
    }

    [TestMethod]
    public async Task Malformed_json_is_swallowed()
    {
        var hook = new ToolGuidanceHook();
        var result = Ok("content");

        var transformed = await hook.OnToolResultTransformingAsync(
            Ctx(), 0, "shell", "this-is-not-json", result);

        Assert.AreSame(result, transformed, "参数解析失败必须原样返回，不得抛进主执行链");
    }

    [TestMethod]
    public async Task Clean_command_produces_no_note()
    {
        var hook = new ToolGuidanceHook();
        var result = Ok("out");

        var transformed = await hook.OnToolResultTransformingAsync(
            Ctx(), 0, "shell", """{"command":"cd /d repo && dotnet build","shell":"cmd"}""", result);

        Assert.AreSame(result, transformed, "正常命令不得被加提示");
    }

    [TestMethod]
    public async Task Repeated_failures_get_a_loop_warning_on_the_third_failure()
    {
        var hook = new ToolGuidanceHook();
        var failed = new SkillResult { Success = false, Output = "", Error = "boom", ExitCode = 1 };
        const string args = """{"command":"dir","shell":"cmd"}""";

        var first = await hook.OnToolResultTransformingAsync(Ctx(), 0, "shell", args, failed);
        var second = await hook.OnToolResultTransformingAsync(Ctx(), 1, "shell", args, failed);
        var third = await hook.OnToolResultTransformingAsync(Ctx(), 2, "shell", args, failed);

        Assert.IsFalse(first.Output.Contains("连续失败"), "第 1 次失败不该被当成循环");
        Assert.IsFalse(second.Output.Contains("连续失败"), "第 2 次失败仍是巧合");
        StringAssert.Contains(third.Output, "连续失败 3 次", "第 3 次必须提示换方法");
        Assert.IsFalse(third.Success, "引导层不得把失败改成成功");
        Assert.AreEqual(1, third.ExitCode, "引导层不得改退出码");
    }

    [TestMethod]
    public async Task Success_resets_the_failure_counter()
    {
        var hook = new ToolGuidanceHook();
        var failed = new SkillResult { Success = false, Output = "", Error = "boom", ExitCode = 1 };
        const string args = """{"command":"dir","shell":"cmd"}""";

        await hook.OnToolResultTransformingAsync(Ctx(), 0, "shell", args, failed);
        await hook.OnToolResultTransformingAsync(Ctx(), 1, "shell", args, failed);
        await hook.OnToolResultTransformingAsync(Ctx(), 2, "shell", args, Ok("fine"));
        var afterReset = await hook.OnToolResultTransformingAsync(Ctx(), 3, "shell", args, failed);

        Assert.IsFalse(afterReset.Output.Contains("连续失败"), "成功后应重新从 1 计数");
    }

    [TestMethod]
    public async Task Terminal_and_shell_tools_share_the_same_default_dialect()
    {
        var hook = new ToolGuidanceHook();

        // 两个入口都未声明 shell：必须走同一个默认方言。
        // 历史上 terminal_* 恒为 cmd、shell 为 pwsh，分叉的后果是同一命令在一个
        // 工具里验证通过、搬到另一个就语法失败（用户 2026-11-22 要求二者一致）。
        var terminal = await hook.OnToolResultTransformingAsync(
            Ctx(), 0, "terminal_start", """{"command":"dir | tail -3"}""", Ok("o"));
        var shell = await hook.OnToolResultTransformingAsync(
            Ctx(), 0, "shell", """{"command":"dir | tail -3"}""", Ok("o"));
        Assert.AreEqual(
            shell.Output.Contains("NOTE:"),
            terminal.Output.Contains("NOTE:"),
            "两个入口的默认方言必须一致：同一命令应得到相同的方言判定");

        // 显式 shell=cmd 时 cmd 专属规则仍必须生效，
        // 证明「默认值一致」没有把规则本身关掉。
        var explicitCmd = await hook.OnToolResultTransformingAsync(
            Ctx(), 0, "terminal_start", """{"command":"dir | tail -3","shell":"cmd"}""", Ok("o"));
        StringAssert.Contains(explicitCmd.Output, "NOTE:");
    }
}
