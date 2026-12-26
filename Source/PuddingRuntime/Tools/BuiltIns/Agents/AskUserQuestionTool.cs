using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Tools;

namespace PuddingRuntime.Services.Tools;

[Tool("ask_user_question", "向用户提问",
    "需要用户选择或补充信息时，发送单选、多选或简答题。立即返回问题编号，用户回复会在后续回合送达，无需轮询或等待。",
    ToolCategory.Messaging, ToolPermissionLevel.Low, ParameterSchemaResource = "ask-user-question.schema.json",
    CatalogPath = "智能体/消息", ShortDescription = "向用户提问")]
public sealed class AskUserQuestionTool(IServiceScopeFactory scopes) : PuddingToolBase<AskUserQuestionArgs>
{
    protected override async Task<ToolExecutionResult> ExecuteCoreAsync(
        AskUserQuestionArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        var identity = context.ExecutionIdentity;
        var user = identity?.TaskBoardUserId ?? identity?.VerifiedWebUserId;
        if (string.IsNullOrWhiteSpace(user))
            return ToolExecutionResult.Fail("当前会话没有可接收问题的用户。请在用户会话中提问。");

        var origin = new QuestionOrigin(context.WorkspaceId, context.ConfigurationAgentInstanceId ?? context.AgentInstanceId,
            identity!.ConversationId, user, "api", context.ActiveTask?.TaskId);
        await using var scope = scopes.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IAgentUserQuestionDispatcher>();
        var result = await dispatcher.AskAsync(origin, args, ct);
        return ToolExecutionResult.Ok(JsonSerializer.Serialize(result, JsonSerializerOptions.Web));
    }
}
