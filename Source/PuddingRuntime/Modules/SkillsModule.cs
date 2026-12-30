using Microsoft.Extensions.DependencyInjection.Extensions;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingRuntime.Services;
using PuddingRuntime.Services.Skills;
using PuddingRuntime.Services.Skills.Telemetry;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntime;

public static class SkillsModule
{
    internal static ServiceDescriptor AgentMemorySummaryContextBuilder =>
        ServiceDescriptor.Singleton<AgentMemorySummaryContextBuilder, AgentMemorySummaryContextBuilder>();

    internal static ServiceDescriptor SessionSummaryStore =>
        ServiceDescriptor.Singleton<SessionSummaryStore, SessionSummaryStore>();

    internal static ServiceDescriptor SkillFiles =>
        ServiceDescriptor.Singleton<AgentSkillFileService, AgentSkillFileService>();

    internal static IEnumerable<ServiceDescriptor> SkillEvolution =>
    [
        ServiceDescriptor.Singleton<ISkillEvolutionTrajectorySource, ConversationSkillEvolutionTrajectorySource>(),
        ServiceDescriptor.Singleton<IAgentSkillEvolutionStore, AgentSkillEvolutionStore>()
    ];

    public static IServiceCollection AddSkillRuntimeFiles(this IServiceCollection services)
    {
        services.AddSingleton<SandboxExecutor>();
        services.AddSingleton<AgentSkillPackageRegistry>();
        services.Add(SkillFiles);
        return services;
    }

    public static IServiceCollection AddSkillEvolution(this IServiceCollection services)
    {
        services.Add(SkillEvolution);
        return services;
    }

    public static IServiceCollection AddSkillTelemetry(this IServiceCollection services)
    {
        services.AddSingleton<SkillEnforcerService>();
        // RSI-G2：技能使用遥测落点。SkillEnforcerService 的第三个构造参数是
        // 「带默认值的可选参数」，注册本接口后 DI 即注入；不注册则保持 null（既有测试形状不变）。
        // 为什么无条件注册：遥测实现 fail-open（任何 IO/序列化故障只 LogWarning），
        // 且是打分器唯一事实输入 —— 缺它则「有用/从未命中/有负价值」三者不可区分。
        services.AddSingleton<ISkillUsageTelemetrySink>(sp => new JsonlSkillUsageTelemetrySink(
            sp.GetRequiredService<PuddingDataPaths>().SkillUsageTelemetryRoot,
            sp.GetRequiredService<ILogger<JsonlSkillUsageTelemetrySink>>()));
        services.Add(SessionSummaryStore);
        return services;
    }

    public static IServiceCollection AddSkillPackages(this IServiceCollection services)
    {
        services.Add(AgentMemorySummaryContextBuilder);
        services.AddSingleton<SkillPackageDownloadService>();
        services.AddPuddingAgentTool<HttpFetchSkill>();
        // TerminalSkill: registered via assembly scan (AddPuddingToolsFromAssembly) below
        return services;
    }
}
