using PuddingCode.Models;
using PuddingCode.Tools;

namespace PuddingRuntime.Services.Tools;

/// <summary>Tool adapter over the independently tested Windows input component.</summary>
[Tool(id: "computer_input", name: "Computer input",
    description: "Windows GUI. Start a NEW system calculator or character map with action=launch and app=calculator or character_map, no arguments. Use the returned handle; never launch twice if started. Use window to check focus and textBlockReason; if direct text is unavailable, use the application's selection UI. windows accepts window_title to filter. Focus and observe before input. Click with observation_id + target_id or image_x/image_y from that exact image. Key and type require native focus; type defaults to Unicode. Dispatched is unverified: observe before continuing. Also supports resolve, mouse_move, clipboard_text/files/read.",
    category: ToolCategory.Execute, permission: ToolPermissionLevel.Medium, SortOrder = 61,
    CatalogPath = "桌面控制/键鼠与屏幕", ShortDescription = "键鼠操作、游戏按键与长按")]
public sealed class ComputerInputTool(IComputerInput? input = null) : PuddingToolBase<ComputerInputArgs>
{
    protected override Task<ToolExecutionResult> ExecuteCoreAsync(
        ComputerInputArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        if (input is null)
            return Task.FromResult(ToolExecutionResult.Fail("Computer input requires Windows.", status: "blocked"));

        var result = input.Execute(args, new(context.WorkspaceId, context.SessionId, context.AgentInstanceId), ct);
        return Task.FromResult(new ToolExecutionResult
        {
            Success = result.Success,
            Output = result.Output,
            Error = result.Error,
            ExitCode = result.ExitCode,
            Status = result.Status
        });
    }
}
