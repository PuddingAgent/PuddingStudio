using Microsoft.AspNetCore.Http;
using PuddingCode.Storage;
using PuddingHost.Storage;
using PuddingPlatform.Data;
using PuddingPlatform.Services;
using PuddingPlatform.Services.AgentPool;
using PuddingPlatform.Services.StorageManagement;

namespace PuddingPlatform;

public static class StorageModule
{
    public static IServiceCollection AddStorageModule(this IServiceCollection services)
    {
        // 持久子代理池存储层（S2）：无状态，且唯一调用方是 Singleton 的池，故注册为 Singleton。
        // 刻意不是 Scoped —— Scoped 服务被 Singleton 捕获会变成「永远用同一个实例」，
        // 而这里的实例本身不持有 DbContext（每次方法调用从工厂新建并释放），没有捕获问题。
        services.AddSingleton<IAgentPoolEntryStore, AgentPoolEntryStore>();

        // Core-owned database/index analysis and explicit previewed cleanup API.
        services.AddSingleton<StorageMaintenanceService>();
        services.AddSingleton<IStorageMaintenanceService>(sp =>
            sp.GetRequiredService<StorageMaintenanceService>());

        // ── ADR-076 存储管理：语义目录 / 快照采样 / 单 writer 协调器 / 策略 ──
        // StorageMaintenanceCoordinator 是唯一在线维护写 hosted service：
        // 自动保留调度（RetentionPruningService）、Web 人工清理与旧 /databases 端点
        // 的全部删除都经它串行执行；StorageInventorySampler 是只读 reader 不占 writer。
        services.AddSingleton<StorageRetentionPolicyService>();
        services.AddSingleton<StorageInventorySnapshotStore>();
        // 「按数据类占用」：**显式动作**（用户点按钮）时的一次只读测量。
        // 不放进 overview/采样器热路径的原因见 DatabaseSpaceProbe 的文档：dbstat 要遍历 B 树页。
        services.AddSingleton<DatabaseSpaceProbe>();
        // 无 dbstat 时的兜底数据源（精确行数 × 抽样平均行长）。
        services.AddSingleton<DatabaseTableEstimator>();
        services.AddSingleton<StorageDatabaseSpaceService>();
        // StorageInventorySampler 既作为 hosted service 运行，也被 StorageAdminController 直接注入具体类型；
        // 必须先以具体类型注册单例，再由该单例派生 IHostedService —— .NET 的 AddHostedService<T>()
        // 只注册 IHostedService 服务类型，不注册具体类型 T（只写它会让控制器激活时报
        // "Unable to resolve service for type ..."，端点全 500）。
        services.AddSingleton<StorageInventorySampler>();
        services.AddHostedService(sp => sp.GetRequiredService<StorageInventorySampler>());
        services.AddSingleton<StorageMaintenanceJobStore>();
        services.AddSingleton<StorageCleanupExecutor>();
        // 自动清理试运行：只算候选/数行/写日志，不持有作业存储（“不建作业”由构造保证）
        services.AddSingleton<StorageAutomaticCleanupDryRun>();
        // 由 RetentionPruningService 统一调度，协调器只负责消费队列。
        services.AddSingleton<StorageAutomaticCleanupOptions>();
        services.AddSingleton<StorageAutomaticCleanupLoop>();
        services.AddSingleton<StorageMaintenanceCoordinator>();
        services.AddHostedService(sp => sp.GetRequiredService<StorageMaintenanceCoordinator>());
        services.AddSingleton<IStorageDerivedTargetHandler, CodeIndexScopeCleanupHandler>();
        services.AddSingleton<IStorageDerivedTargetHandler, RedundantIndexCleanupHandler>();
        foreach (var history in HistoryCleanupHandler.Targets)
            services.AddSingleton<IStorageDerivedTargetHandler>(sp =>
                new HistoryCleanupHandler(sp.GetRequiredService<PuddingCode.Configuration.PuddingDataPaths>(), history));

        // ── platform.db 自动保留调度（ADR-076：调度壳，写全部经协调器）────
        // 策略来自 <DataRoot>/config/system.json storageManagement 段；
        // 证据流表（conversation_events）DELETE 前先归档到 WORM jsonl。
        services.AddSingleton<RetentionArchiveWriter>();
        services.AddHostedService<RetentionPruningService>();
        return services;
    }

    public static IServiceCollection AddMemoryAndSession(this IServiceCollection services, string memoryConnStr)
    {
        services.AddMemoryDatabases(memoryConnStr);

        // ── Session（用于 Auth API 的轻量登录态）──────────────
        services.AddDistributedMemoryCache();
        services.AddSession(options =>
        {
            // 与登录态 JWT 的有效期口径一致（7 天）：Session 只是 JWT 缺失时的兼容回退，
            // 不应比 JWT 更早失效而让"刚登录就被踢回登录页"。
            options.IdleTimeout = TimeSpan.FromDays(7);
            options.Cookie.HttpOnly = true;
            options.Cookie.IsEssential = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        });
        return services;
    }
}
