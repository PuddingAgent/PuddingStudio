using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PuddingCode.Pipelines;
using PuddingCode.Tools;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPlatform.Services.Pipelines;

public sealed partial class SqliteTaskPipelineService
{
    private async Task<bool> CompleteDeterministicOrBranchComponentAsync(
        TaskPipelineRunRecord run,
        PipelineNodeSpec nodeSpec,
        WorkspaceIsolationLease lease,
        bool succeeded,
        string firedPort,
        string summaryText,
        string reasonCode,
        string? outputJson,
        CancellationToken ct)
    {
        await RecordNodeTurnMessageAsync(run.RunId, nodeSpec.NodeId, summaryText, null, null, ct);
        var snap = await _isolation.CaptureSnapshotAsync(lease, commitChanges: false, null, ct);

        if (!succeeded)
        {
            var failOutcome = new PipelineVerificationOutcome
            {
                FinalDecision = PipelineVerificationDecision.Abort,
                NextNodeStatus = PipelineNodeLifecycleStatus.Failed,
                ShouldContinueLoop = false,
                ReasonCode = reasonCode,
                Summary = summaryText
            };
            await PersistVerificationAndTransitionAsync(
                run, nodeSpec, lease, snap, summaryText, 1, 0, reasonCode,
                Array.Empty<PipelineL1CheckResult>(), failOutcome, ct, "failed", outputJson);
            await ExecuteNodeHooksAsync(run, nodeSpec, "onFailed", "system", ct);
            return true;
        }

        var nextStatus = nodeSpec.ApprovalGateMode is PipelineApprovalGateMode.ApproveBeforeHandoff or PipelineApprovalGateMode.ApproveBoth
            ? PipelineNodeLifecycleStatus.AwaitingHandoffApproval
            : PipelineNodeLifecycleStatus.Completed;
        var okOutcome = new PipelineVerificationOutcome
        {
            FinalDecision = PipelineVerificationDecision.Handoff,
            NextNodeStatus = nextStatus,
            ShouldContinueLoop = false,
            ReasonCode = reasonCode,
            Summary = summaryText
        };
        var settlement = await PersistVerificationAndTransitionAsync(
            run, nodeSpec, lease, snap, summaryText, 1, 0, reasonCode,
            Array.Empty<PipelineL1CheckResult>(), okOutcome, ct, firedPort, outputJson);
        var lifecycle = settlement?.NextNodeStatus switch
        {
            PipelineNodeLifecycleStatus.Completed => "onCompleted",
            PipelineNodeLifecycleStatus.Failed => "onFailed",
            PipelineNodeLifecycleStatus.AwaitingHumanInput => "onNeedHuman",
            _ => null
        };
        if (lifecycle is not null) await ExecuteNodeHooksAsync(run, nodeSpec, lifecycle, "system", ct);
        return true;
    }

    private async Task<int> IncrementRunCounterAsync(TaskPipelineNodeRunRecord node, string counterKey, int increment, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var runId = node.RunId;
        await using (var receipt = conn.CreateCommand())
        {
            receipt.Transaction = tx;
            receipt.CommandText = "SELECT counter_value FROM pipeline_node_attempts WHERE run_id=$rid AND node_id=$nid AND attempt=$attempt";
            AddParam(receipt, "$rid", runId);
            AddParam(receipt, "$nid", node.NodeId);
            AddParam(receipt, "$attempt", node.Attempt);
            if (await receipt.ExecuteScalarAsync(ct) is long previous) return checked((int)previous);
        }
        int current = 0;
        await using (var q = conn.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "SELECT current_value FROM pipeline_run_counters WHERE run_id = $rid AND counter_key = $ck;";
            AddParam(q, "$rid", runId);
            AddParam(q, "$ck", counterKey);
            var scalar = await q.ExecuteScalarAsync(ct);
            if (scalar is not null && scalar != DBNull.Value)
                current = Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
        }

        var nextVal = current + increment;
        await ExecAsync(conn, tx, """
            INSERT INTO pipeline_run_counters (run_id, counter_key, current_value, updated_at)
            VALUES ($rid, $ck, $val, $uat)
            ON CONFLICT(run_id, counter_key) DO UPDATE SET
                current_value = excluded.current_value,
                updated_at = excluded.updated_at;
            """, ct, ("$rid", runId), ("$ck", counterKey), ("$val", nextVal), ("$uat", nowMs));
        await ExecAsync(conn, tx, "UPDATE pipeline_node_attempts SET counter_value=$v WHERE run_id=$rid AND node_id=$nid AND attempt=$attempt",
            ct, ("$v", nextVal), ("$rid", runId), ("$nid",node.NodeId), ("$attempt",node.Attempt));
        await tx.CommitAsync(ct);
        return nextVal;
    }

    private async Task<int> GetRunCounterAsync(string runId, string counterKey, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var q = conn.CreateCommand();
        q.CommandText = "SELECT current_value FROM pipeline_run_counters WHERE run_id = $rid AND counter_key = $ck;";
        AddParam(q, "$rid", runId);
        AddParam(q, "$ck", counterKey);
        var scalar = await q.ExecuteScalarAsync(ct);
        return scalar is null || scalar == DBNull.Value ? 0 : Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
    }

    private async Task<(bool Matched, string Detail)> EvaluateConditionComponentAsync(
        TaskPipelineRunRecord run,
        PipelineNodeSpec nodeSpec,
        IReadOnlyList<TaskPipelineHandoffRecord> upstream,
        CancellationToken ct)
    {
        var cfg = nodeSpec.Config;
        if (cfg.TryGetValue("expression", out var expression) && !string.IsNullOrWhiteSpace(expression))
            return (PipelineTemplateRenderer.EvaluateCondition(expression, ExpressionContext(run, nodeSpec.NodeId, PipelineNodePrompt.BuildOperatorInputText(run, upstream))), expression);
        var op = cfg.TryGetValue("operator", out var opVal) && !string.IsNullOrWhiteSpace(opVal) ? opVal.Trim() : "contains";
        var field = cfg.TryGetValue("field", out var fVal) && !string.IsNullOrWhiteSpace(fVal) ? fVal.Trim() : "upstream";
        var expected = cfg.TryGetValue("value", out var vVal) ? vVal : string.Empty;

        if (field.StartsWith("counter:", StringComparison.OrdinalIgnoreCase))
        {
            var ck = field["counter:".Length..].Trim();
            var actualNum = await GetRunCounterAsync(run.RunId, ck, ct);
            var targetNum = int.TryParse(expected, out var n) ? n : 0;
            var ok = op.ToLowerInvariant() switch
            {
                "gte" or ">=" => actualNum >= targetNum,
                "gt" or ">" => actualNum > targetNum,
                "lte" or "<=" => actualNum <= targetNum,
                "lt" or "<" => actualNum < targetNum,
                "equals" or "==" => actualNum == targetNum,
                _ => actualNum >= targetNum
            };
            return (ok, $"counter `{ck}` ({actualNum}) {op} {targetNum}");
        }

        var subject = string.Equals(field, "input", StringComparison.OrdinalIgnoreCase)
            ? (run.InputPayloadJson ?? string.Empty)
            : PipelineNodePrompt.BuildOperatorInputText(run, upstream);

        var matched = op.ToLowerInvariant() switch
        {
            "equals" or "==" => string.Equals(subject.Trim(), expected.Trim(), StringComparison.OrdinalIgnoreCase),
            "notcontains" => !subject.Contains(expected, StringComparison.OrdinalIgnoreCase),
            "regex" => Regex.IsMatch(subject, expected, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2)),
            _ => subject.Contains(expected, StringComparison.OrdinalIgnoreCase)
        };
        return (matched, $"`{field}` {op} `{Truncate(expected, 60)}`");
    }

    private static readonly ToolDescriptor HostCodeTool = new()
    {
        ToolId = "pipeline_host_code", Name = "pipeline_host_code",
        Description = "在宿主机上执行工作流作者提供的任意脚本或命令，具有宿主进程的系统权限。摘要仅用于核对内容，不能证明安全。",
        Category = ToolCategory.Execute, PermissionLevel = PuddingCode.Models.ToolPermissionLevel.High,
        Safety = ToolSafetyFlags.RequiresShell | ToolSafetyFlags.RequiresFileWrite | ToolSafetyFlags.Destructive
    };

    // 运行可能来自定时、事件、子流程或旧快照。不能信任请求中自报的 actor 或节点审批模式。
    private async Task<string?> HostCodeBlockReasonAsync(TaskPipelineRunRecord run, PipelineNodeSpec node,
        WorkspaceIsolationLease lease, string language, string code, int timeoutSeconds, CancellationToken ct,
        string? checkId = null)
    {
        if (!PipelineNodeIds.IsValid(node.NodeId)) return PipelineNodeIds.Error;
        if (!bool.TryParse(_configuration?["Pipelines:AllowHostCodeExecution"], out var enabled) || !enabled)
            return "管理员未启用工作流在本机执行代码。请移除脚本或命令检查，或联系管理员。";
        if (_toolApproval is null) return "本机代码执行审批服务不可用，请联系管理员。";

        // CheckAsync 统一处理票据、规则和审计。审计参数绑定到本次运行与脚本内容，不持久化脚本原文或上游输入。
        var request = new ToolApprovalExecutionRequest
        {
            WorkspaceId = run.WorkspaceId, SessionId = run.RootSessionId, AgentInstanceId = "pipeline",
            UserId = run.CreatedBy, ToolId = HostCodeTool.ToolId, WorkingDirectory = lease.WorkingDirectoryPath,
            ActualArgumentsJson = JsonSerializer.Serialize(new
            {
                run.RunId, run.RevisionId, node.NodeId, lease.Attempt, checkId, language, timeoutSeconds,
                sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(code)))
            })
        };
        ToolApprovalCheckResult result;
        try { result = await _toolApproval.CheckAsync(request, HostCodeTool, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("工作流 {RunId} 节点 {NodeId} 代码审批异常：{ErrorType}",
                run.RunId, node.NodeId, ex.GetType().Name);
            return "代码审批服务暂不可用，请稍后重试。";
        }
        return result.Disposition switch
        {
            ToolApprovalDecision.DeferredDependency => "代码审批服务暂不可用，请稍后重试。",
            ToolApprovalDecision.NeedHuman => "本次代码执行需要人工批准，请联系管理员。",
            null or ToolApprovalDecision.Approved when result.IsApproved => null,
            _ => "本次代码执行未获批准，请检查脚本或命令并联系管理员。"
        };
    }

    private async Task<(bool Succeeded, string OutputMarkdown, string? OutputJson)> ExecuteCodeComponentAsync(
        TaskPipelineRunRecord run,
        PipelineNodeSpec nodeSpec,
        WorkspaceIsolationLease lease,
        IReadOnlyList<TaskPipelineHandoffRecord> upstream,
        CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        var cfg = nodeSpec.Config;
        var lang = cfg.TryGetValue("language", out var l) && !string.IsNullOrWhiteSpace(l) ? l.Trim().ToLowerInvariant() : "python";
        var code = cfg.TryGetValue("code", out var c) ? c : string.Empty;
        if (string.IsNullOrWhiteSpace(code))
            return (false, "代码执行组件未配置 `code` 脚本内容。", null);

        var timeoutSec = cfg.TryGetValue("timeoutSeconds", out var ts) && int.TryParse(ts, out var s) ? Math.Clamp(s, 5, 300) : 60;
        if (lang is not ("csharp" or "cs" or "c#" or "python" or "py"))
            return (false, "代码执行组件只支持 Python 和 C#。", null);
        if (await HostCodeBlockReasonAsync(run, nodeSpec, lease, lang, code, timeoutSec, ct) is { } reason)
            return (false, reason, null);

        ct.ThrowIfCancellationRequested();
        var execDir = Path.Combine(lease.WorkingDirectoryPath, ".pudding-codeexec", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(execDir);

        var inputFile = Path.Combine(execDir, "upstream_input.txt");
        await File.WriteAllTextAsync(inputFile, PipelineNodePrompt.BuildOperatorInputText(run, upstream), Encoding.UTF8, ct);

        ProcessStartInfo psi;
        if (lang is "csharp" or "cs" or "c#")
        {
            var csproj = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """;
            await File.WriteAllTextAsync(Path.Combine(execDir, "Runner.csproj"), csproj, Encoding.UTF8, ct);
            await File.WriteAllTextAsync(Path.Combine(execDir, "Program.cs"), code, Encoding.UTF8, ct);
            psi = PipelineHostProcess.Create("dotnet", execDir);
            // SDK/NuGet 需要用户目录。仅提供本次执行的临时目录，避免继承宿主用户配置。
            foreach (var key in new[] { "DOTNET_CLI_HOME", "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA" })
                psi.Environment[key] = execDir;
            // Windows 上 NuGet 从系统安装目录定位 SDK 的公共配置。
            foreach (var key in new[] { "ProgramFiles", "ProgramFiles(x86)" })
                if (Environment.GetEnvironmentVariable(key) is { } value) psi.Environment[key] = value;
            psi.Environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
            psi.Environment["DOTNET_NOLOGO"] = "1";
            psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            psi.ArgumentList.Add("run");
            psi.ArgumentList.Add("--no-launch-profile");
            psi.ArgumentList.Add("--disable-build-servers");
        }
        else
        {
            var scriptPath = Path.Combine(execDir, "script.py");
            await File.WriteAllTextAsync(scriptPath, code, Encoding.UTF8, ct);
            psi = PipelineHostProcess.Create("python", lease.WorkingDirectoryPath);
            psi.ArgumentList.Add("-I");
            psi.ArgumentList.Add("-u");
            psi.ArgumentList.Add(scriptPath);
        }

        psi.Environment["PUDDING_RUN_ID"] = run.RunId;
        psi.Environment["PUDDING_NODE_ID"] = nodeSpec.NodeId;
        psi.Environment["PUDDING_UPSTREAM_FILE"] = inputFile;
        psi.Environment["PUDDING_WORKDIR"] = lease.WorkingDirectoryPath;

        try
        {
            var result = await PipelineHostProcess.RunAsync(psi, TimeSpan.FromSeconds(timeoutSec), ct);
            var stdout = result.Stdout.Text;
            var stderr = result.Stderr.Text;
            var md = $"**代码执行（{lang}，exit={result.ExitCode}）**\n" +
                (string.IsNullOrWhiteSpace(stdout) ? "" : $"\n```text\n{Truncate(stdout, 3000)}\n```") +
                (string.IsNullOrWhiteSpace(stderr) ? "" : $"\n**stderr:**\n```text\n{Truncate(stderr, 1500)}\n```");
            return (result.ExitCode == 0, md, JsonSerializer.Serialize(new
            {
                exitCode = result.ExitCode, stdout, stderr, durationMs = timer.ElapsedMilliseconds,
                stdoutTruncated = result.Stdout.Truncated, stderrTruncated = result.Stderr.Truncated,
                parsedJson = result.Stdout.Truncated ? null : TryParseJson(stdout)
            }));
        }
        catch (TimeoutException)
        {
            return (false, $"代码执行超过 {timeoutSec} 秒，已超时。", null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return (false, $"**代码执行异常（{lang}）**：{ex.Message}", null);
        }
    }

    private static async Task<(bool Succeeded, string OutputMarkdown, string? OutputJson)> ExecuteHttpComponentAsync(
        TaskPipelineRunRecord run,
        PipelineNodeSpec nodeSpec,
        IReadOnlyList<TaskPipelineHandoffRecord> upstream,
        CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        var cfg = nodeSpec.Config;
        if (!cfg.TryGetValue("url", out var url) || string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return (false, "WEB 请求组件缺少合法的 http/https `url` 配置。", null);
        }

        var methodName = cfg.TryGetValue("method", out var m) && !string.IsNullOrWhiteSpace(m) ? m.Trim().ToUpperInvariant() : "GET";
        var timeoutSec = cfg.TryGetValue("timeoutSeconds", out var ts) && int.TryParse(ts, out var s) ? Math.Clamp(s, 2, 120) : 30;
        var upstreamText = PipelineNodePrompt.BuildOperatorInputText(run, upstream);

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(timeoutSec) };
        using var req = new HttpRequestMessage(new HttpMethod(methodName), uri);

        if (cfg.TryGetValue("headersJson", out var hj) && !string.IsNullOrWhiteSpace(hj))
        {
            try
            {
                var headers = JsonSerializer.Deserialize<Dictionary<string, string>>(hj);
                if (headers is not null)
                {
                    foreach (var (hk, hv) in headers)
                        req.Headers.TryAddWithoutValidation(hk, hv);
                }
            }
            catch { /* 忽略非法 header JSON */ }
        }

        if (methodName is "POST" or "PUT" or "PATCH" && cfg.TryGetValue("bodyTemplate", out var bt) && !string.IsNullOrWhiteSpace(bt))
        {
            var body = PipelineTemplateRenderer.Render(bt, ExpressionContext(run, nodeSpec.NodeId, upstreamText));
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        try
        {
            using var resp = await http.SendAsync(req, ct);
            var respBody = await resp.Content.ReadAsStringAsync(ct);
            var ok = resp.IsSuccessStatusCode;
            var md = $"**WEB 请求**：`{methodName} {uri}` → HTTP `{(int)resp.StatusCode} {resp.ReasonPhrase}`\n" +
                (string.IsNullOrWhiteSpace(respBody) ? "" : $"\n```json\n{Truncate(respBody, 2500)}\n```");
            return (ok, md, JsonSerializer.Serialize(new { statusCode = (int)resp.StatusCode, body = respBody, parsedJson = TryParseJson(respBody), durationMs = timer.ElapsedMilliseconds }));
        }
        catch (Exception ex)
        {
            return (false, $"**WEB 请求异常**（`{methodName} {uri}`）：{ex.Message}", null);
        }
    }
}
