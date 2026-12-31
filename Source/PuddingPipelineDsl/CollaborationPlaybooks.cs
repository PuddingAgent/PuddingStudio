using PuddingPipelinePolicy.Contracts;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPipelineDsl;

public static class CollaborationPlaybooks
{
    public const string Direct = "pudding-playbook-direct";
    public const string Review = "pudding-playbook-review";
    public const string Parallel = "pudding-playbook-parallel";
    public static bool Contains(string id) => id is Direct or Review or Parallel;

    public static IEnumerable<PipelineGraphDocument> ForWorkspace(string workspace)
    {
        const PipelineApprovalGateMode confirm = PipelineApprovalGateMode.ApproveBeforeHandoff;
        // Generic playbooks have no repository-specific commands. Keep the semantic review
        // and human checkpoints; an empty required check list would always block handoff.
        var reviewGate = new PipelineCompletionGateSpec { RequireL1Pass = false };
        var isolated = new WorkspaceIsolationPolicy
        {
            Mode = WorkspaceIsolationMode.IsolatePerNode,
            FallbackMode = WorkspaceIsolationMode.DirectoryWeakIsolation
        };
        PipelineGraphBuilder Start(string id, string name, string goal) => PipelineGraphBuilder.Create(id, name)
            .InWorkspace(workspace).WithObjective(goal)
            .WithMaxConcurrency(id == Parallel ? 2 : 1)
            .WithDefaultNodeRouteKey(PipelineModelRoutes.InheritWorkspaceDefault)
            .WithDefaultCheckerRouteKey(PipelineModelRoutes.InheritWorkspaceDefault)
            .WithDefaultIsolation(isolated)
            .WithMetadata("template", "collaboration");

        yield return Start(Direct, "单兵直达", "一个人完成小改动与自测，交给你确认。")
            .AddSubAgentNode("deliver", "实施与自测", "完成任务，附上产物位置和实测结果，交给用户确认。",
                "implementer", true, confirm, completionGate: reviewGate)
            .Build();

        yield return Start(Review, "规划 → 实施 → 独立验收", "先确认方案，再由不同的智能体实施和复核，最后由你决定是否通过。")
            .AddSubAgentNode("plan", "规划", "给出范围、方案、风险和可复现的验收步骤，等待用户确认。", "planner", approvalGate: confirm, completionGate: reviewGate)
            .AddSubAgentNode("implement", "实施", "按已确认的方案实施并自测，交付分支、提交和验证记录。", "implementer", true, completionGate: reviewGate)
            .AddSubAgentNode("verify", "独立验收", "独立复核任务要求和实施证据，复测并列出未覆盖项，提交用户终审。",
                "reviewer", approvalGate: confirm, isolation: isolated with { Mode = WorkspaceIsolationMode.ShareSerialWorktree }, completionGate: reviewGate)
            .Connect("plan", "implement").Connect("implement", "verify")
            .Build();

        yield return Start(Parallel, "总控拆卡 → 并行 → 汇合", "总控划分写入范围，两个智能体隔离执行，汇总两份交付后由你确认。")
            .AddSubAgentNode("split", "总控拆卡", "将需求拆成实现与测试两张工作卡，写清各自目标、互斥的文件范围、接口和验收条件。", "coordinator", completionGate: reviewGate)
            .AddSubAgentNode("code", "实现", "只修改实现卡指定的源文件，越界时请求决策。交付可定位的分支和提交。", "implementer", true, completionGate: reviewGate)
            .AddSubAgentNode("tests", "测试", "只修改测试卡指定的测试文件，越界时请求决策。交付可定位的分支和提交。", "tester", true, completionGate: reviewGate)
            .AddSubAgentNode("join", "总控汇合", "核对两份交付及写入范围，列出对应分支、验证缺口、合并步骤与风险，请用户终审。", "coordinator", approvalGate: confirm, completionGate: reviewGate)
            .Connect("split", "code").Connect("split", "tests")
            .Connect("code", "join").Connect("tests", "join")
            .Build();
    }
}
