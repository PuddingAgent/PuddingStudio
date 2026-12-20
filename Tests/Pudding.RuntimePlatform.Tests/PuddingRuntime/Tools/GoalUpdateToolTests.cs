using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Tools;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntimeTests.Tools;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class GoalUpdateToolTests
{
    [TestMethod]
    public async Task ExecuteCore_AppendSmall_NoSizeWarning()
    {
        // Arrange
        var tmpRoot = Path.Combine(Path.GetTempPath(), "pudding-goal-test-" + Guid.NewGuid().ToString("N")[..8]);
        var paths = PuddingDataPaths.FromRoot(tmpRoot);
        var tool = new GoalUpdateTool(paths, NullLogger<GoalUpdateTool>.Instance);
        var context = new ToolExecutionContext
        {
            WorkspaceId = "ws-1",
            SessionId = "session-1",
            AgentInstanceId = "agent-a",
        };
        try
        {
            // Act: append a small entry
            var result = await tool.ExecuteAsync(new ToolExecutionRequest
            {
                ToolCallId = "call-1",
                ArgumentsJson = """{"append":"hello world"}""",
                Context = context,
            });

            // Assert
            Assert.IsTrue(result.Success, result.Error);
            Assert.IsNotNull(result.Output);
            var json = JsonDocument.Parse(result.Output).RootElement;
            Assert.AreEqual("ok", json.GetProperty("status").GetString());
            Assert.AreEqual("append", json.GetProperty("mode").GetString());
            // size_warning should be null (not present or null)
            if (json.TryGetProperty("size_warning", out var warningProp))
            {
                Assert.AreEqual(JsonValueKind.Null, warningProp.ValueKind);
            }
        }
        finally
        {
            if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true);
        }
    }

    [TestMethod]
    public async Task ExecuteCore_OverrideExceedsLimit_AddsSizeWarning()
    {
        // Arrange
        var tmpRoot = Path.Combine(Path.GetTempPath(), "pudding-goal-test-" + Guid.NewGuid().ToString("N")[..8]);
        var paths = PuddingDataPaths.FromRoot(tmpRoot);
        var tool = new GoalUpdateTool(paths, NullLogger<GoalUpdateTool>.Instance);
        var context = new ToolExecutionContext
        {
            WorkspaceId = "ws-1",
            SessionId = "session-1",
            AgentInstanceId = "agent-a",
        };
        try
        {
            // Create a large content > 32KB
            var largeContent = new string('A', GoalReadTool.WarnLimitBytes + 1024);
            var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(largeContent));

            // Act
            var result = await tool.ExecuteAsync(new ToolExecutionRequest
            {
                ToolCallId = "call-1",
                ArgumentsJson = $"{{\"content_base64\":\"{base64}\"}}",
                Context = context,
            });

            // Assert
            Assert.IsTrue(result.Success, result.Error);
            Assert.IsNotNull(result.Output);
            var json = JsonDocument.Parse(result.Output).RootElement;
            Assert.AreEqual("ok", json.GetProperty("status").GetString());
            Assert.AreEqual("override", json.GetProperty("mode").GetString());
            // size_warning should be present and contain warning text
            var warning = json.GetProperty("size_warning").GetString();
            Assert.IsNotNull(warning);
            StringAssert.Contains(warning, "goal.md 已达");
            StringAssert.Contains(warning, "content_base64");
            StringAssert.Contains(warning, "memory/");
        }
        finally
        {
            if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true);
        }
    }

    [TestMethod]
    public async Task ExecuteCore_AppendCausesExceedLimit_AddsSizeWarning()
    {
        // Arrange
        var tmpRoot = Path.Combine(Path.GetTempPath(), "pudding-goal-test-" + Guid.NewGuid().ToString("N")[..8]);
        var paths = PuddingDataPaths.FromRoot(tmpRoot);
        var tool = new GoalUpdateTool(paths, NullLogger<GoalUpdateTool>.Instance);
        var context = new ToolExecutionContext
        {
            WorkspaceId = "ws-1",
            SessionId = "session-1",
            AgentInstanceId = "agent-a",
        };
        try
        {
            // First, write a file that's already near the limit
            var nearLimitContent = new string('B', GoalReadTool.WarnLimitBytes - 100);
            var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(nearLimitContent));
            await tool.ExecuteAsync(new ToolExecutionRequest
            {
                ToolCallId = "call-1",
                ArgumentsJson = $"{{\"content_base64\":\"{base64}\"}}",
                Context = context,
            });

            // Act: append to push it over the limit
            var appendContent = new string('C', 500);
            var result = await tool.ExecuteAsync(new ToolExecutionRequest
            {
                ToolCallId = "call-2",
                ArgumentsJson = $"{{\"append\":\"{appendContent}\"}}",
                Context = context,
            });

            // Assert
            Assert.IsTrue(result.Success, result.Error);
            var json = JsonDocument.Parse(result.Output!).RootElement;
            var warning = json.GetProperty("size_warning").GetString();
            Assert.IsNotNull(warning);
            StringAssert.Contains(warning, "32");
        }
        finally
        {
            if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true);
        }
    }

    [TestMethod]
    public async Task ExecuteCore_OverrideUnderLimit_NoSizeWarning()
    {
        // Arrange
        var tmpRoot = Path.Combine(Path.GetTempPath(), "pudding-goal-test-" + Guid.NewGuid().ToString("N")[..8]);
        var paths = PuddingDataPaths.FromRoot(tmpRoot);
        var tool = new GoalUpdateTool(paths, NullLogger<GoalUpdateTool>.Instance);
        var context = new ToolExecutionContext
        {
            WorkspaceId = "ws-1",
            SessionId = "session-1",
            AgentInstanceId = "agent-a",
        };
        try
        {
            var smallContent = "a small goal file";
            var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(smallContent));

            // Act
            var result = await tool.ExecuteAsync(new ToolExecutionRequest
            {
                ToolCallId = "call-1",
                ArgumentsJson = $"{{\"content_base64\":\"{base64}\"}}",
                Context = context,
            });

            // Assert
            Assert.IsTrue(result.Success, result.Error);
            var json = JsonDocument.Parse(result.Output!).RootElement;
            // size_warning should be null for small files
            if (json.TryGetProperty("size_warning", out var warningProp))
            {
                Assert.AreEqual(JsonValueKind.Null, warningProp.ValueKind);
            }
        }
        finally
        {
            if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true);
        }
    }

    [TestMethod]
    public async Task ExecuteCore_WorkspaceFallback_SizeWarningWorks()
    {
        // Arrange: no agent instance, only workspace
        var tmpRoot = Path.Combine(Path.GetTempPath(), "pudding-goal-test-" + Guid.NewGuid().ToString("N")[..8]);
        var paths = PuddingDataPaths.FromRoot(tmpRoot);
        var tool = new GoalUpdateTool(paths, NullLogger<GoalUpdateTool>.Instance);
        var context = new ToolExecutionContext
        {
            WorkspaceId = "ws-fallback",
            SessionId = "session-1",
            AgentInstanceId = "agent-a",
        };
        try
        {
            var largeContent = new string('X', GoalReadTool.WarnLimitBytes + 2048);
            var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(largeContent));

            // Act: use workspace fallback path (empty agent instance id)
            var result = await tool.ExecuteAsync(new ToolExecutionRequest
            {
                ToolCallId = "call-1",
                ArgumentsJson = $"{{\"content_base64\":\"{base64}\",\"agent_instance_id\":\"\"}}",
                Context = context,
            });

            // Assert
            Assert.IsTrue(result.Success, result.Error);
            var json = JsonDocument.Parse(result.Output!).RootElement;
            Assert.AreEqual("ok", json.GetProperty("status").GetString());
            var warning = json.GetProperty("size_warning").GetString();
            Assert.IsNotNull(warning);
            StringAssert.Contains(warning, "content_base64");
        }
        finally
        {
            if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true);
        }
    }

    [TestMethod]
    public async Task ExecuteCore_Base64DecodesToNonUtf8Bytes_FailsWithoutWriting()
    {
        // 回归：2026-11-25 goal.md 被写入 1747 处 U+FFFD 而工具回「成功」。
        // 合法 base64 但字节流不是 UTF-8 时必须 fail-closed，而不是用替换字符填补。
        var tmpRoot = Path.Combine(Path.GetTempPath(), "pudding-goal-test-" + Guid.NewGuid().ToString("N")[..8]);
        var paths = PuddingDataPaths.FromRoot(tmpRoot);
        var tool = new GoalUpdateTool(paths, NullLogger<GoalUpdateTool>.Instance);
        var context = new ToolExecutionContext
        {
            WorkspaceId = "ws-1",
            SessionId = "session-1",
            AgentInstanceId = "agent-binary",
        };
        try
        {
            // 0xFF 0xFE 在任何 UTF-8 上下文中都是非法起始字节
            var base64 = Convert.ToBase64String(new byte[] { 0xFF, 0xFE, 0x41 });

            var result = await tool.ExecuteAsync(new ToolExecutionRequest
            {
                ToolCallId = "call-1",
                ArgumentsJson = $"{{\"content_base64\":\"{base64}\"}}",
                Context = context,
            });

            Assert.IsFalse(result.Success, "非 UTF-8 字节应被拒绝");
            StringAssert.Contains(result.Error!, "UTF-8");
            var goalPath = Path.Combine(paths.AgentInstanceRoot("agent-binary"), "goal.md");
            Assert.IsFalse(File.Exists(goalPath), "拒绝时不得落下任何文件");
        }
        finally
        {
            if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true);
        }
    }

    [TestMethod]
    public async Task ExecuteCore_ContentWithReplacementChar_FailsWithoutWriting()
    {
        // 回归：即使字节流是合法 UTF-8，内容里已经含 U+FFFD 也说明上游已坏，不能写进 goal.md。
        var tmpRoot = Path.Combine(Path.GetTempPath(), "pudding-goal-test-" + Guid.NewGuid().ToString("N")[..8]);
        var paths = PuddingDataPaths.FromRoot(tmpRoot);
        var tool = new GoalUpdateTool(paths, NullLogger<GoalUpdateTool>.Instance);
        var context = new ToolExecutionContext
        {
            WorkspaceId = "ws-1",
            SessionId = "session-1",
            AgentInstanceId = "agent-poisoned",
        };
        try
        {
            var poisoned = "# goal\n\n这一段已经被损��了\n";
            var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(poisoned));

            var result = await tool.ExecuteAsync(new ToolExecutionRequest
            {
                ToolCallId = "call-1",
                ArgumentsJson = $"{{\"content_base64\":\"{base64}\"}}",
                Context = context,
            });

            Assert.IsFalse(result.Success, "含 U+FFFD 的内容应被拒绝");
            StringAssert.Contains(result.Error!, "U+FFFD");
            var goalPath = Path.Combine(paths.AgentInstanceRoot("agent-poisoned"), "goal.md");
            Assert.IsFalse(File.Exists(goalPath), "拒绝时不得落下任何文件");
        }
        finally
        {
            if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true);
        }
    }

    [TestMethod]
    public async Task ExecuteCore_Override_WritesBytesWithoutBomAndExactContent()
    {
        // 回归：Encoding.UTF8 静态实例会写 BOM，而 goal.md 约定禁 BOM。
        var tmpRoot = Path.Combine(Path.GetTempPath(), "pudding-goal-test-" + Guid.NewGuid().ToString("N")[..8]);
        var paths = PuddingDataPaths.FromRoot(tmpRoot);
        var tool = new GoalUpdateTool(paths, NullLogger<GoalUpdateTool>.Instance);
        var context = new ToolExecutionContext
        {
            WorkspaceId = "ws-1",
            SessionId = "session-1",
            AgentInstanceId = "agent-bom",
        };
        try
        {
            const string body = "# goal\n\n中文内容，含 ASCII `code`。\n";
            var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(body));

            var result = await tool.ExecuteAsync(new ToolExecutionRequest
            {
                ToolCallId = "call-1",
                ArgumentsJson = $"{{\"content_base64\":\"{base64}\"}}",
                Context = context,
            });

            Assert.IsTrue(result.Success, result.Error);

            var goalPath = Path.Combine(paths.AgentInstanceRoot("agent-bom"), "goal.md");
            var bytes = File.ReadAllBytes(goalPath);

            Assert.IsFalse(
                bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF,
                "goal.md 不得带 UTF-8 BOM");
            CollectionAssert.AreEqual(
                new UTF8Encoding(false).GetBytes(body), bytes,
                "磁盘字节应与内容逐字节一致（无 BOM、无额外行尾）");
        }
        finally
        {
            if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true);
        }
    }

    // ═══════════════════════════════════════
    // append 不得损失性解码旧文件（P1-4）
    // ═══════════════════════════════════════

    [TestMethod]
    public async Task ExecuteCore_AppendOnCorruptExistingFile_FailsAndKeepsOriginalBytes()
    {
        // 回归（2026-11-25 隔离实验）：新输入有严格校验，但 append 仍用 File.ReadAllText
        // 读旧 goal.md——宽松解码把旧的 0xFF 永久换成 U+FFFD 再整文件写回，工具回执成功。
        // 一次 append 就把损坏固化下来，而且此后每次读到的都是「合法但不真」的内容。
        var tmpRoot = Path.Combine(Path.GetTempPath(), "pudding-goal-test-" + Guid.NewGuid().ToString("N")[..8]);
        var paths = PuddingDataPaths.FromRoot(tmpRoot);
        var tool = new GoalUpdateTool(paths, NullLogger<GoalUpdateTool>.Instance);
        var context = new ToolExecutionContext
        {
            WorkspaceId = "ws-1",
            SessionId = "session-1",
            AgentInstanceId = "agent-corrupt",
        };
        try
        {
            var goalPath = Path.Combine(paths.AgentInstanceRoot("agent-corrupt"), "goal.md");
            Directory.CreateDirectory(Path.GetDirectoryName(goalPath)!);
            // 合法 UTF-8 前缀 + 非法字节 0xFF：只看前两百字难以看出异常，正是它危险的地方。
            var original = new byte[] { 0x23, 0x20, 0x67, 0x6F, 0x61, 0x6C, 0x0A, 0xFF, 0x0A };
            File.WriteAllBytes(goalPath, original);

            var result = await tool.ExecuteAsync(new ToolExecutionRequest
            {
                ToolCallId = "call-1",
                ArgumentsJson = "{\"append\":\"new line\"}",
                Context = context,
            });

            Assert.IsFalse(result.Success, "旧文件含非法字节时 append 必须失败，不能静默改写");
            CollectionAssert.AreEqual(original, File.ReadAllBytes(goalPath),
                "拒绝时必须保留原字节：一份还能救的文件不应在失败时变得更坏");
        }
        finally
        {
            if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true);
        }
    }

    [TestMethod]
    public async Task ExecuteCore_Override_RepairsCorruptFile()
    {
        // 正向对照：append 拒绝退化了文件，override 必须是**唯一出路**。
        // 若 override 也去解析旧内容，这份文件就再也救不回来了。
        var tmpRoot = Path.Combine(Path.GetTempPath(), "pudding-goal-test-" + Guid.NewGuid().ToString("N")[..8]);
        var paths = PuddingDataPaths.FromRoot(tmpRoot);
        var tool = new GoalUpdateTool(paths, NullLogger<GoalUpdateTool>.Instance);
        var context = new ToolExecutionContext
        {
            WorkspaceId = "ws-1",
            SessionId = "session-1",
            AgentInstanceId = "agent-repair",
        };
        try
        {
            var goalPath = Path.Combine(paths.AgentInstanceRoot("agent-repair"), "goal.md");
            Directory.CreateDirectory(Path.GetDirectoryName(goalPath)!);
            File.WriteAllBytes(goalPath, new byte[] { 0x23, 0xFF, 0x0A });

            const string body = "# goal\n\n修好了\n";
            var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(body));

            var result = await tool.ExecuteAsync(new ToolExecutionRequest
            {
                ToolCallId = "call-1",
                ArgumentsJson = $"{{\"content_base64\":\"{base64}\"}}",
                Context = context,
            });

            Assert.IsTrue(result.Success, result.Error);
            CollectionAssert.AreEqual(
                new UTF8Encoding(false).GetBytes(body), File.ReadAllBytes(goalPath),
                "override 必须能用有效内容整体替换掉已损坏的文件");
        }
        finally
        {
            if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true);
        }
    }

    // ═══════════════════════════════════════
    // archive_trim：归档旧「状态 20xx」段并保留最近 N 节
    // ═══════════════════════════════════════

    [TestMethod]
    public async Task ExecuteCore_ArchiveTrim_MovesOldStatusSectionsToArchiveAndKeepsRecentN()
    {
        var tmpRoot = Path.Combine(Path.GetTempPath(), "pudding-goal-trim-" + Guid.NewGuid().ToString("N")[..8]);
        var paths = PuddingDataPaths.FromRoot(tmpRoot);
        var tool = new GoalUpdateTool(paths, NullLogger<GoalUpdateTool>.Instance);
        var context = new ToolExecutionContext
        {
            WorkspaceId = "ws-1",
            SessionId = "session-1",
            AgentInstanceId = "agent-trim",
        };
        try
        {
            var goalPath = Path.Combine(paths.AgentInstanceRoot("agent-trim"), "goal.md");
            Directory.CreateDirectory(Path.GetDirectoryName(goalPath)!);

            const string preamble = "# 目标总览\n\n核心原则：保持幂等与可审计。\n\n";
            const string sec1 = "## 状态 2026-12-14\n第一天进度。\n\n### 细节子项\n子项正文必须随父段一起归档。\n\n";
            const string sec2 = "## 状态 2026-12-15\n第二天进度。\n\n";
            const string sec3 = "## 状态 2026-12-16\n第三天进度。\n\n";
            const string sec4 = "## 状态 2026-12-17\n第四天进度（应保留）。\n\n";
            const string sec5 = "## 状态 2026-12-18\n第五天进度（应保留）。\n\n";
            const string trailing = "## 长期约束\n不得删除此节。\n";

            var originalText = preamble + sec1 + sec2 + sec3 + sec4 + sec5 + trailing;
            var originalBytes = new UTF8Encoding(false).GetBytes(originalText);
            var expectedSourceSha = Convert.ToHexString(SHA256.HashData(originalBytes));
            File.WriteAllBytes(goalPath, originalBytes);

            var result = await tool.ExecuteAsync(new ToolExecutionRequest
            {
                ToolCallId = "call-trim",
                ArgumentsJson = """{"archive_trim":true,"keep_sections":2}""",
                Context = context,
            });

            Assert.IsTrue(result.Success, result.Error);
            var json = JsonDocument.Parse(result.Output!).RootElement;
            Assert.AreEqual("ok", json.GetProperty("status").GetString());
            Assert.AreEqual("archive_trim", json.GetProperty("mode").GetString());
            Assert.IsTrue(json.GetProperty("trimmed").GetBoolean());
            Assert.AreEqual(5, json.GetProperty("sections_total").GetInt32());
            Assert.AreEqual(3, json.GetProperty("sections_archived").GetInt32());
            Assert.AreEqual(2, json.GetProperty("sections_kept").GetInt32());
            Assert.AreEqual(expectedSourceSha, json.GetProperty("source_sha256").GetString());

            // 检查重写后的 goal.md：保留文件头 + 最近 2 节 + 尾部非状态段，无 BOM
            var newBytes = File.ReadAllBytes(goalPath);
            Assert.IsFalse(newBytes.Length >= 3 && newBytes[0] == 0xEF && newBytes[1] == 0xBB && newBytes[2] == 0xBF);
            var newText = new UTF8Encoding(false).GetString(newBytes);
            Assert.AreEqual(preamble + sec4 + sec5 + trailing, newText);

            // 检查归档段文件：逐字搬移 + 元数据头 SHA-256 实测一致
            var archiveDir = Path.Combine(paths.AgentInstanceMemoryRoot("agent-trim"), "archives", "goal-md");
            var segmentFiles = Directory.GetFiles(archiveDir, "*-goal-segment.md");
            Assert.HasCount(1, segmentFiles);

            var archiveFileBytes = File.ReadAllBytes(segmentFiles[0]);
            var measuredArchiveFileSha = Convert.ToHexString(SHA256.HashData(archiveFileBytes));
            Assert.AreEqual(measuredArchiveFileSha, json.GetProperty("archive_sha256").GetString());

            var archiveFileText = new UTF8Encoding(false).GetString(archiveFileBytes);
            var endHeaderMarker = "-->\n";
            var markerIdx = archiveFileText.IndexOf(endHeaderMarker, StringComparison.Ordinal);
            Assert.IsGreaterThan(0, markerIdx, "段归档必须包含元数据注释头");
            var headerText = archiveFileText[..(markerIdx + endHeaderMarker.Length)];
            var archivedBody = archiveFileText[(markerIdx + endHeaderMarker.Length)..];

            var expectedSegmentBody = sec1 + sec2 + sec3;
            var expectedSegmentSha = Convert.ToHexString(SHA256.HashData(new UTF8Encoding(false).GetBytes(expectedSegmentBody)));
            Assert.AreEqual(expectedSegmentBody, archivedBody, "归档正文必须与原文件对应切片逐字相等");
            Assert.AreEqual(expectedSegmentSha, json.GetProperty("segment_sha256").GetString());
            StringAssert.Contains(headerText, expectedSourceSha);
            StringAssert.Contains(headerText, expectedSegmentSha);

            // 检查 append-only 账本
            var ledgerLines = File.ReadAllLines(Path.Combine(archiveDir, GoalArchiveLedger.LedgerFileName), Encoding.UTF8);
            Assert.HasCount(1, ledgerLines);
            var ledgerEntry = JsonDocument.Parse(ledgerLines[0]).RootElement;
            Assert.AreEqual("segment", ledgerEntry.GetProperty("kind").GetString());
            Assert.AreEqual(measuredArchiveFileSha, ledgerEntry.GetProperty("sha256").GetString());
            Assert.AreEqual(expectedSegmentSha, ledgerEntry.GetProperty("segment_sha256").GetString());
            Assert.AreEqual(expectedSourceSha, ledgerEntry.GetProperty("source_sha256").GetString());
            Assert.AreEqual(3, ledgerEntry.GetProperty("sections_archived").GetInt32());
            Assert.AreEqual(2, ledgerEntry.GetProperty("sections_kept").GetInt32());
        }
        finally
        {
            if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true);
        }
    }

    [TestMethod]
    public async Task ExecuteCore_ArchiveTrim_WithinKeepSectionsAndCodeFenceIgnored_NoOp()
    {
        var tmpRoot = Path.Combine(Path.GetTempPath(), "pudding-goal-trim-noop-" + Guid.NewGuid().ToString("N")[..8]);
        var paths = PuddingDataPaths.FromRoot(tmpRoot);
        var tool = new GoalUpdateTool(paths, NullLogger<GoalUpdateTool>.Instance);
        var context = new ToolExecutionContext
        {
            WorkspaceId = "ws-1",
            SessionId = "session-1",
            AgentInstanceId = "agent-noop",
        };
        try
        {
            var goalPath = Path.Combine(paths.AgentInstanceRoot("agent-noop"), "goal.md");
            Directory.CreateDirectory(Path.GetDirectoryName(goalPath)!);

            const string originalText =
                "# 目标\n\n"
                + "## 状态 2026-12-17\n说明：\n```markdown\n## 状态 2026-12-01\n示例标题不应计入\n## 状态 2026-12-02\n示例\n```\n\n"
                + "## 状态 2026-12-18\n最新状态。\n";
            var originalBytes = new UTF8Encoding(false).GetBytes(originalText);
            File.WriteAllBytes(goalPath, originalBytes);

            var result = await tool.ExecuteAsync(new ToolExecutionRequest
            {
                ToolCallId = "call-trim-noop",
                ArgumentsJson = """{"archive_trim":true,"keep_sections":2}""",
                Context = context,
            });

            Assert.IsTrue(result.Success, result.Error);
            var json = JsonDocument.Parse(result.Output!).RootElement;
            Assert.IsFalse(json.GetProperty("trimmed").GetBoolean());
            Assert.AreEqual(2, json.GetProperty("sections_total").GetInt32());
            Assert.AreEqual(0, json.GetProperty("sections_archived").GetInt32());
            Assert.AreEqual(2, json.GetProperty("sections_kept").GetInt32());
            CollectionAssert.AreEqual(originalBytes, File.ReadAllBytes(goalPath));

            var archiveDir = Path.Combine(paths.AgentInstanceMemoryRoot("agent-noop"), "archives", "goal-md");
            Assert.IsFalse(Directory.Exists(archiveDir), "无需裁剪时不得创建归档目录");
        }
        finally
        {
            if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true);
        }
    }

    [TestMethod]
    public async Task ExecuteCore_ArchiveTrim_InvalidArgsAndCorruptExistingFile_FailClosed()
    {
        var tmpRoot = Path.Combine(Path.GetTempPath(), "pudding-goal-trim-err-" + Guid.NewGuid().ToString("N")[..8]);
        var paths = PuddingDataPaths.FromRoot(tmpRoot);
        var tool = new GoalUpdateTool(paths, NullLogger<GoalUpdateTool>.Instance);
        var context = new ToolExecutionContext
        {
            WorkspaceId = "ws-1",
            SessionId = "session-1",
            AgentInstanceId = "agent-trim-err",
        };
        try
        {
            // 1. archive_trim 与 append 互斥
            var conflict = await tool.ExecuteAsync(new ToolExecutionRequest
            {
                ToolCallId = "call-1",
                ArgumentsJson = """{"archive_trim":true,"append":"x"}""",
                Context = context,
            });
            Assert.IsFalse(conflict.Success);

            // 2. keep_sections < 1 拒绝
            var badKeep = await tool.ExecuteAsync(new ToolExecutionRequest
            {
                ToolCallId = "call-2",
                ArgumentsJson = """{"archive_trim":true,"keep_sections":0}""",
                Context = context,
            });
            Assert.IsFalse(badKeep.Success);

            // 3. 文件不存在拒绝
            var missing = await tool.ExecuteAsync(new ToolExecutionRequest
            {
                ToolCallId = "call-3",
                ArgumentsJson = """{"archive_trim":true}""",
                Context = context,
            });
            Assert.IsFalse(missing.Success);

            // 4. 损坏的 UTF-8 原文件：fail-closed 且保留原字节
            var goalPath = Path.Combine(paths.AgentInstanceRoot("agent-trim-err"), "goal.md");
            Directory.CreateDirectory(Path.GetDirectoryName(goalPath)!);
            var corruptBytes = new byte[] { 0x23, 0x20, 0x67, 0x6F, 0x61, 0x6C, 0x0A, 0xFF, 0x0A };
            File.WriteAllBytes(goalPath, corruptBytes);

            var corruptRes = await tool.ExecuteAsync(new ToolExecutionRequest
            {
                ToolCallId = "call-4",
                ArgumentsJson = """{"archive_trim":true,"keep_sections":1}""",
                Context = context,
            });
            Assert.IsFalse(corruptRes.Success);
            CollectionAssert.AreEqual(corruptBytes, File.ReadAllBytes(goalPath));
        }
        finally
        {
            if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true);
        }
    }

    [TestMethod]
    public async Task EndToEnd_OversizedGoalReadSnapshots_ThenArchiveTrimShrinksBelowLimit()
    {
        var tmpRoot = Path.Combine(Path.GetTempPath(), "pudding-goal-e2e-" + Guid.NewGuid().ToString("N")[..8]);
        var paths = PuddingDataPaths.FromRoot(tmpRoot);
        var readTool = new GoalReadTool(paths, NullLogger<GoalReadTool>.Instance);
        var updateTool = new GoalUpdateTool(paths, NullLogger<GoalUpdateTool>.Instance);
        var context = new ToolExecutionContext
        {
            WorkspaceId = "ws-1",
            SessionId = "session-1",
            AgentInstanceId = "agent-e2e",
        };
        try
        {
            var goalPath = Path.Combine(paths.AgentInstanceRoot("agent-e2e"), "goal.md");
            Directory.CreateDirectory(Path.GetDirectoryName(goalPath)!);

            var sb = new StringBuilder();
            sb.Append("# 目标\n\n");
            for (var day = 1; day <= 10; day++)
            {
                sb.Append($"## 状态 2026-12-{day:D2}\n");
                sb.Append(new string('Z', 2200));
                sb.Append('\n');
            }

            var originalBytes = new UTF8Encoding(false).GetBytes(sb.ToString());
            Assert.IsGreaterThan(GoalReadTool.ReadLimitBytes, originalBytes.Length);
            File.WriteAllBytes(goalPath, originalBytes);

            // 1) goal_read 检测超限 -> 自动全量快照
            var read1 = await readTool.ExecuteAsync(new ToolExecutionRequest
            {
                ToolCallId = "r1",
                ArgumentsJson = "{}",
                Context = context,
            });
            Assert.IsTrue(read1.Success, read1.Error);
            var read1Json = JsonDocument.Parse(read1.Output!).RootElement;
            Assert.IsTrue(read1Json.GetProperty("truncated").GetBoolean());
            Assert.IsNotNull(read1Json.GetProperty("archive_path").GetString());

            // 2) goal_update(archive_trim=true, keep_sections=2) -> 归档旧 8 节，goal.md 瘦身到 16KB 以下
            var trim = await updateTool.ExecuteAsync(new ToolExecutionRequest
            {
                ToolCallId = "u1",
                ArgumentsJson = """{"archive_trim":true,"keep_sections":2}""",
                Context = context,
            });
            Assert.IsTrue(trim.Success, trim.Error);
            var trimJson = JsonDocument.Parse(trim.Output!).RootElement;
            Assert.IsTrue(trimJson.GetProperty("trimmed").GetBoolean());
            Assert.AreEqual(8, trimJson.GetProperty("sections_archived").GetInt32());
            Assert.AreEqual(2, trimJson.GetProperty("sections_kept").GetInt32());

            // 3) 再次 goal_read -> 不再超限、不产生新快照
            var read2 = await readTool.ExecuteAsync(new ToolExecutionRequest
            {
                ToolCallId = "r2",
                ArgumentsJson = "{}",
                Context = context,
            });
            Assert.IsTrue(read2.Success, read2.Error);
            var read2Json = JsonDocument.Parse(read2.Output!).RootElement;
            Assert.IsFalse(read2Json.GetProperty("truncated").GetBoolean());
            Assert.IsFalse(read2Json.TryGetProperty("archive_path", out _));
            StringAssert.Contains(read2Json.GetProperty("content").GetString()!, "## 状态 2026-12-10");

            // 4) 账本 append-only：先 snapshot 后 segment 两条都在
            var archiveDir = Path.Combine(paths.AgentInstanceMemoryRoot("agent-e2e"), "archives", "goal-md");
            var ledgerLines = File.ReadAllLines(Path.Combine(archiveDir, GoalArchiveLedger.LedgerFileName), Encoding.UTF8);
            Assert.HasCount(2, ledgerLines);
            Assert.AreEqual("snapshot", JsonDocument.Parse(ledgerLines[0]).RootElement.GetProperty("kind").GetString());
            Assert.AreEqual("segment", JsonDocument.Parse(ledgerLines[1]).RootElement.GetProperty("kind").GetString());
        }
        finally
        {
            if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true);
        }
    }
}
