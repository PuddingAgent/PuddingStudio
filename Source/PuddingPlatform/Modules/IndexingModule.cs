using PuddingAgent.Services;
using PuddingCode.Configuration;
using PuddingFullTextIndex;
using PuddingFullTextIndex.Contracts;
using PuddingFullTextIndex.Infrastructure.Maintenance;
using PuddingFullTextIndex.Infrastructure.Search;
using PuddingFullTextIndex.Infrastructure.Supply;
using PuddingHost.Hosting;

namespace PuddingPlatform;

public static class IndexingModule
{
    public static IServiceCollection AddFullTextSearch(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(sp => new FullTextIndexOptions
        {
            IndexRootDirectory = Path.Combine(sp.GetRequiredService<PuddingDataPaths>().DataRoot, "fulltext-index"),
        });
        // U4-7：全文索引「供给参数」从 **Data 目录的 system.json** 的 FullTextIndex 节绑定。
        // 这里必须用 configuration，而不是 bootstrapConfiguration —— 后者只含 appsettings/环境变量；
        // system.json 是在 PuddingApplicationHost.CreateBuilder 里加到 configuration 的。
        services.Configure<FullTextIndexSupplyOptions>(
            configuration.GetSection(FullTextIndexSupplyOptions.SectionName));
        services.AddSingleton<IFullTextSearchEngine, LuceneSearchEngine>();
        // A23 S5（2026-10-08）：把**同一个** LuceneSearchEngine 实例再暴露为「索引新鲜度只读探针」，
        // 供 search_grep 的 backend=index 上报「这次查询读的索引有多旧 / 新鲜度能否核实」——
        // 否则索引缺失或构建时刻读不出时，0 命中会被读成「语料里没有」（假否定，ADR-089 §8）。
        // 必须是**查询侧同一实例**（否则会读到别的索引根/缓存），故「解析既有注册再转型」而不是再 new 一个。
        // 转型 fail-closed：实现若摘掉该接口，在**解析时**就抛错，而不是让新鲜度静默变 null（功能静默不生效）。
        services.AddSingleton<IFullTextIndexFreshnessProbe>(sp =>
        {
            if (sp.GetRequiredService<IFullTextSearchEngine>() is not IFullTextIndexFreshnessProbe probe)
                throw new InvalidOperationException(
                    "A23 S5：IFullTextSearchEngine 的实现必须同时实现 IFullTextIndexFreshnessProbe，"
                    + "否则 search_grep 的 backend=index 无法上报索引新鲜度（查询本身仍可用，但会失去假否定防护）。");
            return probe;
        });
        return services;
    }

    public static IServiceCollection AddIndexSupplyAccessor(this IServiceCollection services)
    {
        // S-A（2026-10-01）：把上面那个**惰性工厂**升格为「宿主共享的惰性单例访问器」。
        // 为什么必须升格：组合实例此前只在 IndexPrebuildService.PrebuildAsync 里**局部构造**，
        // 其他消费方（状态只读出口 / 后续面板）拿不到它 ⇒ job 台账永远为空。
        // 注意保留 R4 的两条：工厂仍然是惰性的（组合只在真正进入供给路径时才造），
        // 且访问器的 Current **不触发构造** —— 默认关闭时仍然一次都不构造。
        services.AddSingleton<IFullTextIndexSupplyAccessor, FullTextIndexSupplyAccessor>();
        return services;
    }

    public static IServiceCollection AddIndexMaintenance(this IServiceCollection services, IConfiguration configuration)
    {
        // ── S3d（2026-10-28）：全文索引**局部增量维护**接线 ───────────────────
        // 为什么必须接：此前 Maintenance.Enabled 没有任何消费者 —— LuceneFullTextIndexMaintenance
        // 只被组件测试 new 过，宿主即使把配置打开也不会起 watcher，索引因此永久冻结
        // （实测：新建文件后 20 s 内观察不到任何一次索引提交，三态验收报 INCONCLUSIVE）。
        // 保留「默认关闭即零副作用」：下面全部是惰性工厂，Enabled=false 时 StartAsync 直接返回，
        // 不解析 scope、不探目录、不建 watcher、不起线程。
        services.AddSingleton(_ =>
            configuration
                .GetSection(FullTextIndexSupplyOptions.SectionName + ":Maintenance")
                .Get<MaintenanceOptions>() ?? new MaintenanceOptions());
        services.AddSingleton<IResourcePressureProbe, SystemCpuResourcePressureProbe>();
        services.AddSingleton<IScopeReaderInvalidation>(sp =>
            new SearchEngineScopeReaderInvalidation(ResolveLuceneSearchEngine(sp)));
        services.AddSingleton<IFullTextSupplyLease>(sp =>
            new FileSupplyLease(sp.GetRequiredService<FullTextIndexOptions>()));
        services.AddSingleton<IFullTextIndexMaintenanceEngine>(sp =>
        {
            var maintenanceOptions = sp.GetRequiredService<MaintenanceOptions>();
            return new LuceneFullTextIndexMaintenanceEngine(
                ResolveLuceneSearchEngine(sp),
                sp.GetRequiredService<FullTextIndexOptions>(),
                sp.GetRequiredService<IFullTextSupplyLease>(),
                maintenanceOptions.LeaseWaitUpperBound,
                sp.GetRequiredService<IScopeReaderInvalidation>());
        });
        services.AddSingleton<IFullTextIndexMaintenance>(sp =>
            new LuceneFullTextIndexMaintenance(
                sp.GetRequiredService<FullTextIndexOptions>(),
                sp.GetRequiredService<MaintenanceOptions>(),
                sp.GetRequiredService<IFullTextIndexMaintenanceEngine>(),
                sp.GetRequiredService<IResourcePressureProbe>(),
                TimeProvider.System));
        return services;
    }

    /// <summary>
    /// S3d：局部维护必须与**查询侧共用同一个** <see cref="LuceneSearchEngine"/> 实例。
    /// <para>
    /// 用错实例的后果是静默的：提交成功后失效的是另一个实例的 reader 缓存，查询侧会继续返回旧文档，
    /// 表现为「索引说更新了、搜索却搜不到」。因此这里 fail-closed —— 实现换掉就当场抛错，
    /// 而不是让维护链在后台降级成一个不起作用的东西。
    /// </para>
    /// </summary>
    private static LuceneSearchEngine ResolveLuceneSearchEngine(IServiceProvider sp)
    {
        if (sp.GetRequiredService<IFullTextSearchEngine>() is LuceneSearchEngine engine)
            return engine;

        throw new InvalidOperationException(
            "S3d：IFullTextSearchEngine 的实现必须是 LuceneSearchEngine；"
            + "局部维护要复用它的 scope gate 与 reader 缓存失效接缝，否则提交后查询侧仍读到旧索引。");
    }

    public static IServiceCollection AddIndexStatus(this IServiceCollection services)
    {
        // S-A（2026-10-01）：全文索引**状态只读出口**的数据来源（IndexAdminController 注入它）。
        // 只读 Current（不构造组合）、只用读类文件 API（零副作用）；依赖全部已在上面注册：
        // IConfiguration / IOptionsMonitor<FullTextIndexSupplyOptions> / FullTextIndexOptions /
        // IFullTextSearchEngine / IFullTextIndexSupplyAccessor。
        services.AddSingleton<FullTextIndexStatusProbe>();
        // S-A2（2026-10-01）：符号 / 代码索引块的只读探针。依赖全部已在上面注册：
        // ICodeIndexMaintenance / ICodeIndexScopeRegistry / ICodeProjectRegistry（AddPuddingCodeIntelligence）
        // 与 PuddingDataPaths（PuddingApplicationHost 注册的实例）。只调用查询型 API，不打开写事务。
        services.AddSingleton<CodeIndexStatusProbe>();
        return services;
    }
}
