using Microsoft.Extensions.DependencyInjection.Extensions;
using PuddingCode.Configuration;
using PuddingCodeIndex.Contracts;
using PuddingCodeIndex.Services.CodeIndex;
using PuddingCodeIndex.Storage;

namespace PuddingRuntime;

public static class CodeIndexModule
{
    public static IServiceCollection AddHostCodeIndexStore(this IServiceCollection services, PuddingDataPaths dataPaths)
    {
        // ── 代码智能索引与查询服务 ─────────────────────────
        // ICodeIndexStore must be registered before AddPuddingCodeIntelligence,
        // so the composition root owns the DB path decision.
        services.TryAddSingleton<ICodeIndexStore>(_ => OpenIndexStore(dataPaths));

        // D4（2026-10-02）**接入**：产品宿主把代码索引的变更施用链路切到新的「源维护协调器」
        // （完整清单校准 → 真实变更集 → 更新计划 → 语言批量接缝 → 稳定读指纹 → 原子替换 → 账本提交）。
        // 它取代了旧的逐文件路径与「一个文件不认就重跑整个 scope」的升级策略；提示驱动的轮次只做
        // 按路径观测、周期性校准走完整扫描、单路径失败按退避重试、删除只由完整扫描确认。
        // 必须注册在 AddPuddingCodeIntelligence 之前（组件用 TryAdd，先注册者胜）。
        // 回退：删掉下面这一行即回到旧的逐文件路径（组件默认 Legacy）。
        services.AddSingleton(new CodeIndexMaintenanceOptions(CodeSourceMaintenanceMode.Coordinator));
        return services;
    }

    internal static SqliteCodeIndexStore OpenIndexStore(PuddingDataPaths dataPaths)
    {
        var dbPath = Path.Combine(dataPaths.DatabasesRoot, "code-index", "code_index.db");
        var dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        return new SqliteCodeIndexStore(dbPath);
    }
}
