using System.Diagnostics;
using System.Text.Json;
using PuddingAgentHub.Contracts;
using PuddingCliRuntime;

var suite = Guid.NewGuid().ToString("N")[..8];
var root = Directory.CreateDirectory(Path.GetFullPath(Path.Combine(".work", "hub-s2", suite))).FullName;
var tools = LocalCliDiscovery.Scan().ToDictionary(x => x.Driver);
var drivers = args.Length == 0 ? new[] { "dsh", "codex", "antigravity" } : args;
var success = await Task.WhenAll(drivers.Select(Verify));
Console.WriteLine($"Evidence {root}");
return success.All(x => x) ? 0 : 1;

async Task<bool> Verify(string driver)
{
    var rows = new List<object>();
    var cwd = Directory.CreateDirectory(Path.Combine(root, driver, "work")).FullName;
    var start = new ProcessStartInfo("git") { WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true };
    start.ArgumentList.Add("init"); start.ArgumentList.Add("--quiet");
    using (var git = Process.Start(start)!) { await git.WaitForExitAsync(); if (git.ExitCode != 0) throw new IOException("git init"); }
    var state = Path.Combine(root, driver, "state");
    var owner = new HubPrincipal("S2-Studio", "qa", driver + "-assistant");
    var history = new List<(string Id, CliHistoryMessage Message)>();
    var day = new SmokeClock();
    var word = "S2" + Guid.NewGuid().ToString("N")[..10];
    var nodeWord = "WF" + Guid.NewGuid().ToString("N")[..10];
    const string recall = "只返回本会话之前提供的测试词；如果没有提供测试词，只返回 NONE。不要使用工具。";
    string? defaultModel = driver == "codex" ? Environment.GetEnvironmentVariable("STUDIO_S2_CODEX_MODEL") : null;
    var step = "initial";
    try
    {
        var first = await Call("first", $"记住本会话测试词 {word}。请按 测试词|工作区名称|完整工作目录 输出，不使用工具。", driver, model: defaultModel);
        Check(first.Answer.Text.Contains(word) && first.Answer.Text.Contains(owner.WorkspaceId) &&
            !first.Answer.Text.Contains("ping-test", StringComparison.OrdinalIgnoreCase) &&
            first.Answer.Text.Replace('/','\\').Contains(cwd.Replace('/','\\'), StringComparison.OrdinalIgnoreCase), "location");
        day.Now = day.Now.AddMinutes(2);
        var resumed = await Call("day2", recall, driver, model: defaultModel);
        Check(resumed.Answer.Text.Contains(word) && resumed.Answer.Handle == first.Answer.Handle && resumed.Reason == "resume", "resume");
        var node = await Call("node1", $"本节点测试词是 {nodeWord}。只返回它。", driver, workflow: true, model: defaultModel);
        var next = await Call("node2", recall, driver, workflow: true, model: defaultModel);
        Check(node.Answer.Text.Contains(nodeWord) && None(next) &&
            new[] { first.Answer.Handle, node.Answer.Handle, next.Answer.Handle }.Distinct().Count() == 3, "workflow");
        if (driver == "codex")
        {
            var model = Environment.GetEnvironmentVariable("STUDIO_S2_CODEX_SECOND_MODEL")
                ?? throw new ArgumentException("Set STUDIO_S2_CODEX_SECOND_MODEL to a different available Codex model.");
            if (model == defaultModel) throw new ArgumentException("Select two different models.");
            var changed = await Call("model", recall, driver, model: model);
            Check(changed.Reason == "resume" && changed.Changes?.ModelChanged == true &&
                changed.Answer.Text.Contains(word) && changed.Answer.Handle == first.Answer.Handle, "model");
        }
        var dest = driver switch { "dsh" => "codex", "codex" => "antigravity", _ => "dsh" };
        var handoff = await Call("switch", recall, dest);
        Check(handoff.Reason == "driver_changed" && handoff.Answer.Text.Contains(word), "handoff");
        var fresh = await Call("new", recall, driver, reset: true, model: defaultModel);
        Check(None(fresh) && fresh.Reason == "explicit_new" && fresh.Answer.Handle != first.Answer.Handle, "reset");
        return true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"{driver} {step} failed: {ex.GetType().Name} {ex.Message}");
        return false;
    }
    finally { await File.WriteAllTextAsync(Path.Combine(root, driver + ".json"), JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true })); }

    void Check(bool valid, string name) { if (!valid) throw new InvalidDataException("check_" + name); }
    static bool None(CliSessionReply r) => r.Answer.Text.Trim().Trim('.', '。', '`', '*').Equals("NONE", StringComparison.OrdinalIgnoreCase);
    async Task<CliSessionReply> Call(string id, string text, string provider, bool workflow = false, bool reset = false, string? model = null)
    {
        step = id;
        if (provider == "antigravity") model ??= Environment.GetEnvironmentVariable("STUDIO_S2_AGY_MODEL");
        var scope = new HubScope(owner, "studio-chat", id, 1, workflow ? HubMode.Workflow : HubMode.Standalone,
            "验收助手", cwd, HubPermissions.None, [], DateTimeOffset.MaxValue, 1, 3, NodeId: workflow ? id : null);
        var install = tools[provider];
        var revision = await LocalCliDiscovery.VersionAsync(install, true, default) ?? "installed";
        var request = new CliSessionInput(scope, id, text, new(provider, revision, model), NewSession: reset,
            PreviousPublicTurnId: workflow || history.Count == 0 ? null : history[^1].Id);
        var launch = new CliLaunch("node", Path.Combine(AppContext.BaseDirectory, "Tools", "StudioCliAgents", "hosted-turn.mjs"),
            provider, install.Executable ?? throw new FileNotFoundException(provider), cwd, "", true, TimeSpan.FromSeconds(120));
        var result = await new CliSessionRunner(state, day).ExecuteAsync(request, launch, [],
            (_, _, _, _) => throw new InvalidOperationException("Unexpected tool"), (window, _) =>
            {
                if (window.Owner != owner || window.SessionId != scope.SessionId || window.BeforeTurn != id) throw new UnauthorizedAccessException();
                var offset = window.AfterTurnExclusive is { } after ? history.FindLastIndex(x => x.Id == after) + 1 :
                    window.FromTurnInclusive is null ? 0 : history.FindIndex(x => x.Id == window.FromTurnInclusive);
                if (window.AfterTurnExclusive != null && offset == 0) throw new InvalidDataException("Unknown delta boundary");
                if (offset < 0) throw new InvalidDataException("Unknown history boundary");
                return Task.FromResult(new CliHistory(window, history.Skip(offset).Select(x => x.Message).ToArray()));
            }, default);
        var handle = result.Answer.Handle;
        var nativeFile = provider switch
        {
            "codex" => Directory.EnumerateFiles(state, $"rollout-{handle}.jsonl", SearchOption.AllDirectories).SingleOrDefault(),
            "dsh" => Directory.EnumerateFiles(state, "session.v4.jsonl.zstd", SearchOption.AllDirectories)
                .SingleOrDefault(p => new DirectoryInfo(Path.GetDirectoryName(p)!).Name == handle),
            _ => Directory.EnumerateFiles(state, $"{handle}.db", SearchOption.AllDirectories)
                .SingleOrDefault(p => new DirectoryInfo(Path.GetDirectoryName(p)!).Name == "conversations")
        };
        Check(nativeFile != null && new FileInfo(nativeFile).Length > 0, "scoped_native_storage");
        if (!workflow) { history.Add((id, new("user", text))); history.Add((id, new("assistant", result.Answer.Text))); }
        rows.Add(new { step, provider, model, result.Reason, result.CreatedAt, result.LastUsedAt, result.Answer.Usage,
            // Hash native handles; retain no native session content in the evidence.
            handleHash = ExternalToolRuntimeBridge.Key(result.Answer.Handle)[..12], scopedNativeStorage = true });
        Console.WriteLine($"{driver} {id} {provider} {result.Reason}");
        return result;
    }
}

sealed class SmokeClock : TimeProvider
{
    public DateTimeOffset Now = DateTimeOffset.Parse("2026-12-10T23:59:00+08:00");
    public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
}
