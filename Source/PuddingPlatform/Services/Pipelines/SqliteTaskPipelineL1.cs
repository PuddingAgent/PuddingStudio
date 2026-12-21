using System.Data.Common;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using PuddingCode.Pipelines;
using PuddingCode.Tools.Definitions;
using PuddingPipelineDsl;
using PuddingPipelinePolicy;
using PuddingPipelinePolicy.Contracts;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPlatform.Services.Pipelines;

public sealed partial class SqliteTaskPipelineService
{
    private static readonly JsonSerializerOptions L1JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    private static async Task VerifyHandoffL1Async(DbConnection conn, DbTransaction tx,
        TaskPipelineNodeRunRecord node, PipelineCompletionGateSpec gate, CancellationToken ct)
    {
        if (!gate.RequireL1Pass && gate.L1Checks is { Count: 0 }) return;
        // 回滚后循环编号会复用。验证记录与当前尝试在同一事务用同一时间戳落盘。
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT v.l1_results_json FROM pipeline_node_verifications v
            JOIN pipeline_node_attempts a USING(run_id, node_id)
            WHERE v.run_id=$rid AND v.node_id=$nid AND a.attempt=$attempt AND v.loop_index=$loop
              AND v.created_at=a.finished_at AND v.next_node_status=$approval AND v.final_decision=$handoff;
            """;
        AddParam(cmd, "$rid", node.RunId);
        AddParam(cmd, "$nid", node.NodeId);
        AddParam(cmd, "$attempt", node.Attempt);
        AddParam(cmd, "$loop", node.VerificationLoopCount);
        AddParam(cmd, "$approval", (int)PipelineNodeLifecycleStatus.AwaitingHandoffApproval);
        AddParam(cmd, "$handoff", (int)PipelineVerificationDecision.Handoff);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("缺少本轮交接验证记录。");
        var reports = JsonSerializer.Deserialize<PipelineL1CheckResult[]>(reader.GetString(0), PipelineDslJson.Options);
        if (reports is null || await reader.ReadAsync(ct)) throw new InvalidOperationException("本轮交接报告为空或重复。");
        if (PipelineL1Gate.Failure(gate.RequireL1Pass, gate.L1Checks, reports) is { } problem)
            throw new InvalidOperationException($"不能批准交接：{problem}");
    }

    internal static async Task<IReadOnlyList<PipelineL1CheckResult>> RunL1ChecksAsync(
        PipelineNodeSpec nodeSpec, WorkspaceIsolationLease lease, WorkspaceIsolationSnapshot snapshot,
        CancellationToken ct, string? output = null)
    {
        var checks = nodeSpec.CompletionGate.L1Checks;
        // 无法唯一定位的清单由裁决器拒绝，不重复执行同一编号的命令。
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (checks is null || checks.Any(c => c is null || string.IsNullOrWhiteSpace(c.CheckId) || !ids.Add(c.CheckId)))
            return [];
        var results = new List<PipelineL1CheckResult>(checks.Count);
        foreach (var check in checks)
        {
            ct.ThrowIfCancellationRequested();
            var report = new PipelineL1CheckResult
            {
                CheckId = check.CheckId, Kind = check.Kind, Required = check.Required,
                EvidenceSource = PipelineEvidenceSource.Pending
            };
            try
            {
                if (PipelineL1Gate.DefinitionFailure(check) is { } error)
                    report = report with { Summary = error };
                else
                {
                    // 本地执行器没有可信的设备运行记录，不能从 DSL 或节点回复复制真机声明。
                    report = await RunCheckAsync(check, report with { EvidenceSource = PipelineEvidenceSource.Synthetic },
                        lease.WorkingDirectoryPath, snapshot, check.SchemaJson ?? nodeSpec.OutputSchemaJson, output, ct);
                    if (PipelineL1Gate.CheckFailure(check, report) is { } problem)
                        report = report with { Passed = false, Summary = problem };
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                report = report with { Passed = false, Summary = $"L1 检查执行失败：{Truncate(ex.Message, 300)}" };
            }
            results.Add(report);
        }
        return results;
    }

    private static async Task<PipelineL1CheckResult> RunCheckAsync(PipelineL1CheckSpec check, PipelineL1CheckResult report,
        string directory, WorkspaceIsolationSnapshot snapshot, string? schemaJson, string? output, CancellationToken ct)
    {
        switch (check.Kind)
        {
            case PipelineL1CheckKind.GitDiffNonEmpty:
                return report with
                {
                    Passed = snapshot.HasChanges, EvidenceFingerprint = snapshot.EvidenceFingerprint,
                    Summary = snapshot.HasChanges ? $"检测到 {snapshot.ChangedFiles.Count} 个变更文件。" : "隔离目录内未检测到变更。"
                };

            case PipelineL1CheckKind.GitCleanWorktree:
                // 快照含已提交的变更。单独检查当前工作树，包括暂存区、未跟踪文件及子模块。
                if (!Path.Exists(Path.Combine(directory, ".git")))
                    return report with { Summary = "隔离目录不是 Git 工作树根目录。" };
                var (code, status) = await RunCheckProcessAsync(directory, "git",
                    ["--no-optional-locks", "status", "--porcelain=v1", "--untracked-files=all", "--ignore-submodules=none"], ct);
                var clean = code == 0 && status.Length == 0;
                return report with
                {
                    Passed = clean, ExitCode = code,
                    Summary = clean ? "Git 工作树干净。" : $"Git 工作树有变更或状态读取失败（exit={code}）。"
                };

            case PipelineL1CheckKind.RequiredArtifactsExist:
                foreach (var path in check.RequiredPaths)
                    if (!File.Exists(ResolveCheckPath(directory, path)))
                        return report with { Summary = $"缺少产物文件：{path}" };
                return report with { Passed = true, Summary = "全部必填产物文件存在。" };

            case PipelineL1CheckKind.JsonSchemaMatch:
                if (string.IsNullOrWhiteSpace(schemaJson))
                    return report with { Summary = "缺少 JSON Schema。" };
                var schema = JsonSerializer.Deserialize<JsonSchema>(schemaJson, L1JsonOptions);
                if (schema is null || (schema with { Description = null }) == new JsonSchema())
                    return report with { Summary = "JSON Schema 为空。" };
                if (check.RequiredPaths.Count == 0)
                {
                    if (string.IsNullOrWhiteSpace(output))
                        return report with { Summary = "缺少待校验的 JSON 输出。" };
                    if (schema.Validate(JsonSerializer.Deserialize<JsonElement>(output, L1JsonOptions)).FirstOrDefault() is { } problem)
                        return report with { Summary = problem };
                }
                foreach (var path in check.RequiredPaths)
                {
                    await using var file = File.OpenRead(ResolveCheckPath(directory, path));
                    var value = await JsonSerializer.DeserializeAsync<JsonElement>(file, L1JsonOptions, ct);
                    if (schema.Validate(value).FirstOrDefault() is { } error)
                        return report with { Summary = $"{path}：{error}" };
                }
                return report with { Passed = true, Summary = "JSON 符合指定 Schema。" };

            case PipelineL1CheckKind.CommandExitZero:
                return await RunCommandCheckAsync(check, report, directory, ct);

            default:
                return report with { Summary = $"尚未实现的 L1 检查类型：{check.Kind}。" };
        }
    }

    private static string ResolveCheckPath(string root, string path)
    {
        if (Path.IsPathRooted(path)) throw new InvalidDataException("检查路径必须相对于隔离目录。");
        var current = Path.GetFullPath(root);
        foreach (var part in path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (part == ".." || part.Contains(':')) throw new InvalidDataException("检查路径不能越出隔离目录。");
            current = Path.Combine(current, part);
            if (Path.Exists(current) && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("检查路径不能经过符号链接或目录联接。");
        }
        return current;
    }

    private static async Task<PipelineL1CheckResult> RunCommandCheckAsync(PipelineL1CheckSpec check,
        PipelineL1CheckResult report, string directory, CancellationToken ct)
    {
        // 拒绝上轮残留报告；命令前后均检查路径，避免通过目录联接替换报告。
        string? previous = null;
        var previousPath = check.TrxPath is null ? null : ResolveCheckPath(directory, check.TrxPath);
        if (File.Exists(previousPath))
        {
            await using var old = File.OpenRead(previousPath);
            previous = Convert.ToHexStringLower(await SHA256.HashDataAsync(old, ct));
        }

        var (code, text) = OperatingSystem.IsWindows()
            ? await RunCheckProcessAsync(directory, "cmd.exe", ["/d", "/c", check.Command!], ct)
            : await RunCheckProcessAsync(directory, "/bin/sh", ["-c", check.Command!], ct);
        report = report with { ExitCode = code, Passed = code == 0,
            Summary = code == 0 ? "命令成功退出。" : $"命令失败（exit={code}）：{Truncate(text, 400)}" };
        if (code != 0 || check.TrxPath is null) return report;

        try
        {
            await using var trx = File.OpenRead(ResolveCheckPath(directory, check.TrxPath));
            var fingerprint = Convert.ToHexStringLower(await SHA256.HashDataAsync(trx, ct));
            if (fingerprint == previous) return report with { Passed = false, Summary = "命令未生成新的 TRX。" };
            trx.Position = 0;
            var counts = PipelineTrxReader.Read(trx, check.RequiredTests);
            return report with
            {
                Trx = counts, EvidenceFingerprint = fingerprint,
                Summary = $"TRX 执行 {counts.Executed}，通过 {counts.Passed}，跳过 {counts.Skipped}。"
            };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return report with { Passed = false, Summary = $"TRX 校验失败：{Truncate(ex.Message, 300)}" };
        }
    }

    private static async Task<(int ExitCode, string Output)> RunCheckProcessAsync(string directory, string fileName,
        string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var proc = Process.Start(psi)!;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            var stdout = proc.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = proc.StandardError.ReadToEndAsync(timeout.Token);
            await proc.WaitForExitAsync(timeout.Token);
            return (proc.ExitCode, (await stdout + "\n" + await stderr).Trim());
        }
        catch (OperationCanceledException)
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
            throw;
        }
    }
}
