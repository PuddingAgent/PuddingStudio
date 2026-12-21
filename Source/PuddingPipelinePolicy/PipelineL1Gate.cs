using System.Text.RegularExpressions;
using PuddingPipelinePolicy.Contracts;

namespace PuddingPipelinePolicy;

/// <summary>只对冻结的定义和本轮实收报告做裁决，不从报告推断必验清单。</summary>
public static class PipelineL1Gate
{
    public static string? Failure(bool requireL1Pass, IReadOnlyList<PipelineL1CheckRequirement> expected,
        IReadOnlyList<PipelineL1CheckResult> results)
    {
        if (expected is null || results is null)
            return "缺少 L1 清单或检查报告。";

        var checks = new Dictionary<string, PipelineL1CheckRequirement>(StringComparer.Ordinal);
        foreach (var check in expected)
        {
            if (check is null || string.IsNullOrWhiteSpace(check.CheckId) || !checks.TryAdd(check.CheckId, check))
                return $"L1 清单编号为空或重复 [{check?.CheckId}]。";
        }
        if (requireL1Pass && !expected.Any(c => c.Required))
            return "L1 必验清单为空，请配置至少一项必验检查。";

        var received = new HashSet<string>(StringComparer.Ordinal);
        foreach (var report in results)
        {
            if (report is null || string.IsNullOrWhiteSpace(report.CheckId)
                || !checks.TryGetValue(report.CheckId, out var check) || !received.Add(report.CheckId))
                return $"L1 报告编号为空、未声明或重复 [{report?.CheckId}]。";
            if (report.Kind != check.Kind || report.Required != check.Required)
                return $"[{check.CheckId}] 报告类型或必验标记与清单不符。";
            if (check.Required && CheckFailure(check, report) is { } problem)
                return $"[{check.CheckId}] {problem}";
        }

        var missing = expected.Where(c => c.Required && !received.Contains(c.CheckId)).Select(c => c.CheckId).ToArray();
        return missing.Length == 0 ? null : "缺少必验报告：" + string.Join(", ", missing);
    }

    public static string? DefinitionFailure(PipelineL1CheckRequirement check)
    {
        if (!Enum.IsDefined(check.Kind)) return "不支持的 L1 检查类型。";
        if (check.RequiredEvidence is not (null or PipelineEvidenceSource.RealDevice or PipelineEvidenceSource.Synthetic))
            return "证据要求无效或仍待测。";
        if (check.RequiredPaths is null || check.RequiredPaths.Any(string.IsNullOrWhiteSpace)
            || (check.Kind == PipelineL1CheckKind.RequiredArtifactsExist && check.RequiredPaths.Count == 0))
            return "产物路径不能为空。";
        if (check.RequiredTests is null) return "目标测试清单无效。";
        if (check.Kind == PipelineL1CheckKind.CommandExitZero && string.IsNullOrWhiteSpace(check.Command))
            return "检查命令不能为空。";

        if (check.TrxPath is not null || check.RequiredTests.Count != 0 || IsTestCommand(check.Command))
        {
            if (check.Kind != PipelineL1CheckKind.CommandExitZero || string.IsNullOrWhiteSpace(check.TrxPath)
                || !check.TrxPath.EndsWith(".trx", StringComparison.OrdinalIgnoreCase)
                || check.RequiredTests.Count == 0 || check.RequiredTests.Any(string.IsNullOrWhiteSpace)
                || check.RequiredTests.Distinct(StringComparer.Ordinal).Count() != check.RequiredTests.Count)
                return "测试命令须指定 trxPath 和非空、唯一的 requiredTests。";
        }
        if (check.RequiredPaths.Any(p => p.EndsWith(".trx", StringComparison.OrdinalIgnoreCase)))
            return "TRX 不能仅查文件是否存在，请配置测试命令、trxPath 和 requiredTests。";
        return null;
    }

    // 包装脚本用显式 trxPath 声明。常见直接测试命令不能只凭退出码放行。
    private static bool IsTestCommand(string? command) => command is not null &&
        Regex.IsMatch(command, """(?:\bdotnet(?:\.exe)?["']?\s+["']?(?:test|vstest)|\bvstest\.console|(?:--?logger|/logger|-l)[:=\s"']+trx)\b""",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static string? CheckFailure(PipelineL1CheckRequirement check, PipelineL1CheckResult report)
    {
        if (DefinitionFailure(check) is { } error) return error;
        if (!report.Passed) return string.IsNullOrWhiteSpace(report.Summary) ? "检查未通过。" : report.Summary;
        if ((check.Kind is PipelineL1CheckKind.CommandExitZero or PipelineL1CheckKind.GitCleanWorktree) && report.ExitCode != 0)
            return "缺少成功退出码。";
        if (check.Kind == PipelineL1CheckKind.JsonSchemaMatch && report.EvidenceSource is null)
            return "缺少 JSON Schema 校验证据。";

        if (report.EvidenceSource is not (null or PipelineEvidenceSource.Synthetic or PipelineEvidenceSource.RealDevice)
            || (check.RequiredEvidence is not null && report.EvidenceSource != check.RequiredEvidence)
            || (report.EvidenceSource == PipelineEvidenceSource.RealDevice && string.IsNullOrWhiteSpace(report.DeviceRunId)))
            return "证据来源不符合要求，真机实测须关联设备运行记录。";

        if (report.Trx is not null && check.TrxPath is null) return "收到未在清单中声明的 TRX。";
        if (check.TrxPath is not null)
        {
            var trx = report.Trx;
            if (trx is null || trx.Executed <= 0 || trx.Passed != trx.Executed || trx.Failed != 0 || trx.Skipped < 0)
                return "TRX 缺失、未执行用例或存在失败。";
            if (trx.PassedTargets is null || trx.PassedTargets.Count > trx.Passed
                || !check.RequiredTests.ToHashSet(StringComparer.Ordinal).SetEquals(trx.PassedTargets))
                return "TRX 目标用例缺失、跳过或未通过。";
        }
        return null;
    }
}
