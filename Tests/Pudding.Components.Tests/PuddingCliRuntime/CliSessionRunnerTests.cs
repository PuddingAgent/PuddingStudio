using System.Text;
using Microsoft.Data.Sqlite;
using PuddingAgentHub.Contracts;
using PuddingAgentRuntimeBridge;
using PuddingCliRuntime;

namespace PuddingCliRuntimeTests;

[TestClass]
[TestCategory("Component.PuddingCliRuntime")]
[TestCategory("Domain.Foundation")]
public sealed class CliSessionRunnerTests
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "studio-session-" + Guid.NewGuid().ToString("N"));
    private sealed class SessionTestClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.Parse("2026-12-10T23:59:00+08:00");
        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    }
    private readonly SessionTestClock clock = new();
    private readonly List<(CliDriverSession Session, string Prompt)> calls = [];
    private readonly List<CliHistoryWindow> windows = [];
    private CliSessionInput Input(string id, string text = "你好") => new(new(new("空间", "acct", "agent"), "chat", id, 1,
        HubMode.Standalone, "助手", root, HubPermissions.Discover | HubPermissions.ReadInbox, ["乙", "甲"], DateTimeOffset.MaxValue, 4, 8),
        id, text, new("dsh", "v1"));
    private Task<CliHistory> History(CliHistoryWindow window, CancellationToken ct)
    {
        windows.Add(window);
        return Task.FromResult(new CliHistory(window, [], null));
    }
    private Task<CliNativeAnswer> Native(CliDriverSession session, string prompt, CancellationToken ct)
    {
        calls.Add((session, prompt));
        return Task.FromResult(new CliNativeAnswer(session.Handle ?? Guid.NewGuid().ToString("N"), "答复",
            new(100, 10, 50, 0, 1, 10)));
    }
    private Task<CliSessionReply> Run(CliSessionInput input) => new CliSessionRunner(root, clock).RunAsync(input, History, Native, default);
    [TestCleanup] public void Cleanup() { if (Directory.Exists(root)) Directory.Delete(root, true); }

    [TestMethod]
    public async Task MaintenanceHonorsBothRetentionWindowsAndActiveLeases()
    {
        clock.Now = DateTimeOffset.UtcNow;
        await Run(Input("peer") with { Temporary = true });
        var peer = Directory.GetParent(calls.Last().Session.StateDirectory)!.FullName;
        await Run(Input("main"));
        var main = Directory.GetParent(calls.Last().Session.StateDirectory)!.FullName;
        Assert.AreEqual(0, CliSessionMaintenance.Collect(root, clock.Now.AddHours(23), default).Removed);
        using (File.Open(Path.Combine(peer, "session.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.AreEqual(0, CliSessionMaintenance.Collect(root, clock.Now.AddDays(2), default).Removed);
        Assert.AreEqual(1, CliSessionMaintenance.Collect(root, clock.Now.AddDays(2), default).Removed);
        Assert.IsFalse(Directory.Exists(peer));
        Assert.IsTrue(Directory.Exists(main));
        var material = Path.Combine(main, "keep.pdf");
        File.WriteAllText(material, "user");
        Assert.AreEqual(0, CliSessionMaintenance.Collect(root, clock.Now.AddDays(8), default).Removed);
        Assert.IsTrue(File.Exists(material));
        File.Delete(material);
        Assert.AreEqual(1, CliSessionMaintenance.Collect(root, clock.Now.AddDays(8), default).Removed);
        Assert.IsFalse(Directory.Exists(main));
    }

    [TestMethod]
    public async Task MaintenanceRejectsForeignGenerationsAndMaterialsInsideNativeState()
    {
        clock.Now = DateTimeOffset.UtcNow;
        var future = clock.Now.AddDays(12);
        await Run(Input("main"));
        var generation = calls.Single().Session.StateDirectory;
        var binding = Directory.GetParent(generation)!.FullName;
        var extra = Directory.CreateDirectory(Path.Combine(binding, Guid.NewGuid().ToString("N")));
        Assert.AreEqual(0, CliSessionMaintenance.Collect(root, future, default).Removed);
        extra.Delete();
        var material = Path.Combine(generation, "document.pdf");
        File.WriteAllText(material, "keep");
        Assert.AreEqual(0, CliSessionMaintenance.Collect(root, future, default).Removed);
        Assert.AreEqual("keep", File.ReadAllText(material));
        File.Delete(material);
        await Run(Input("new") with { NewSession = true });
        Assert.AreNotEqual(generation, calls.Last().Session.StateDirectory);
        Assert.AreEqual(1, CliSessionMaintenance.Collect(root, future, default).Removed);
    }

    [TestMethod]
    public async Task MaintenanceLeavesPendingRecoveryAndNativeHandlesAlone()
    {
        clock.Now = DateTimeOffset.UtcNow;
        var future = clock.Now.AddDays(9);
        await Assert.ThrowsExactlyAsync<IOException>(() => new CliSessionRunner(root, clock).RunAsync(
            Input("pending") with { Temporary = true }, History, (session, _, _) =>
            {
                Assert.AreEqual(0, CliSessionMaintenance.Collect(root, future, default).Removed);
                throw new IOException("interrupted");
            }, default));
        await Run(Input("main"));
        var path = Path.Combine(calls.Single().Session.StateDirectory, "logs_2.sqlite");
        using (File.Open(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            Assert.AreEqual(0, CliSessionMaintenance.Collect(root, future, default).Removed);
        Assert.HasCount(2, Directory.GetDirectories(root));
        Assert.AreEqual(1, CliSessionMaintenance.Collect(root, future, default).Removed);
        Assert.HasCount(1, Directory.GetDirectories(root));
    }

    [TestMethod]
    [DataRow("state_5.sqlite")]
    [DataRow("local.db")]
    public async Task MaintenanceTruncatesIdleNativeWalWithoutLosingCommittedRecords(string name)
    {
        clock.Now = DateTimeOffset.UtcNow;
        await Run(Input("main"));
        var target = Path.Combine(calls.Single().Session.StateDirectory, name);
        var source = Path.Combine(root, "fixture.sqlite");
        using (var writer = new SqliteConnection($"Data Source={source};Pooling=false"))
        {
            writer.Open();
            using var command = writer.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE example(n); INSERT INTO example VALUES(42)";
            command.ExecuteNonQuery();
            File.Copy(source, target);
            File.Copy(source + "-wal", target + "-wal");
        }
        Assert.IsGreaterThan(0L, new FileInfo(target + "-wal").Length);
        using (File.OpenRead(target + "-wal"))
            Assert.AreEqual(0, CliSessionMaintenance.Collect(root, clock.Now.AddDays(1), default).Checkpointed);
        var result = CliSessionMaintenance.Collect(root, clock.Now.AddDays(1), default);
        Assert.AreEqual(1, result.Checkpointed);
        Assert.AreEqual(0, result.Removed);
        Assert.IsTrue(!File.Exists(target + "-wal") || new FileInfo(target + "-wal").Length == 0);
        using var read = new SqliteConnection($"Data Source={target};Pooling=false;Mode=ReadOnly");
        read.Open();
        using var query = read.CreateCommand();
        query.CommandText = "SELECT n FROM example";
        Assert.AreEqual(42L, query.ExecuteScalar());
    }

    [TestMethod]
    public async Task InboxBriefResumesTheBoundThreadAndIsNotReplayedOnReceiptRecovery()
    {
        await Run(Input("first"));
        var confirmed = 0;
        var second = Input("second") with { PendingInterjections = new(
            [new("id", "甲", "check", null)], () => { confirmed++; return Task.CompletedTask; }) };
        await Run(second);
        Assert.IsNotNull(calls.Last().Session.Handle);
        Assert.Contains("pending_interjections", calls.Last().Prompt);
        Assert.Contains("peer_agent", calls.Last().Prompt);
        await Run(second with { PendingInterjections = null });
        Assert.AreEqual(1, confirmed);
        Assert.HasCount(2, calls);
    }

    [TestMethod]
    public async Task ImageIdentityParticipatesInRecoveryButLocalPathDoesNot()
    {
        var image = new CliImageInput("vision-one", "private-original", "image/png", "digest");
        var input = Input("photo", "") with { Engine = new("codex", "v1"), Images = [image] };
        var reply = await Run(input);
        Assert.AreEqual(reply, await Run(input with { Images = [image with { Path = "new-path" }] }));
        foreach (var changed in new[] { image with { Sha256 = "changed" }, image with { ArtifactId = "vision-other" } })
        {
            var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Run(input with { Images = [changed] }));
            Assert.AreEqual("cli.operation_conflict", error.Message);
        }
        Assert.HasCount(1, calls);
        Assert.DoesNotContain("private-original", calls.Single().Prompt);
    }

    [TestMethod]
    [DataRow("codex")]
    [DataRow("antigravity")]
    public async Task ImageOnlyBridgeSendsVerifiedCopiesAndPersistsNoImageData(string driver)
    {
        var input = Input("image-only", "") with { Engine = new(driver, "v1") };
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "private-original.png");
        var data = System.Security.Cryptography.RandomNumberGenerator.GetBytes(96);
        await File.WriteAllBytesAsync(path, data);
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data));
        var session = new CliSessionContext(new(root, clock), input.Scope, History);
        var turn = new BridgeTurn(new("空间", "agent", "acct", "chat", "cli:" + driver, "v1"),
            input.Scope.TurnId, input.OperationId, "run", new BridgeOrigin.UserChat());
        var launch = new CliLaunch("node", Path.Combine(AppContext.BaseDirectory, "PuddingCliRuntime", "fixture.mjs"),
            driver, null, root, "", false, TimeSpan.FromSeconds(15));
        var bridge = new ExternalToolRuntimeBridge(turn, "", launch, [],
            _ => Task.FromResult(new CliWorkArea(root, false, () => ValueTask.CompletedTask)), null!, session: session);
        Assert.IsTrue(bridge.Capabilities.HasFlag(BridgeCapabilities.ImageInput));
        var request = new BridgeInput(turn, "", Images: [new("vision-" + new string('1', 32), path, "image/png", data.Length, hash)]);
        var events = new List<BridgeEvent>();
        await foreach (var item in bridge.ExecuteAsync(request, default)) events.Add(item);
        Assert.AreEqual(BridgeEventTypes.TurnCompleted, events.Last().Type, events.Last().Payload.ToString());
        var ledgers = Directory.GetFiles(root, "*.sqlite", SearchOption.AllDirectories);
        Assert.HasCount(2, ledgers);
        foreach (var file in ledgers)
        {
            var bytes = File.ReadAllBytes(file);
            var persisted = Encoding.UTF8.GetString(bytes);
            Assert.DoesNotContain(Convert.ToBase64String(data), persisted);
            Assert.DoesNotContain("private-original", persisted);
            Assert.AreEqual(-1, bytes.AsSpan().IndexOf(data));
        }
        Assert.IsEmpty(Directory.GetFileSystemEntries(Directory.GetDirectories(root, ".attachments", SearchOption.AllDirectories).Single()));
        CollectionAssert.AreEqual(data, File.ReadAllBytes(path));
    }

    [TestMethod]
    public async Task ManageTasksGrantAndRevocationRefreshTheSameThread()
    {
        var first = await Run(Input("first"));
        Assert.IsFalse(calls.Last().Session.ManageTasks);
        Assert.DoesNotContain("manage_tasks", calls.Last().Prompt);
        Assert.DoesNotContain("叠单", calls.Last().Prompt);
        var input = Input("allowed");
        var granted = await Run(input with { Scope = input.Scope with
            { Permissions = input.Scope.Permissions | HubPermissions.ManageTasks } });
        Assert.AreEqual(first.Answer.Handle, granted.Answer.Handle);
        Assert.IsTrue(granted.Changes!.BriefChanged);
        Assert.IsTrue(calls.Last().Session.ManageTasks);
        Assert.IsFalse(calls.Last().Session.TaskDiscussion || calls.Last().Session.AssignedTasks);
        StringAssert.Contains(calls.Last().Prompt, "manage_tasks");
        StringAssert.Contains(calls.Last().Prompt, "assign 支持 skip_dispatch=true 及可选 worktree/branch");
        StringAssert.Contains(calls.Last().Prompt, "实施任务优先走看板正式指派，用 assign 或 run_now");
        StringAssert.Contains(calls.Last().Prompt, "消息委派仅查卡和留言，先用 grant_peer_access");
        StringAssert.Contains(calls.Last().Prompt, "确认 granted=true 后再通知同伴，附卡号和已登记说明");
        StringAssert.Contains(calls.Last().Prompt, "hub_send_message 发私聊，私聊不会指派任务");
        StringAssert.Contains(calls.Last().Prompt, "同工作区无登记留言请走 manage_tasks(action=comment)，task_comment 仅限已指派/已登记卡");
        StringAssert.Contains(calls.Last().Prompt, "auto_dispatch_enabled=true");
        StringAssert.Contains(calls.Last().Prompt, "depends_on_task_ids");
        StringAssert.Contains(calls.Last().Prompt, "派单前先用 hub_list_peers 查看同伴忙闲");
        StringAssert.Contains(calls.Last().Prompt, "禁止给同一 CLI 智能体叠单");
        StringAssert.Contains(calls.Last().Prompt, "waiting_for");
        StringAssert.Contains(calls.Last().Prompt, "禁止反复轮询");
        StringAssert.Contains(calls.Last().Prompt, "hub_subscribe");
        StringAssert.Contains(calls.Last().Prompt, "board_updated");
        Assert.DoesNotContain("忙时请等待", calls.Last().Prompt);

        var revoked = await Run(Input("revoked"));
        Assert.AreEqual(first.Answer.Handle, revoked.Answer.Handle);
        Assert.IsTrue(revoked.Changes!.BriefChanged);
        Assert.IsFalse(calls.Last().Session.ManageTasks);
        Assert.DoesNotContain("manage_tasks", calls.Last().Prompt);
        Assert.DoesNotContain("auto_dispatch_enabled", calls.Last().Prompt);
        Assert.DoesNotContain("叠单", calls.Last().Prompt);
    }

    [TestMethod]
    public void PeerInstructionsMatchTheGrantAndNeverOfferTheHub()
    {
        var scope = Input("peer").Scope with { Permissions = HubPermissions.None };
        StringAssert.Contains(CliSessionBrief.Prefix(scope), "没有本机工具权限");
        StringAssert.Contains(CliSessionBrief.Prefix(scope, true), "只读 Shell");
        var native = CliSessionBrief.Prefix(scope, peerNativeTools: true);
        StringAssert.Contains(native, "编辑");
        StringAssert.Contains(native, "Shell");
        Assert.IsFalse(native.Contains("hub_send_message") || native.Contains("仅允许"));
    }

    [TestMethod]
    public async Task ContextFallbackFollowsBoundThreadAndNeverInventsCacheOrCharges()
    {
        var runner = new CliSessionRunner(root, clock);
        var first = await Run(Input("first"));
        Assert.AreEqual("text", first.Answer.Usage.ContextSource);
        var continued = await Run(Input("second", "继续"));
        Assert.AreEqual(first.Answer.Usage.ContextUsedTokens + 4, continued.Answer.Usage.ContextUsedTokens);
        Assert.AreEqual(continued, await Run(Input("second", "继续")));
        var fresh = await Run(Input("fresh") with { NewSession = true });
        Assert.AreEqual(first.Answer.Usage.ContextUsedTokens, fresh.Answer.Usage.ContextUsedTokens);

        var measured = new CliUsage(null, null, null, null, null, 10,
            ContextUsedTokens: 42, ContextWindowTokens: 9000, ContextSource: "cli");
        var actual = await runner.RunAsync(Input("measured"), History,
            (session, _, _) => Task.FromResult(new CliNativeAnswer(session.Handle!, "答复", measured)), default);
        Assert.AreEqual(measured, actual.Answer.Usage);
        Assert.IsNull(actual.Answer.Usage.CacheHitRatio);
        Assert.AreEqual(46L, (await Run(Input("after"))).Answer.Usage.ContextUsedTokens);
    }

    [TestMethod]
    public async Task AcrossMidnightReopensBoundThreadAndOnlyAppendsChangedTail()
    {
        var first = await Run(Input("1"));
        clock.Now = clock.Now.AddDays(1);
        var next = await Run(Input("2", "继续"));
        Assert.AreEqual(first.Answer.Handle, next.Answer.Handle);
        Assert.AreEqual(first.CreatedAt, next.CreatedAt);
        Assert.IsTrue(next.LastUsedAt - first.LastUsedAt >= TimeSpan.FromDays(1));
        Assert.AreEqual("继续", calls.Last().Prompt);
        var input = Input("3", "继续") with { InboxSummary = "新消息" };
        await Run(input);
        StringAssert.StartsWith(calls.Last().Prompt, "继续\n\n【本轮环境】");
        StringAssert.Contains(calls.Last().Prompt, "新消息");
        await Run(input with { OperationId = "4", Scope = input.Scope with { TurnId = "4", PeerIds = ["甲", "乙"] } });
        Assert.AreEqual("继续", calls.Last().Prompt);
        Assert.HasCount(1, windows);
    }

    [TestMethod]
    public async Task ExplicitResetCutsHistoryEvenOnSubsequentSwitchBack()
    {
        var old = await Run(Input("before"));
        var fresh = await Run(Input("reset") with { NewSession = true });
        Assert.AreNotEqual(old.Answer.Handle, fresh.Answer.Handle);
        Assert.HasCount(1, windows);
        var next = await Run(Input("switched") with { Engine = new("codex", "v1") });
        Assert.AreEqual("driver_changed", next.Reason);
        Assert.AreEqual("reset", windows.Last().FromTurnInclusive);
        var back = await Run(Input("back"));
        Assert.AreNotEqual(old.Answer.Handle, back.Answer.Handle);
        Assert.AreEqual("reset", windows.Last().FromTurnInclusive);
    }

    [TestMethod]
    [DataRow("codex")]
    [DataRow("dsh")]
    [DataRow("antigravity")]
    public async Task ConsecutiveMainTurnsResumeAcrossHistoryBriefModelAndRevisionChanges(string driver)
    {
        // Replay the observed mix of 25 follow-ups. A new runner each time also exercises persistence.
        var first = await Run(Input("0") with { Engine = new(driver, "1") });
        var reasons = new List<string>();
        for (var i = 1; i <= 25; i++)
        {
            var request = Input(i.ToString()) with
            {
                Engine = new(driver, i < 7 ? "1" : i < 17 ? "2" : "3", i < 9 ? null : "other"),
                RoleInstructions = i < 12 ? null : "更新后的职责",
                PreviousPublicTurnId = i is 1 or 8 or 16 or 24 ? "api-" + i : (i - 1).ToString()
            };
            var result = await Run(request);
            reasons.Add(result.Reason);
            Assert.AreEqual(new CliThreadChanges(i is 1 or 8 or 16 or 24, i == 12, i == 9, i is 7 or 17, false), result.Changes);
            Assert.AreEqual(request.Engine.Model, calls.Last().Session.Model);
        }
        var hits = reasons.Count(reason => reason == "resume");
        Console.WriteLine($"{driver}: {hits}/{reasons.Count} resume; {string.Join(",", reasons)}");
        Assert.AreEqual(25, hits);
        Assert.IsTrue(calls.Skip(1).All(c => c.Session.Handle == first.Answer.Handle &&
            c.Session.StateDirectory == calls[0].Session.StateDirectory));
        Assert.HasCount(5, windows);
        StringAssert.Contains(calls[12].Prompt, "更新后的职责");
        Assert.AreEqual("你好", calls[13].Prompt);
    }

    [TestMethod]
    public async Task DriverSwitchUsesTheScopedCanonicalHistoryAndMemory()
    {
        await Run(Input("1"));
        var result = await new CliSessionRunner(root).RunAsync(Input("2") with { Engine = new("codex", "v2") },
            (window, _) => Task.FromResult(new CliHistory(window, [new("user","blue"), new("assistant","noted")], "public memory")),
            Native, default);
        Assert.AreEqual("driver_changed", result.Reason);
        Assert.IsNull(calls.Last().Session.Handle);
        StringAssert.Contains(calls.Last().Prompt, "user blue");
        StringAssert.Contains(calls.Last().Prompt, "public memory");
        Assert.IsTrue(Directory.EnumerateFiles(root, "latest", SearchOption.AllDirectories).Any());
    }

    [TestMethod]
    public async Task ReplyFollowUpUsesOnlyItsOwnRequestAndDoesNotPromiseAnotherReply()
    {
        await Run(Input("follow", "交付完成") with
        {
            Temporary = true, OriginalPeerRequest = "请检查模块 A",
            ReadPreviousPeerReply = _ => throw new AssertFailedException("unrelated history")
        });
        var prompt = calls.Single().Prompt;
        StringAssert.Contains(prompt, "请检查模块 A");
        StringAssert.Contains(prompt, "交付完成");
        StringAssert.Contains(prompt, "不会自动回传");
        Assert.DoesNotContain("平台负责回传", prompt);
        Assert.IsEmpty(windows);
    }

    [TestMethod]
    public async Task SecondPeerTurnGetsOnlyThePreviousReplyWithoutResumingOrReadingChat()
    {
        string? previous = null;
        var reads = 0;
        CliSessionInput Peer(string id, string text) => Input(id, text) with
        {
            Temporary = true,
            ReadPreviousPeerReply = _ => { reads++; return Task.FromResult(previous); }
        };
        var first = await Run(Peer("one", "第一轮原始来信"));
        previous = (first.Answer.Text + " Docs/spec.md\n").PadRight(498, 'a') + "🟢越界";
        var second = Peer("two", "继续核对");
        var reply = await Run(second);
        Assert.AreEqual("temporary", reply.Reason);
        Assert.IsNull(calls[1].Session.Handle);
        Assert.AreNotEqual(calls[0].Session.StateDirectory, calls[1].Session.StateDirectory);
        Assert.DoesNotContain("上轮答复", calls[0].Prompt);
        var prompt = calls[1].Prompt;
        StringAssert.Contains(prompt, "上轮答复");
        StringAssert.Contains(prompt, first.Answer.Text + " Docs/spec.md ");
        StringAssert.Contains(prompt, "🟢");
        StringAssert.Contains(prompt, "继续核对");
        Assert.IsFalse(prompt.Contains("第一轮原始来信") || prompt.Contains("越界") || prompt.Contains('\uFFFD'));
        Assert.IsEmpty(windows);
        Assert.IsFalse(Directory.EnumerateDirectories(root, "handoffs", SearchOption.AllDirectories).Any());

        // Receipt recovery must not re-read a changing history source or issue a second prompt.
        previous = "changed";
        Assert.AreEqual(reply, await Run(second));
        Assert.AreEqual(2, reads);
        Assert.HasCount(2, calls);
    }

    [TestMethod]
    public async Task PeerExcerptRespectsUtf8LimitAndIsUnavailableOutsidePeerTurns()
    {
        var input = Input("excerpt", "继续");
        var peer = input with { Temporary = true, ReadPreviousPeerReply = _ =>
            Task.FromResult<string?>(new string('测', 366) + "🟢尾部") };
        await Run(peer);
        StringAssert.Contains(calls.Single().Prompt, new string('测', 366));
        Assert.IsFalse(calls.Single().Prompt.Contains('尾') || calls.Single().Prompt.Contains('\uFFFD'));
        foreach (var id in new[] { "main", "discussion", "workflow", "no-inbox", "reset" })
        {
            var other = Input(id);
            await Run(other with
            {
                Temporary = id != "main",
                NewSession = id == "reset",
                ReadPreviousPeerReply = _ => throw new AssertFailedException(id),
                Scope = other.Scope with
                {
                    Mode = id == "workflow" ? HubMode.Workflow : HubMode.Standalone,
                    Permissions = id switch
                    {
                        "discussion" => HubPermissions.TaskDiscussion,
                        "no-inbox" => HubPermissions.None,
                        _ => HubPermissions.ReadInbox
                    }
                }
            });
        }
    }

    [TestMethod]
    public async Task PeerMessageReturnsTextWithoutInteractiveHistoryOrSendTool()
    {
        var input = Input("peer", "request");
        await Run(input with { Temporary = true,
            Scope = input.Scope with { Mode = HubMode.Standalone, Permissions = HubPermissions.None, PeerIds = [] } });
        var prompt = calls.Single().Prompt;
        StringAssert.Contains(prompt, "平台负责回传");
        Assert.IsFalse(prompt.Contains("hub_send_message"));
        Assert.IsEmpty(windows);
    }

    [TestMethod]
    [DataRow(1, true)]
    [DataRow(0, false)]
    public async Task DelegatedHubKeepsTemporarySessionAndOnlyOffersBudgetedSends(int remaining, bool offer)
    {
        var main = await Run(Input("main"));
        var peer = Input("delegated");
        await Run(peer with { Temporary = true, Scope = peer.Scope with
        {
            Permissions = HubPermissions.Discover | HubPermissions.Send | HubPermissions.ReadInbox,
            MessageBudget = remaining
        } });
        var prompt = calls.Last().Prompt;
        StringAssert.Contains(prompt, "平台负责回传");
        StringAssert.Contains(prompt, "没有本机工具权限");
        Assert.AreEqual(offer, prompt.Contains("hub_send_message"));
        Assert.IsNull(calls.Last().Session.Handle);
        Assert.HasCount(1, windows);
        Assert.AreEqual(main.Answer.Handle, (await Run(Input("next"))).Answer.Handle);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AssignedTasks_PromptAndDriverMatchCapabilityEvenWithoutSends(bool enabled)
    {
        var peer = Input("peer-board");
        await Run(peer with { Temporary = true, Scope = peer.Scope with
        {
            Permissions = HubPermissions.Discover | (enabled ? HubPermissions.AssignedTasks : HubPermissions.None),
            MessageBudget = 0
        } });
        var (session, prompt) = calls.Single();
        Assert.AreEqual(enabled, session.AssignedTasks);
        Assert.AreEqual(enabled, prompt.Contains("task_get"));
        Assert.AreEqual(enabled, prompt.Contains("task_claim"));
        Assert.AreEqual(enabled, prompt.Contains("task_comment"));
        Assert.AreEqual(enabled, prompt.Contains("代登记"));
        Assert.DoesNotContain("hub_send_message", prompt);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    public void RestrictedTaskTurn_ExplainsGrantAndRoutesDispatchToBoardManager(bool assignment, bool followUp)
    {
        var scope = Input("restricted").Scope with
        {
            Permissions = assignment ? HubPermissions.AssignedTasks : HubPermissions.Discover | HubPermissions.AssignedTasks,
            TaskId = assignment ? "bound" : null, MessageBudget = 0
        };
        var prompt = CliSessionBrief.Prefix(scope, peerReply: !assignment, replyFollowUp: followUp);
        StringAssert.Contains(prompt, "accessMode 和 allowedActions");
        StringAssert.Contains(prompt, "即使 readOnly=true，peerAccessGranted=true 表示已代登记，无需再确认");
        StringAssert.Contains(prompt, "有 comment 时直接用 task_comment 回报");
        StringAssert.Contains(prompt, "peer_collaborator 仅可查卡、留言，不能认领或送验");
        StringAssert.Contains(prompt, "只有 assignee 且含 claim 时才可认领");
        StringAssert.Contains(prompt, "本轮无指派或代登记权限");
        StringAssert.Contains(prompt, "请有 manage_tasks 权限的管理主会话或建卡方办理");
        StringAssert.Contains(prompt, "实施用 assign 或 run_now，仅协作用 grant_peer_access");
        Assert.DoesNotContain("未分配请发信方", prompt);
        Assert.DoesNotContain("可用 manage_tasks 管理", prompt);
        Assert.DoesNotContain("hub_send_message", prompt);
        if (followUp) StringAssert.Contains(prompt, "不要向回信人重复发信");
    }

    [TestMethod]
    public async Task PeerBoard_ExplainsWorkspaceActionsAlongsideWorkerTools()
    {
        var peer = Input("peer-manager");
        await Run(peer with { Temporary = true, Scope = peer.Scope with
        {
            Permissions = HubPermissions.Discover | HubPermissions.AssignedTasks | HubPermissions.ManageTasks,
            MessageBudget = 0
        } });
        var (session, prompt) = calls.Single();
        Assert.IsTrue(session.AssignedTasks && session.ManageTasks);
        Assert.IsFalse(session.ManageAgents || session.TaskAssignment);
        foreach (var tool in new[] { "task_get", "task_claim", "manage_tasks", "grant_peer_access", "assign",
                     "run_now", "delete", "bulk_cancel", "submit_verification" })
            StringAssert.Contains(prompt, tool);
        StringAssert.Contains(prompt, "assign 支持 skip_dispatch=true 及可选 worktree/branch");
        StringAssert.Contains(prompt, "同工作区无登记留言请走 manage_tasks(action=comment)，task_comment 仅限已指派/已登记卡");
        Assert.DoesNotContain("未分配请发信方", prompt);
        Assert.DoesNotContain("本轮无指派或代登记权限", prompt);
        StringAssert.Contains(prompt, "peerAccessGranted=true 表示已代登记");
        Assert.DoesNotContain("hub_send_message", prompt);
    }

    [TestMethod]
    public async Task DiscussionToolIsOnlyOfferedInTheIsolatedInvitedSession()
    {
        var main = await Run(Input("main"));
        var invite = Input("discussion");
        await Run(invite with { Temporary = true, Scope = invite.Scope with
        {
            Permissions = HubPermissions.TaskDiscussion, PeerIds = [], TaskId = "invited",
            HopBudget = 0, MessageBudget = 0
        } });
        var (session, prompt) = calls.Last();
        Assert.IsNull(session.Handle);
        Assert.IsTrue(session.TaskDiscussion);
        Assert.IsFalse(session.AssignedTasks);
        StringAssert.Contains(prompt, "manage_tasks");
        Assert.DoesNotContain("hub_send_message", prompt);
        Assert.DoesNotContain("task_comment", prompt);
        Assert.AreEqual(main.Answer.Handle, (await Run(Input("later"))).Answer.Handle);
        Assert.IsFalse(calls.Last().Session.TaskDiscussion);
        Assert.HasCount(1, windows);
    }

    [TestMethod]
    public async Task WorkflowAndDelegatedTemporaryTurnsNeverInheritOrOverwriteMain()
    {
        var main = await Run(Input("main"));
        foreach (var id in new[] { "node-1", "node-2", "child" })
        {
            var turn = Input(id);
            var result = await Run(turn with { Temporary = id == "child",
                Scope = turn.Scope with { Mode = id == "child" ? HubMode.Team : HubMode.Workflow } });
            Assert.AreEqual("temporary", result.Reason);
            Assert.IsNull(calls.Last().Session.Handle);
        }
        Assert.HasCount(4, calls.Select(c => c.Session.StateDirectory).Distinct().ToArray());
        Assert.AreEqual(main.Answer.Handle, (await Run(Input("later"))).Answer.Handle);
        Assert.HasCount(1, windows);
    }

    [TestMethod]
    public async Task SecondTurnResumesWithOnlyInterveningPublicMessages()
    {
        var first = await Run(Input("cli"));
        var result = await new CliSessionRunner(root).RunAsync(Input("back") with { PreviousPublicTurnId = "api" },
            (w, _) =>
            {
                Assert.IsNull(w.FromTurnInclusive);
                Assert.AreEqual("cli", w.AfterTurnExclusive);
                Assert.AreEqual("back", w.BeforeTurn);
                return Task.FromResult(new CliHistory(w, [new("assistant", "API public result")], "old memory"));
            }, Native, default);
        Assert.IsTrue(result.Changes!.HistoryAdvanced);
        Assert.AreEqual("resume", result.Reason);
        Assert.AreEqual(first.Answer.Handle, result.Answer.Handle);
        StringAssert.Contains(calls.Last().Prompt, "API public result");
        Assert.DoesNotContain("old memory", calls.Last().Prompt);
        Assert.DoesNotContain("交接", calls.Last().Prompt);
        Assert.IsFalse(Directory.EnumerateFiles(root, "latest", SearchOption.AllDirectories).Any());
    }

    [TestMethod]
    public async Task SecondTurnResumesWithNewBriefAndNoHistory()
    {
        var first = await Run(Input("first") with { RoleInstructions = "旧职责" });
        var second = Input("second") with { RoleInstructions = "新职责" };
        var result = await Run(second);
        Assert.AreEqual("resume", result.Reason);
        Assert.AreEqual(first.Answer.Handle, result.Answer.Handle);
        Assert.IsTrue(result.Changes!.BriefChanged);
        Assert.HasCount(1, windows);
        StringAssert.StartsWith(calls.Last().Prompt, second.Text);
        StringAssert.Contains(calls.Last().Prompt, "新职责");
        Assert.DoesNotContain("旧职责", calls.Last().Prompt);
        await Run(Input("cleared"));
        StringAssert.Contains(calls.Last().Prompt, "已清除");
        Assert.AreEqual("resume", (await Run(Input("unchanged"))).Reason);
        Assert.AreEqual("你好", calls.Last().Prompt);
    }

    [TestMethod]
    public async Task PrefixChangeDoesNotRepeatUnchangedRoleOrTail()
    {
        var first = await Run(Input("one") with { RoleInstructions = "长职责" });
        var request = Input("two") with { RoleInstructions = "长职责" };
        var changed = request with { Scope = request.Scope with { Role = "新角色" } };
        var second = await Run(changed);
        Assert.AreEqual(first.Answer.Handle, second.Answer.Handle);
        Assert.IsTrue(second.Changes!.BriefChanged);
        StringAssert.Contains(calls.Last().Prompt, "新角色");
        Assert.DoesNotContain("长职责", calls.Last().Prompt);
        Assert.DoesNotContain("本轮环境", calls.Last().Prompt);
        Assert.AreEqual(second, await Run(changed));
        Assert.HasCount(2, calls);
        Assert.HasCount(1, windows);
    }

    [TestMethod]
    public async Task ReplaysOnceAndRejectsConflictingInputsOrForeignContext()
    {
        var request = Input("op");
        var expected = await Run(request);
        Assert.AreEqual(expected, await Run(request));
        Assert.HasCount(1, calls);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Run(request with { Text = "different" }));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Run(request with { InboxSummary = "different" }));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Run(request with { Scope = request.Scope with { PeerIds = [] } }));
        var other = Input("new") with { Engine = new("codex", "v1") };
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => new CliSessionRunner(root).RunAsync(other,
            (window, _) => Task.FromResult(new CliHistory(window with { Owner = window.Owner with { ActorId = "other" } }, [])),
            Native, default));
        var otherActor = request with { Scope = request.Scope with { Principal = request.Scope.Principal with { ActorId = "other" } } };
        Assert.AreNotEqual(expected.Answer.Handle, (await Run(otherActor)).Answer.Handle);
    }

    [TestMethod]
    public async Task LostTurnInvalidatesHandleAndDuplicateCannotRunAgain()
    {
        var first = await Run(Input("start"));
        var runner = new CliSessionRunner(root);
        await Assert.ThrowsExactlyAsync<IOException>(() => runner.RunAsync(Input("failed"), History,
            (_, _, _) => throw new IOException("test disconnect"), default));
        await Assert.ThrowsExactlyAsync<CliSessionFailure>(() => Run(Input("failed")));
        var next = await Run(Input("later"));
        Assert.AreEqual("interrupted", next.Reason);
        Assert.AreNotEqual(first.Answer.Handle, next.Answer.Handle);
    }

    [TestMethod]
    [DataRow("codex")]
    [DataRow("dsh")]
    public async Task InterruptedFirstTurnRecoversOnlyItsOwnNativeThreadAndNeverReplays(string driver)
    {
        var runner = new CliSessionRunner(root);
        var first = Input("lost") with { Engine = new(driver, "v1") };
        var id = (driver == "dsh" ? "session-" : "") + Guid.NewGuid().ToString("D");
        string? generation = null;
        await Assert.ThrowsExactlyAsync<IOException>(() => runner.RunAsync(first, History, (session, _, _) =>
        {
            generation = session.StateDirectory;
            WriteNativeLog(generation, driver, id);
            throw new IOException("disconnected");
        }, default));
        await Assert.ThrowsExactlyAsync<CliSessionFailure>(() => Run(first));
        var next = Input("next") with { Engine = first.Engine };
        var other = next.Scope.Principal with { AgentId = "other" };
        var foreign = next with { Scope = next.Scope with { Principal = other } };
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => Run(foreign with { ExpectedHandle = id }));
        Assert.AreEqual("first", (await Run(foreign)).Reason);
        Assert.AreNotEqual(generation, calls.Last().Session.StateDirectory);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => Run(next with { ExpectedHandle = "foreign" }));
        var reply = await Run(next with { ExpectedHandle = id });
        Assert.AreEqual("resume", reply.Reason);
        Assert.IsTrue(reply.Changes!.Recovered);
        Assert.AreEqual(id, calls.Last().Session.Handle);
        Assert.AreEqual(generation, calls.Last().Session.StateDirectory);
        Assert.AreEqual(reply, await Run(next with { ExpectedHandle = id }));
        await Assert.ThrowsExactlyAsync<CliSessionFailure>(() => Run(first));
        Assert.HasCount(2, calls);
    }

    private static void WriteNativeLog(string generation, string driver, string id)
    {
        var file = driver == "codex" ? Path.Combine(generation, $"rollout-{id}.jsonl") :
            Path.Combine(Directory.CreateDirectory(Path.Combine(generation, "sessions", "--cwd--", id)).FullName,
                "session.v4.jsonl.zstd");
        File.WriteAllText(file, "fixture");
    }

    [TestMethod]
    public void NativeRecoveryIgnoresEmptyFilesAndLogsOutsideTheGeneration()
    {
        var generation = Directory.CreateDirectory(Path.Combine(root, "current")).FullName;
        var id = Guid.NewGuid().ToString("D");
        File.WriteAllText(Path.Combine(generation, $"rollout-{id}.jsonl"), "");
        WriteNativeLog(root, "codex", id);
        WriteNativeLog(generation, "codex", "invalid");
        WriteNativeLog(generation, "dsh", "not-a-session");
        Assert.IsNull(CliNativeThread.Find(generation, "codex"));
        Assert.IsNull(CliNativeThread.Find(generation, "dsh"));
        WriteNativeLog(generation, "dsh", "session-" + id);
        WriteNativeLog(generation, "dsh", "session-" + Guid.NewGuid().ToString("D"));
        Assert.IsNull(CliNativeThread.Find(generation, "dsh"));
    }

    [TestMethod]
    [DataRow("ambiguous")]
    [DataRow("mismatched")]
    [DataRow("matched")]
    public async Task InterruptedResumeRequiresBoundRolloutAndKeepsConfirmedCursor(string evidence)
    {
        var engine = new CliEngine("codex", "v1");
        var id = Guid.NewGuid().ToString("D");
        var runner = new CliSessionRunner(root);
        await runner.RunAsync(Input("confirmed") with { Engine = engine }, History,
            (_, _, _) => Task.FromResult(new CliNativeAnswer(id, "ok", new(1, 1, 0, 0, 1, 1))), default);
        var interrupted = Input("failed", "never replay this command") with
            { Engine = engine, RoleInstructions = "新职责", PreviousPublicTurnId = "api" };
        await Assert.ThrowsExactlyAsync<IOException>(() => runner.RunAsync(interrupted, History, (session, _, _) =>
        {
            if (evidence != "mismatched") WriteNativeLog(session.StateDirectory, "codex", id);
            if (evidence != "matched") WriteNativeLog(session.StateDirectory, "codex", Guid.NewGuid().ToString("D"));
            throw new IOException("lost");
        }, default));
        var reply = await Run(Input("next") with
            { Engine = engine, RoleInstructions = interrupted.RoleInstructions, PreviousPublicTurnId = "api" });
        Assert.DoesNotContain("never replay", calls.Single().Prompt);
        if (evidence == "matched")
        {
            Assert.AreEqual("resume", reply.Reason);
            Assert.AreEqual(id, calls.Single().Session.Handle);
            Assert.AreEqual("confirmed", windows.Last().AfterTurnExclusive);
            StringAssert.Contains(calls.Single().Prompt, "新职责");
        }
        else
        {
            Assert.AreEqual("interrupted", reply.Reason);
            Assert.IsNull(calls.Single().Session.Handle);
        }
    }

    [TestMethod]
    public async Task ResumeRejectsForeignDeltaAndSeparatesSessionsAndAgents()
    {
        var first = await Run(Input("1"));
        var next = Input("2") with { PreviousPublicTurnId = "api" };
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => new CliSessionRunner(root).RunAsync(next,
            (w, _) => Task.FromResult(new CliHistory(w with { AfterTurnExclusive = null }, [])), Native, default));
        var owner = next.Scope.Principal;
        foreach (var scope in new[] { next.Scope with { SessionId = "new" },
            next.Scope with { Principal = owner with { AgentId = "other" } },
            next.Scope with { Principal = owner with { WorkspaceId = "other" } },
            next.Scope with { Principal = owner with { ActorId = "other" } } })
        {
            var other = await Run(next with { Scope = scope });
            Assert.AreEqual("first", other.Reason);
            Assert.AreNotEqual(first.Answer.Handle, other.Answer.Handle);
        }
        Assert.HasCount(5, calls.Select(c => c.Session.StateDirectory).Distinct().ToArray());
        Assert.AreEqual(first.Answer.Handle, (await Run(Input("3"))).Answer.Handle);
    }

    [TestMethod]
    public async Task MissingAcpThreadRebuildsBeforePromptAndPersistsNewBinding()
    {
        var engine = new CliEngine("antigravity", "v1");
        var first = await Run(Input("old") with { Engine = engine });
        var next = Input("next", "continue") with { Engine = engine };
        var runner = new CliSessionRunner(root);
        var attempts = 0;
        var restored = await runner.RunAsync(next, (window, _) => Task.FromResult(new CliHistory(window,
            [new("assistant", "public-test-marker")])), (session, prompt, ct) =>
        {
            attempts++;
            if (session.Handle == first.Answer.Handle)
                throw new CliSessionFailure("cli.acp_load_unavailable", new("session/load", -32002));
            Assert.IsNull(session.Handle);
            StringAssert.Contains(prompt, "public-test-marker");
            StringAssert.Contains(prompt, "continue");
            return Native(session, prompt, ct);
        }, default);
        Assert.AreEqual(2, attempts);
        Assert.AreEqual("load_unavailable", restored.Reason);
        Assert.AreNotEqual(first.Answer.Handle, restored.Answer.Handle);
        Assert.AreEqual(restored, await Run(next));
        Assert.AreEqual(restored.Answer.Handle, (await Run(Input("more") with { Engine = engine })).Answer.Handle);
    }

    [TestMethod]
    [DataRow("session/prompt", false)]
    [DataRow("session/load", true)]
    public async Task AcpNeverResendsAfterPromptOrReplacesAnExplicitHandle(string phase, bool pinned)
    {
        var engine = new CliEngine("antigravity", "v1");
        var first = await Run(Input("old") with { Engine = engine });
        var attempts = 0;
        await Assert.ThrowsExactlyAsync<CliSessionFailure>(() => new CliSessionRunner(root).RunAsync(
            Input("bad") with { Engine = engine, ExpectedHandle = pinned ? first.Answer.Handle : null }, History,
            (_, _, _) => { attempts++; throw new CliSessionFailure("cli.acp_load_unavailable", new(phase)); }, default));
        Assert.AreEqual(1, attempts);
    }

    [TestMethod]
    public async Task ConcurrentOwnersCannotExecuteTheSameMainThread()
    {
        var begin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var one = new CliSessionRunner(root).RunAsync(Input("1"), History, async (s, p, ct) =>
        {
            begin.SetResult();
            await end.Task;
            return await Native(s,p,ct);
        }, default);
        try { await begin.Task.WaitAsync(TimeSpan.FromSeconds(5)); await Assert.ThrowsExactlyAsync<IOException>(() => Run(Input("2"))); }
        finally { end.TrySetResult(); await one; }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BriefRespectsUtf8BudgetsAndDoesNotExposeUndiscoverablePeers(bool discover)
    {
        var many = string.Concat(Enumerable.Repeat("🟢名", 100));
        var i = Input("x", "USER-MARK");
        await Run(i with { InboxSummary = "inbox-data" + many, NodeInput = many, Scope = i.Scope with { Role = many,
            Permissions = discover ? HubPermissions.Discover | HubPermissions.ReadInbox : HubPermissions.None, PeerIds = ["hidden", many, many, many],
            NodeId = many, TaskId = many, RunId = many, Mode = HubMode.Workflow,
            WorkingDirectory = Path.Combine(root, many), Principal = new(many, "actor", many) } });
        var prompt = calls.Single().Prompt;
        Assert.AreEqual(discover, prompt.Contains("hidden"));
        Assert.AreEqual(discover, prompt.Contains("inbox-data"));
        Assert.DoesNotContain('\uFFFD', prompt);
        var parts = prompt.Split("USER-MARK");
        Assert.IsLessThanOrEqualTo(1024, Encoding.UTF8.GetByteCount(parts[0]));
        Assert.IsLessThanOrEqualTo(1536, Encoding.UTF8.GetByteCount(parts[0] + parts[1]));
    }

    [TestMethod]
    public void MissingUsageIsDistinctFromReportedZero()
    {
        Assert.IsNull(new CliUsage(null,null,null,null,null,10).CacheHitRatio);
        Assert.AreEqual(0d, new CliUsage(80,2,0,0,null,10).CacheHitRatio);
        Assert.IsNull(new CliUsage(80,2,50,null,null,10,false).CacheHitRatio);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PublicActivityPrecedesReceiptAndIsNotReplayed(bool peer)
    {
        Directory.CreateDirectory(root);
        var scope = Input("activity").Scope;
        var turn = new BridgeTurn(new(scope.Principal.WorkspaceId, scope.Principal.AgentId, scope.Principal.ActorId,
            scope.SessionId, "cli:fixture", "1"), scope.TurnId, "activity", "attempt",
            peer ? new BridgeOrigin.AgentDelegation("parent") : new BridgeOrigin.UserChat());
        var launch = new CliLaunch("node", Path.Combine(AppContext.BaseDirectory, "PuddingCliRuntime", "fixture.mjs"), "fixture", null,
            root, "", false, TimeSpan.FromSeconds(10));
        ExternalToolRuntimeBridge Bind() => new(turn, "question", launch, [],
            _ => Task.FromResult(new CliWorkArea(root, false, () => ValueTask.CompletedTask)), new NoApproval(),
            session: new(new CliSessionRunner(root), scope, History));
        var bridge = Bind();
        var cursor = new BridgeEventCursor(turn, bridge.Capabilities);
        var input = new BridgeInput(turn, "question");
        var items = new List<BridgeEvent>();
        await foreach (var item in bridge.ExecuteAsync(input, default))
        {
            Assert.IsTrue(cursor.TryAccept(item));
            items.Add(item);
            if (item.Type == BridgeEventTypes.ToolCallStarted)
            {
                Assert.AreEqual("shell", item.Payload.GetProperty("name").GetString());
                StringAssert.Contains(item.Payload.GetProperty("arguments").GetString()!, "dotnet test");
                File.WriteAllText(Path.Combine(root, "continue"), "");
            }
        }
        CollectionAssert.AreEqual(new[] { BridgeEventTypes.ThinkingDelta, BridgeEventTypes.ThinkingDelta,
            BridgeEventTypes.ToolCallStarted, BridgeEventTypes.ToolCallFinished, BridgeEventTypes.TextDelta,
            BridgeEventTypes.UsageReported, BridgeEventTypes.TurnCompleted }, items.Select(x => x.Type).ToArray());
        var finished = items[3].Payload;
        Assert.AreEqual(items[2].Payload.GetProperty("toolCallId").GetString(), finished.GetProperty("toolCallId").GetString());
        Assert.AreEqual(5, finished.GetProperty("exitCode").GetInt32());
        Assert.AreEqual(170, finished.GetProperty("durationMs").GetInt32());
        Assert.AreEqual("公开答复", items[^1].Payload.GetProperty("reply").GetString());
        var replay = await Bind().ExecuteAsync(input, default).ToListAsync();
        CollectionAssert.AreEqual(new[] { BridgeEventTypes.UsageReported, BridgeEventTypes.TurnCompleted },
            replay.Select(e => e.Type).ToArray());
    }

    [TestMethod]
    public async Task LiveTextPrecedesReceiptAndIsNotReplayedOnRecovery()
    {
        Directory.CreateDirectory(root);
        var scope = Input("live").Scope;
        var turn = new BridgeTurn(new(scope.Principal.WorkspaceId, scope.Principal.AgentId, scope.Principal.ActorId,
            scope.SessionId, "cli:fixture", "1"), scope.TurnId, "live", "attempt", new BridgeOrigin.UserChat());
        var launch = new CliLaunch("node", Path.Combine(AppContext.BaseDirectory, "PuddingCliRuntime", "fixture.mjs"), "fixture", null,
            root, "", false, TimeSpan.FromSeconds(10));
        ExternalToolRuntimeBridge Bind() => new(turn, "question", launch, [],
            _ => Task.FromResult(new CliWorkArea(root, false, () => ValueTask.CompletedTask)), new NoApproval(),
            session: new(new CliSessionRunner(root), scope, History));
        var input = new BridgeInput(turn, "question");
        var bridge = Bind();
        var cursor = new BridgeEventCursor(turn, bridge.Capabilities);
        var events = new List<BridgeEvent>();
        await foreach (var item in bridge.ExecuteAsync(input, default))
        {
            Assert.IsTrue(cursor.TryAccept(item));
            if (events.Count == 0)
            {
                Assert.AreEqual(BridgeEventTypes.TextDelta, item.Type);
                Assert.AreEqual("公开", item.Payload.GetProperty("delta").GetString());
                File.WriteAllText(Path.Combine(root, "continue"), "");
            }
            events.Add(item);
        }
        CollectionAssert.AreEqual(new[] { BridgeEventTypes.TextDelta, BridgeEventTypes.TextDelta,
            BridgeEventTypes.UsageReported, BridgeEventTypes.TurnCompleted }, events.Select(e => e.Type).ToArray());
        Assert.AreEqual("答复", events[1].Payload.GetProperty("delta").GetString());
        Assert.AreEqual("公开答复", events[^1].Payload.GetProperty("reply").GetString());
        Assert.AreEqual(20, events[^1].Payload.GetProperty("timings").GetProperty("providerTtftMs").GetInt32());
        var recovered = await Bind().ExecuteAsync(input, default).ToListAsync();
        CollectionAssert.AreEqual(new[] { BridgeEventTypes.UsageReported, BridgeEventTypes.TurnCompleted },
            recovered.Select(e => e.Type).ToArray());
        Assert.AreEqual(events[^1].Payload.GetRawText(), recovered[^1].Payload.GetRawText());
    }

    [TestMethod]
    public async Task RuntimeBridgeEmitsOneUsageReceiptThenTerminalAndChecksScope()
    {
        Directory.CreateDirectory(root);
        var scope = Input("bridge").Scope;
        var turn = new BridgeTurn(new(scope.Principal.WorkspaceId, scope.Principal.AgentId, scope.Principal.ActorId,
            scope.SessionId, "cli:fixture", "1"), scope.TurnId, "bridge-op", "a", new BridgeOrigin.UserChat());
        var launch = new CliLaunch("node", Path.Combine(AppContext.BaseDirectory, "PuddingCliRuntime", "fixture.mjs"), "fixture", null,
            root, "", false, TimeSpan.FromSeconds(8));
        ExternalToolRuntimeBridge Bind(HubScope bound) => new(turn, "question", launch, [],
            _ => Task.FromResult(new CliWorkArea(root, false, () => ValueTask.CompletedTask)), new NoApproval(),
            session: new(new CliSessionRunner(root), bound, History));
        var input = new BridgeInput(turn, "question");
        var events = await Bind(scope).ExecuteAsync(input, default).ToListAsync();
        Assert.HasCount(2, events, string.Join(",", events.Select(e => e.Payload.GetRawText())));
        CollectionAssert.AreEqual(new[] { BridgeEventTypes.UsageReported, BridgeEventTypes.TurnCompleted },
            events.Select(e => e.Type).ToArray());
        Assert.AreEqual(4, events[0].Payload.GetProperty("usage").GetProperty("cacheReadTokens").GetInt32());
        Assert.AreEqual("fixture-default", events[0].Payload.GetProperty("modelId").GetString());
        Assert.AreEqual("公开答复", events[1].Payload.GetProperty("reply").GetString());
        // Simulate process loss after the helper committed its receipt but before the outer transaction committed.
        var file = Directory.EnumerateFiles(root, "binding.sqlite", SearchOption.AllDirectories).Single();
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
               { DataSource = file, Pooling = false }.ToString()))
        {
            db.Open();
            using var update = db.CreateCommand();
            update.CommandText = "UPDATE operations SET reply=NULL WHERE id='bridge-op'";
            Assert.AreEqual(1, update.ExecuteNonQuery());
        }
        var replay = await Bind(scope).ExecuteAsync(input, default).ToListAsync();
        Assert.AreEqual(events[0].EventId, replay[0].EventId);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await Bind(scope with { SessionId = "other" }).ExecuteAsync(input, default).ToListAsync());
    }

    [TestMethod]
    [DataRow("unavailable-model", "cli.acp_provider_failed", "session/prompt", "FAILED_PRECONDITION (400)", "当前地区", false)]
    [DataRow("catalog-offline", "cli.model_catalog_unavailable", "session/set_model", "RPC -32602", "模型列表", true)]
    [DataRow("hub-offline", "cli.hub_unavailable", "session/load", "未收到协作工具清单", "消息尚未发送", true)]
    public async Task FailedAcpReceiptProjectsTheSameSafeDiagnosticOnReplay(
        string operation, string code, string phase, string detail, string explanation, bool retryable)
    {
        Directory.CreateDirectory(root);
        var scope = Input("region").Scope;
        var turn = new BridgeTurn(new(scope.Principal.WorkspaceId, scope.Principal.AgentId, scope.Principal.ActorId,
            scope.SessionId, "cli:antigravity", "1"), scope.TurnId, operation, "a", new BridgeOrigin.UserChat());
        var launch = new CliLaunch("node", Path.Combine(AppContext.BaseDirectory, "PuddingCliRuntime", "fixture.mjs"), "antigravity", null,
            root, "", false, TimeSpan.FromSeconds(8));
        for (var run = 0; run < 2; run++)
        {
            var bridge = new ExternalToolRuntimeBridge(turn, "question", launch, [],
                _ => Task.FromResult(new CliWorkArea(root, false, () => ValueTask.CompletedTask)), new NoApproval(),
                session: new(new CliSessionRunner(root), scope, History));
            var events = await bridge.ExecuteAsync(new(turn, "question"), default).ToListAsync();
            var failure = events.Single();
            Assert.AreEqual(BridgeEventTypes.TurnFailed, failure.Type);
            Assert.AreEqual(code, failure.Payload.GetProperty("errorCode").GetString());
            Assert.AreEqual(retryable, failure.Payload.GetProperty("retryable").GetBoolean());
            if (retryable) StringAssert.Contains(failure.Payload.GetProperty("remediationHint").GetString()!, "重试");
            var message = failure.Payload.GetProperty("message").GetString()!;
            StringAssert.Contains(message, phase);
            StringAssert.Contains(message, detail);
            StringAssert.Contains(message, explanation);
            Assert.IsFalse(message.Contains("raw stderr"));
        }
    }

    private sealed class NoApproval : ICliApprovalGate
    {
        public Task<string> RequestAsync(CliApprovalRequest request, CancellationToken ct) => throw new AssertFailedException();
    }
}
