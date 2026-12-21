using Pudding.TestCommon;

namespace PuddingChatScope.Tests;

[TestClass, TestCategory("Component.PuddingChatScope")]
public sealed class ChatScopeTests
{
    private static readonly ScopedSessionKey Key = new("ws", "alice", SessionScope.TaskBound, "agent", "task");

    [TestMethod]
    public void TaskIdentityIncludesAllFourDimensions()
    {
        ScopedSessionKey[] keys = [Key, Key with { WorkspaceId = "w" }, Key with { OwnerUserId = "bob" },
            Key with { AgentId = "other" }, Key with { TaskId = "other" }];
        Assert.AreEqual(keys.Length, keys.Select(k => k.TaskSessionId()).Distinct().Count());
        Assert.IsFalse((Key with { TaskId = null }).IsValid);
        Assert.IsFalse((Key with { Scope = SessionScope.ResidentMain }).IsValid);
        Assert.IsFalse((Key with { WorkspaceId = ".." }).IsValid);
    }

    [TestMethod]
    public void SameResidentCanOpenTwoWindowsWithoutSharingScope()
    {
        var agent = new ChatAgent("agent", "Resident", null, null, true, false);
        var main = Key with { Scope = SessionScope.ResidentMain, TaskId = null };
        Assert.IsTrue(agent.Allows(main, ChatGrant.Write, ChatOperation.Submit));
        Assert.IsTrue(agent.Allows(Key, ChatGrant.Write, ChatOperation.Submit));
        Assert.IsFalse(agent.Allows(Key, ChatGrant.Read, ChatOperation.Submit));
        Assert.IsFalse(agent.Allows(Key, ChatGrant.None, ChatOperation.History));
        Assert.Throws<InvalidOperationException>(() => main.TaskSessionId());
    }

    [TestMethod]
    public async Task EphemeralLifecycleContract_OnlyExistingHistoryAfterReclaim()
    {
        IEphemeralAgentLifecycleService lifecycle = new EphemeralLifecycleFake();
        var agent = await lifecycle.CreateForTaskAsync("ws", "task", "template", default);
        Assert.IsFalse(agent.Visible(null));
        Assert.IsFalse(agent.Allows(Key with { TaskId = "other" }, ChatGrant.Write, ChatOperation.Open));
        Assert.IsTrue(agent.Allows(Key, ChatGrant.Write, ChatOperation.Create));
        await lifecycle.ReclaimByTaskAsync("ws", "task", default);
        var retired = ((EphemeralLifecycleFake)lifecycle).Agent!;
        Assert.IsFalse(retired.Visible("task"));
        foreach (var op in Enum.GetValues<ChatOperation>())
            Assert.AreEqual(op is ChatOperation.Open or ChatOperation.History, retired.Allows(Key, ChatGrant.Write, op), op.ToString());
        await lifecycle.ReactivateForTaskAsync("ws", "task", "agent", default);
        Assert.IsTrue(((EphemeralLifecycleFake)lifecycle).Agent!.Visible("task"));
    }

    [TestMethod]
    public void LeafReferencesOnlyFrameworkAssemblies()
    {
        var project = System.Xml.Linq.XDocument.Load(Path.Combine(RepoLayout.Root, "Source",
            "PuddingChatScope", "PuddingChatScope.csproj"));
        Assert.AreEqual("__none__", project.Descendants("AllowedProjectReferences").Single().Value);
        Assert.IsEmpty(project.Descendants("ProjectReference"));
        Assert.IsEmpty(project.Descendants("PackageReference"));

        // Coverage instrumentation can reference the netstandard facade.
        var unexpected = typeof(ScopedSessionKey).Assembly.GetReferencedAssemblies()
            .Select(reference => reference.Name ?? string.Empty)
            .Where(name => !name.StartsWith("System.", StringComparison.Ordinal) && name is not ("netstandard" or "mscorlib"))
            .ToArray();
        Assert.IsEmpty(unexpected, string.Join(", ", unexpected));
    }

    private sealed class EphemeralLifecycleFake : IEphemeralAgentLifecycleService
    {
        public ChatAgent? Agent { get; private set; }
        public Task<ChatAgent> CreateForTaskAsync(string workspaceId, string taskId, string templateId, CancellationToken ct)
            => Task.FromResult(Agent = new ChatAgent("agent", "TaskBound", taskId, null, true, false));
        public Task ReclaimByTaskAsync(string workspaceId, string taskId, CancellationToken ct)
        {
            Assert.IsTrue(Agent!.IsBoundTo(taskId));
            Agent = Agent with { ReclaimedAtUtc = DateTimeOffset.UnixEpoch };
            return Task.CompletedTask;
        }
        public Task ReactivateForTaskAsync(string workspaceId, string taskId, string agentId, CancellationToken ct)
        {
            Assert.IsTrue(Agent!.IsBoundTo(taskId));
            Assert.AreEqual(Agent.AgentId, agentId);
            Agent = Agent with { ReclaimedAtUtc = null };
            return Task.CompletedTask;
        }
    }
}
