using Microsoft.Extensions.DependencyInjection.Extensions;
using PuddingCode.Abstractions;
using PuddingCode.Runtime;
using PuddingRuntime.Services;
using PuddingRuntime.Services.Skills;
using PuddingRuntime.Services.SubAgents;
using PuddingRuntime.Services.TaskTools;
using PuddingRuntime.Services.TodoTools;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntime;

public static class ToolsModule
{
    internal static IEnumerable<ServiceDescriptor> TerminalPolicy =>
    [
        ServiceDescriptor.Singleton<DefaultTerminalCommandPolicy, DefaultTerminalCommandPolicy>(),
        ServiceDescriptor.Singleton<ITerminalCommandPolicy>(
            sp => sp.GetRequiredService<DefaultTerminalCommandPolicy>()),
        ServiceDescriptor.Singleton<PuddingCode.Abstractions.ITerminalCommandAdmission>(
            sp => sp.GetRequiredService<DefaultTerminalCommandPolicy>())
    ];

    public static IServiceCollection AddWorkflowTools(this IServiceCollection services)
    {
        services.AddPuddingAgentTool<SearchGrepTool>();

        // ── Smart 工作流工具（角色化子代理）──
        services.AddPuddingAgentTool<SmartExploreTool>();
        services.AddPuddingAgentTool<SmartResearchTool>();
        services.AddPuddingAgentTool<SmartPlanTool>();
        services.AddPuddingAgentTool<SmartReviewTool>();
        services.AddPuddingAgentTool<SmartDevelopTool>();
        services.AddPuddingAgentTool<SmartDeployTool>();
        services.AddPuddingAgentTool<SmartTestTool>();

        services.AddPuddingAgentTool<LlmResourcePoolTool>();
        services.AddPuddingAgentTool<ReadOfficeDocumentTool>();
        return services;
    }

    public static IServiceCollection AddTaskTools(this IServiceCollection services)
    {
        // ── TB-06：工作区任务四工具（task_list/task_get/task_claim/task_update）──
        services.AddPuddingAgentTool<TaskListTool>();
        services.AddPuddingAgentTool<TaskGetTool>();
        services.AddPuddingAgentTool<TaskCommentsTool>();
        services.AddPuddingAgentTool<TaskClaimTool>();
        services.AddPuddingAgentTool<TaskUpdateTool>();
        services.AddPuddingAgentTool<PublishArtifactTool>();
        services.AddPuddingAgentTool<GoalResumeTool>();

        // ── Todo 拆解三工具（todo_write/todo_read/todo_check，设计 2026-09-16 TD-1）──
        services.AddPuddingAgentTool<TodoWriteTool>();
        services.AddPuddingAgentTool<TodoReadTool>();
        services.AddPuddingAgentTool<TodoCheckTool>();

        services.AddPuddingTool<SubAgentTool>();
        return services;
    }

    public static IServiceCollection AddAgentTools(this IServiceCollection services)
    {
        services.AddSingleton<MemoryExplorerSubAgent>();
        services.AddPuddingTool<MemoryLibraryTool>();

        // ── 记忆增强 Tools（P0：save / manage / grep）──────────
        services.AddPuddingTool<SaveMemoryTool>();

        services.AddPuddingTool<ManageMemoryTool>();

        services.AddPuddingTool<GrepMemoryTool>();

        services.AddPuddingTool<QuerySessionsTool>();

        services.AddPuddingTool<QuerySessionLogsTool>();

        // ── 消息系统工具：Agent 可通过消息系统双向发送/拉取消息 ───────
        services.AddSingleton<SendMessageTool>(sp =>
            new SendMessageTool(sp.GetRequiredService<IServiceScopeFactory>()));
        services.AddPuddingAgentTool<SendMessageTool>();

        services.AddSingleton<ReceiveMessagesTool>(sp =>
            new ReceiveMessagesTool(sp.GetRequiredService<IServiceScopeFactory>()));
        services.AddPuddingAgentTool<ReceiveMessagesTool>();

        services.AddSingleton<ListAgentsTool>(sp =>
            new ListAgentsTool(sp.GetRequiredService<IServiceScopeFactory>()));
        services.AddPuddingAgentTool<ListAgentsTool>();
        services.AddPuddingAgentTool<ListFeishuRecipientsTool>();

        // ── 子代理管理工具（ADR-016 扩展）──────────────────────
        services.AddPuddingAgentTool<QuerySubAgentsTool>();

        // ── 主动心跳系统工具：sleep / goal_read / goal_update ────
        services.AddPuddingTool<AgentSleepTool>();

        services.AddPuddingTool<GoalReadTool>();

        services.AddPuddingTool<GoalUpdateTool>();

        // ── Agent 自我诊断工具：工具耗时统计 / 缓存健康检查 ──────────
        services.AddPuddingTool<AgentDiagnosticsTool>();

        // ── 会话上下文手动压缩工具：Agent 自主决定压缩时机 ──────────
        services.AddPuddingTool<SessionCompactTool>();

        // ── 潜意识管道触发工具：手动触发 Auto-Dream / 经验提取 / 技能改进 ──────────
        services.AddPuddingTool<SubconsciousTriggerTool>();
        return services;
    }

    public static IServiceCollection AddToolInvocation(this IServiceCollection services)
    {
        services.AddSingleton<IToolInvocationService, ToolInvocationService>();
        return services;
    }

    public static IServiceCollection AddFileMutations(this IServiceCollection services)
    {
        services.TryAddSingleton<PtcReadOnlyBridge>();
        services.AddSingleton<FileMutationQueue>();
        return services;
    }

    public static IServiceCollection AddFileChunks(this IServiceCollection services)
    {
        services.AddSingleton<FileChunkService>();
        return services;
    }

    public static IServiceCollection AddTerminalModule(this IServiceCollection services)
    {
        services.AddSingleton<SkillRuntime>();
        services.AddSingleton<ITerminalProcessManager, TerminalProcessManager>();
        // Product composition does not call AddPuddingRuntime. Goal checks and
        // terminal tools must resolve the same command admission policy instance.
        services.Add(TerminalPolicy);
        return services;
    }
}
