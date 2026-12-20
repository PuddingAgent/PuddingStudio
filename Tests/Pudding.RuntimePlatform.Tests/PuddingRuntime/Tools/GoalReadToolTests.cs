using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingCode.Configuration;
using PuddingCode.Goals;
using PuddingCode.Tools;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntimeTests.Tools;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class GoalReadToolTests
{
    [TestMethod]
    public void ReadWithSizeLimit_SmallFile_ReturnsFullContent()
    {
        // Arrange: create a small temp file (< 16KB)
        var tmpFile = Path.GetTempFileName();
        try
        {
            var content = "line1\nline2\nline3\n";
            File.WriteAllText(tmpFile, content, Encoding.UTF8);

            // Act
            var (result, truncated) = GoalReadTool.ReadWithSizeLimit(tmpFile);

            // Assert
            Assert.IsFalse(truncated);
            Assert.AreEqual(content, result);
        }
        finally
        {
            if (File.Exists(tmpFile)) File.Delete(tmpFile);
        }
    }

    [TestMethod]
    public void ReadWithSizeLimit_ExceedsLimit_ReturnsTruncatedWithWarning()
    {
        // Arrange: create a file > 16KB
        var tmpFile = Path.GetTempFileName();
        try
        {
            var sb = new StringBuilder();
            // Write ~20KB of content with identifiable start lines
            sb.AppendLine("--- BEGIN OLD CONTENT ---");
            for (var i = 1; i <= 400; i++)
                sb.AppendLine($"line-{i:D4}: some padding content to fill the file beyond 16KB limit");
            sb.AppendLine("--- MARKER: this is near the end ---");
            sb.AppendLine("final-line-1");
            sb.AppendLine("final-line-2");
            var fullContent = sb.ToString();
            File.WriteAllText(tmpFile, fullContent, Encoding.UTF8);

            // Act
            var (result, truncated) = GoalReadTool.ReadWithSizeLimit(tmpFile);

            // Assert
            Assert.IsTrue(truncated);
            // Should contain the warning header
            StringAssert.Contains(result, "超过读取上限");
            StringAssert.Contains(result, "goal_update");
            StringAssert.Contains(result, "search_tools(query=\"goal_update\")");
            StringAssert.Contains(result, "content_base64");
            StringAssert.Contains(result, "append");
            // Should contain the recent content
            StringAssert.Contains(result, "final-line-1");
            StringAssert.Contains(result, "final-line-2");
            // Should NOT contain the very old content (trimmed)
            Assert.IsFalse(result.Contains("--- BEGIN OLD CONTENT ---"));
        }
        finally
        {
            if (File.Exists(tmpFile)) File.Delete(tmpFile);
        }
    }

    [TestMethod]
    public void ReadWithSizeLimit_ExceedsLimit_TruncatesAtNewlineBoundary()
    {
        // Arrange: create a file just over 16KB
        var tmpFile = Path.GetTempFileName();
        try
        {
            var sb = new StringBuilder();
            for (var i = 0; i < 200; i++)
                sb.AppendLine($"padding-{i:D4}: " + new string('x', 70));
            sb.AppendLine("MARKER-KEPT-LINE-1");
            sb.AppendLine("MARKER-KEPT-LINE-2");
            var fullContent = sb.ToString();
            File.WriteAllText(tmpFile, fullContent, Encoding.UTF8);

            // Act
            var (result, truncated) = GoalReadTool.ReadWithSizeLimit(tmpFile);

            // Assert
            Assert.IsTrue(truncated);
            // The first character after the warning should not be a mid-line fragment;
            // our implementation skips to after the first newline in the tail.
            // So MARKER-KEPT-LINE-1 and MARKER-KEPT-LINE-2 should be present
            StringAssert.Contains(result, "MARKER-KEPT-LINE-1");
            StringAssert.Contains(result, "MARKER-KEPT-LINE-2");
        }
        finally
        {
            if (File.Exists(tmpFile)) File.Delete(tmpFile);
        }
    }

    [TestMethod]
    public void ReadWithSizeLimit_ChineseUtf8_DoesNotSplitMultibyte()
    {
        // Arrange: create a file with Chinese characters near the truncation boundary
        var tmpFile = Path.GetTempFileName();
        try
        {
            var sb = new StringBuilder();
            for (var i = 0; i < 200; i++)
                sb.AppendLine($"填充行-{i:D4}: " + new string('x', 70));
            sb.AppendLine("目标：这是一行包含中文的标记行");
            sb.AppendLine("最终行-中文-测试");
            var fullContent = sb.ToString();
            File.WriteAllText(tmpFile, fullContent, Encoding.UTF8);

            // Act
            var (result, truncated) = GoalReadTool.ReadWithSizeLimit(tmpFile);

            // Assert
            Assert.IsTrue(truncated);
            // The result should be valid UTF-8 (no replacement characters from split bytes)
            StringAssert.Contains(result, "最终行-中文-测试");
            // Verify no orphaned replacement chars at start
            Assert.IsFalse(result.StartsWith("\uFFFD"));
        }
        finally
        {
            if (File.Exists(tmpFile)) File.Delete(tmpFile);
        }
    }

    [TestMethod]
    public void ReadWithSizeLimit_UnderLimit_ReturnsFullContent()
    {
        // Arrange: create a file well under ReadLimitBytes (16KB)
        var tmpFile = Path.GetTempFileName();
        try
        {
            var content = new string('a', GoalReadTool.ReadLimitBytes - 10);
            File.WriteAllText(tmpFile, content, Encoding.UTF8);

            // Act
            var (result, truncated) = GoalReadTool.ReadWithSizeLimit(tmpFile);

            // Assert
            Assert.IsFalse(truncated, "File under limit should not be truncated");
            StringAssert.Contains(result, content[..10]);
        }
        finally
        {
            if (File.Exists(tmpFile)) File.Delete(tmpFile);
        }
    }

    /// <summary>
    /// 结构化 GoalRun 必须自报“我是事实来源”，并把 phase / 轮次 / revision / blocker 一次给全；
    /// 否则模型只能靠 goal.md 里的自由文本推测状态——那正是当日误判的成因。
    /// </summary>
    [TestMethod]
    public void FormatGoalRun_DeclaresAuthorityAndCarriesState()
    {
        var snapshot = new PuddingCode.Goals.GoalSnapshot
        {
            GoalRunId = "gr-77",
            WorkspaceId = "default",
            ConversationId = "conv-1",
            AgentInstanceId = "agent-1",
            Objective = "ship it",
            ObjectiveVersion = 2,
            Phase = PuddingCode.Goals.GoalPhase.Blocked,
            BlockedCode = "budget_exhausted",
            BlockedMessage = "no rounds left",
            MaxIterations = 12,
            IterationsStarted = 5,
            IterationsSettled = 4,
            ActivationEpoch = 3,
            AggregateVersion = 7,
            CreatedAtUtc = DateTimeOffset.UnixEpoch,
            UpdatedAtUtc = DateTimeOffset.UnixEpoch,
        };

        var text = GoalReadTool.FormatGoalRun(snapshot);

        StringAssert.Contains(text, "权威");
        StringAssert.Contains(text, "id=gr-77");
        StringAssert.Contains(text, "phase=Blocked");
        StringAssert.Contains(text, "轮次=5/12");
        StringAssert.Contains(text, "revision=7");
        StringAssert.Contains(text, "budget_exhausted: no rounds left");
        StringAssert.Contains(text, "不是事实来源");
    }

    [TestMethod]
    public void FormatGoalRun_WithoutBlocker_RendersDashNotEmptySlot()
    {
        var snapshot = new PuddingCode.Goals.GoalSnapshot
        {
            GoalRunId = "gr-78",
            WorkspaceId = "default",
            ConversationId = "conv-1",
            AgentInstanceId = "agent-1",
            Objective = "ship it",
            ObjectiveVersion = 1,
            Phase = PuddingCode.Goals.GoalPhase.Active,
            MaxIterations = 8,
            IterationsStarted = 0,
            IterationsSettled = 0,
            ActivationEpoch = 1,
            AggregateVersion = 1,
            CreatedAtUtc = DateTimeOffset.UnixEpoch,
            UpdatedAtUtc = DateTimeOffset.UnixEpoch,
        };

        var text = GoalReadTool.FormatGoalRun(snapshot);

        StringAssert.Contains(text, "blocker=-");
        StringAssert.Contains(text, "next=-");
    }

    /// <summary>
    /// 复刻宿主真实注册形态：<c>IGoalQueryService</c> 是 Scoped，而工具由扫描器登记为 Singleton。
    /// </summary>
    /// <remarks>
    /// 2026-11-17 事故：把 Scoped 服务直接写进 Singleton 工具的构造函数。单元测试全绿（测试里是
    /// <c>new GoalReadTool(...)</c>，从不经过容器校验），宿主 <c>ValidateOnBuild</c> 却抛
    /// <c>AggregateException: Cannot consume scoped service ... from singleton</c>（exit -532462766），
    /// Guardian 等了 240 秒健康检查后判部署失败并回滚。
    /// 这条测试用与宿主相同的校验选项把该错误提前到 CI，并要求工具改为在调用内自建作用域。
    /// </remarks>
    [TestMethod]
    public void GoalReadTool_ResolvesFromHostLikeContainer_WhenGoalQueryIsScoped()
    {
        var root = Path.Combine(Path.GetTempPath(), "pudding-goalread-composition", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        var goalQuery = new Mock<IGoalQueryService>();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new PuddingDataPaths { DataRoot = root });
        // Scoped 注册正是事故的一半；另一半是工具被登记为 Singleton。
        services.AddScoped(_ => goalQuery.Object);
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton(typeof(IPuddingTool), typeof(GoalReadTool)));

        using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        var tools = provider.GetServices<IPuddingTool>().ToList();

        Assert.IsTrue(
            tools.OfType<GoalReadTool>().Any(),
            "GoalReadTool 必须能从宿主同款容器解析；解析失败即宿主启动期崩溃。");
    }

    [TestMethod]
    public async Task ExecuteAsync_OversizedGoal_CreatesBitExactTimestampedSnapshotAndLedger()
    {
        var tmpRoot = Path.Combine(Path.GetTempPath(), "pudding-goalread-archive-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var paths = PuddingDataPaths.FromRoot(tmpRoot);
            var agentId = "agent-oversized";
            var agentDir = paths.AgentInstanceRoot(agentId);
            Directory.CreateDirectory(agentDir);
            var goalPath = Path.Combine(agentDir, "goal.md");

            // 构造带 BOM、中文、混合换行的 >16KB goal.md，验证逐位快照不改写任何字节
            var sb = new StringBuilder();
            sb.Append("# 目标\r\n\r\n");
            for (var i = 1; i <= 320; i++)
                sb.Append($"## 状态 2026-12-18 #{i:D3}\n记录内容：中文与 ASCII padding {i:D4}\n");
            sb.AppendLine("FINAL-TAIL-MARKER");

            var originalBytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true).GetBytes(sb.ToString());
            Assert.IsGreaterThan(GoalReadTool.ReadLimitBytes, originalBytes.Length);
            File.WriteAllBytes(goalPath, originalBytes);
            var expectedSha256 = Convert.ToHexString(SHA256.HashData(originalBytes));

            var tool = new GoalReadTool(paths, NullLogger<GoalReadTool>.Instance);
            var result = await tool.ExecuteAsync(new ToolExecutionRequest
            {
                ToolCallId = "call-1",
                ArgumentsJson = "{}",
                Context = new ToolExecutionContext
                {
                    WorkspaceId = "ws-1",
                    SessionId = "session-1",
                    AgentInstanceId = agentId,
                },
            });

            Assert.IsTrue(result.Success, result.Error);
            var json = JsonDocument.Parse(result.Output!).RootElement;
            Assert.AreEqual("ok", json.GetProperty("status").GetString());
            Assert.AreEqual(agentId, json.GetProperty("agent_instance_id").GetString());
            Assert.AreEqual($"agents/{agentId}/goal.md", json.GetProperty("path").GetString());
            Assert.IsTrue(json.GetProperty("truncated").GetBoolean());

            var archivePath = json.GetProperty("archive_path").GetString();
            var archiveSha256 = json.GetProperty("archive_sha256").GetString();
            Assert.IsNotNull(archivePath);
            Assert.AreEqual(expectedSha256, archiveSha256);

            // 验证快照文件落点、时间戳命名与逐位一致
            var archiveDir = Path.Combine(paths.AgentInstanceMemoryRoot(agentId), "archives", "goal-md");
            var snapshotFiles = Directory.GetFiles(archiveDir, "*-goal.md");
            Assert.HasCount(1, snapshotFiles);
            var snapshotFileName = Path.GetFileName(snapshotFiles[0]);
            Assert.IsTrue(Regex.IsMatch(snapshotFileName, @"^\d{8}-\d{6}-goal\.md$"),
                $"快照文件名应带时间戳：{snapshotFileName}");
            CollectionAssert.AreEqual(originalBytes, File.ReadAllBytes(snapshotFiles[0]),
                "自动快照必须与原 goal.md 逐字节一致（含 BOM 与行尾）");

            // 验证 append-only 账本与 SHA-256 记账
            var ledgerPath = Path.Combine(archiveDir, GoalArchiveLedger.LedgerFileName);
            Assert.IsTrue(File.Exists(ledgerPath), "必须生成 SHA-256 账本 ledger.jsonl");
            var ledgerLines = File.ReadAllLines(ledgerPath, Encoding.UTF8);
            Assert.HasCount(1, ledgerLines);
            var ledgerEntry = JsonDocument.Parse(ledgerLines[0]).RootElement;
            Assert.AreEqual("snapshot", ledgerEntry.GetProperty("kind").GetString());
            Assert.AreEqual(snapshotFileName, ledgerEntry.GetProperty("file").GetString());
            Assert.AreEqual(originalBytes.LongLength, ledgerEntry.GetProperty("bytes").GetInt64());
            Assert.AreEqual(expectedSha256, ledgerEntry.GetProperty("sha256").GetString());

            // 验证超限 warning 保留 RSI-1 指引并给出可直接复制的 goal_update 调用式样
            var content = json.GetProperty("content").GetString()!;
            StringAssert.Contains(content, "超过读取上限");
            StringAssert.Contains(content, archivePath);
            StringAssert.Contains(content, expectedSha256);
            StringAssert.Contains(content, "search_tools(query=\"goal_update\")");
            StringAssert.Contains(content, "goal_update(archive_trim=true, keep_sections=3)");
            StringAssert.Contains(content, "goal_update(content_base64=\"<UTF-8 内容的 Base64>\")");
            StringAssert.Contains(content, "goal_update(append=\"<新增记录>\")");
            StringAssert.Contains(content, "FINAL-TAIL-MARKER");
        }
        finally
        {
            if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true);
        }
    }

    [TestMethod]
    public async Task ExecuteAsync_SmallGoalAtExactLimit_DoesNotTriggerArchiveOrChangeOutputShape()
    {
        var tmpRoot = Path.Combine(Path.GetTempPath(), "pudding-goalread-small-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var paths = PuddingDataPaths.FromRoot(tmpRoot);
            var agentId = "agent-small";
            var agentDir = paths.AgentInstanceRoot(agentId);
            Directory.CreateDirectory(agentDir);
            var goalPath = Path.Combine(agentDir, "goal.md");

            // 恰好等于 16KB 上限（不超限）
            var exactLimitText = new string('S', GoalReadTool.ReadLimitBytes);
            File.WriteAllBytes(goalPath, new UTF8Encoding(false).GetBytes(exactLimitText));

            var tool = new GoalReadTool(paths, NullLogger<GoalReadTool>.Instance);
            var result = await tool.ExecuteAsync(new ToolExecutionRequest
            {
                ToolCallId = "call-small",
                ArgumentsJson = "{}",
                Context = new ToolExecutionContext
                {
                    WorkspaceId = "ws-1",
                    SessionId = "session-1",
                    AgentInstanceId = agentId,
                },
            });

            Assert.IsTrue(result.Success, result.Error);
            var json = JsonDocument.Parse(result.Output!).RootElement;
            Assert.AreEqual("ok", json.GetProperty("status").GetString());
            Assert.IsFalse(json.GetProperty("truncated").GetBoolean());
            Assert.AreEqual(exactLimitText, json.GetProperty("content").GetString());
            Assert.IsFalse(json.TryGetProperty("archive_path", out _), "未超限时不得改变既有返回字段");
            Assert.IsFalse(json.TryGetProperty("archive_sha256", out _), "未超限时不得改变既有返回字段");

            var archiveDir = Path.Combine(paths.AgentInstanceMemoryRoot(agentId), "archives", "goal-md");
            Assert.IsFalse(Directory.Exists(archiveDir), "小 goal.md 不得触发归档或创建 archives 目录");
        }
        finally
        {
            if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true);
        }
    }

    [TestMethod]
    public void ReadWithSizeLimitAndArchive_AppendOnlyAndDeduplicatesSameSha256()
    {
        var tmpRoot = Path.Combine(Path.GetTempPath(), "pudding-goalread-appendonly-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(tmpRoot);
            var goalPath = Path.Combine(tmpRoot, "goal.md");
            var archiveDir = Path.Combine(tmpRoot, "memory", "archives", "goal-md");
            var fixedNow = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

            var v1Bytes = new UTF8Encoding(false).GetBytes(new string('A', GoalReadTool.ReadLimitBytes + 512) + "\nv1-end\n");
            File.WriteAllBytes(goalPath, v1Bytes);

            // 第一次超限读取：写首份快照
            var first = GoalReadTool.ReadWithSizeLimitAndArchive(goalPath, archiveDir, "memory/archives/goal-md", null, fixedNow);
            Assert.IsTrue(first.Truncated);
            Assert.IsNotNull(first.Snapshot);
            Assert.IsFalse(first.Snapshot.ReusedExisting);

            // 同内容再次读取：复用已校验快照，不制造重复大文件
            var second = GoalReadTool.ReadWithSizeLimitAndArchive(goalPath, archiveDir, "memory/archives/goal-md", null, fixedNow);
            Assert.IsTrue(second.Truncated);
            Assert.IsNotNull(second.Snapshot);
            Assert.IsTrue(second.Snapshot.ReusedExisting);
            Assert.AreEqual(first.Snapshot.FileName, second.Snapshot.FileName);
            Assert.HasCount(1, Directory.GetFiles(archiveDir, "*-goal*.md"));

            // 内容变动后同秒再读：append-only 新建后缀快照，绝不覆盖 v1
            var v2Bytes = new UTF8Encoding(false).GetBytes(new string('B', GoalReadTool.ReadLimitBytes + 512) + "\nv2-end\n");
            File.WriteAllBytes(goalPath, v2Bytes);
            var third = GoalReadTool.ReadWithSizeLimitAndArchive(goalPath, archiveDir, "memory/archives/goal-md", null, fixedNow);
            Assert.IsTrue(third.Truncated);
            Assert.IsNotNull(third.Snapshot);
            Assert.IsFalse(third.Snapshot.ReusedExisting);
            Assert.AreNotEqual(first.Snapshot.FileName, third.Snapshot.FileName);

            Assert.HasCount(2, Directory.GetFiles(archiveDir, "*-goal*.md"));
            CollectionAssert.AreEqual(v1Bytes, File.ReadAllBytes(first.Snapshot.FullPath), "旧快照不得被覆盖");
            CollectionAssert.AreEqual(v2Bytes, File.ReadAllBytes(third.Snapshot.FullPath), "新快照应逐位一致");

            var ledgerLines = File.ReadAllLines(Path.Combine(archiveDir, GoalArchiveLedger.LedgerFileName), Encoding.UTF8);
            Assert.HasCount(2, ledgerLines);
            Assert.AreEqual(first.Snapshot.Sha256, JsonDocument.Parse(ledgerLines[0]).RootElement.GetProperty("sha256").GetString());
            Assert.AreEqual(third.Snapshot.Sha256, JsonDocument.Parse(ledgerLines[1]).RootElement.GetProperty("sha256").GetString());
        }
        finally
        {
            if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true);
        }
    }

    [TestMethod]
    public async Task ExecuteAsync_WorkspaceFallbackOversizedGoal_ArchivesUnderWorkspaceMemory()
    {
        var tmpRoot = Path.Combine(Path.GetTempPath(), "pudding-goalread-ws-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var paths = PuddingDataPaths.FromRoot(tmpRoot);
            var wsDir = paths.WorkspaceRoot("ws-fallback");
            Directory.CreateDirectory(wsDir);
            var goalPath = Path.Combine(wsDir, "goal.md");
            var originalBytes = new UTF8Encoding(false).GetBytes(new string('W', GoalReadTool.ReadLimitBytes + 256) + "\nws-tail\n");
            File.WriteAllBytes(goalPath, originalBytes);

            var tool = new GoalReadTool(paths, NullLogger<GoalReadTool>.Instance);
            var result = await tool.ExecuteAsync(new ToolExecutionRequest
            {
                ToolCallId = "call-ws",
                ArgumentsJson = "{}",
                Context = new ToolExecutionContext
                {
                    WorkspaceId = "ws-fallback",
                    SessionId = "session-1",
                    AgentInstanceId = "",
                },
            });

            Assert.IsTrue(result.Success, result.Error);
            var json = JsonDocument.Parse(result.Output!).RootElement;
            Assert.IsTrue(json.GetProperty("truncated").GetBoolean());
            StringAssert.StartsWith(json.GetProperty("archive_path").GetString()!, "workspaces/ws-fallback/memory/archives/goal-md/");

            var archiveDir = Path.Combine(wsDir, "memory", "archives", "goal-md");
            var snapshotFiles = Directory.GetFiles(archiveDir, "*-goal.md");
            Assert.HasCount(1, snapshotFiles);
            CollectionAssert.AreEqual(originalBytes, File.ReadAllBytes(snapshotFiles[0]));
        }
        finally
        {
            if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true);
        }
    }
}
