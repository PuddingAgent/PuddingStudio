using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Observability;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tools;
using PuddingRuntime.Services.Skills;
using System.Threading.Channels;

namespace PuddingRuntimeTests.Tools;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class SubAgentToolTaskPlanningTests
{
    [TestMethod]
    public void SubAgentTool_Uses_Strongly_Typed_Tool_Base()
    {
        Assert.IsTrue(
            typeof(PuddingToolBase<SubAgentToolArgs>).IsAssignableFrom(typeof(SubAgentTool)),
            "SubAgentTool should derive from PuddingToolBase<SubAgentToolArgs>.");
    }

    [TestMethod]
    public async Task ExecuteAsync_StructuredDelegation_RendersProtocolTask()
    {
        var invocation = new RecordingSubAgentInvocationService();
        var services = CreateServices(
            invocation,
            new AllowingDelegationPolicy(),
            CreateStore(depth: 0, maxDepth: 2));
        var tool = new SubAgentTool(services, NullLogger<SubAgentTool>.Instance);

        var result = await tool.ExecuteAsync(CreateRequest("""
        {
          "question": "Which files still have risky TODO markers?",
          "scope": "Source/PuddingAgent and Source/PuddingRuntime",
          "already_known": "Ignore generated bin/obj files.",
          "effort": "quick",
          "stop_condition": "Stop after reporting the first 5 actionable files.",
          "sync": false
        }
        """));

        Assert.IsTrue(result.Success, result.Error);
        Assert.IsNotNull(invocation.LastRequest);
        StringAssert.Contains(invocation.LastRequest!.Task, "QUESTION: Which files still have risky TODO markers?");
        StringAssert.Contains(invocation.LastRequest.Task, "SCOPE: Source/PuddingAgent and Source/PuddingRuntime");
        StringAssert.Contains(invocation.LastRequest.Task, "OUTPUT: SUMMARY, CHANGES, EVIDENCE, RISKS, BLOCKERS");
        Assert.AreEqual("test", invocation.LastRequest.LlmProfile.ProviderId);
        Assert.AreEqual("subagent.conscious", invocation.LastRequest.LlmProfile.ProfileId);
        Assert.AreEqual("test-model", invocation.LastRequest.LlmProfile.ModelId);
        Assert.AreEqual("test-model", invocation.LastRequest.LlmConfig.ModelId);
    }

    [TestMethod]
    public async Task ExecuteAsync_SyncResult_WrapsStructuredOutputContract()
    {
        var invocation = new RecordingSubAgentInvocationService
        {
            NextStatus = "completed",
            NextReply = """
            SUMMARY: Checked the scope.
            CHANGES: none
            EVIDENCE:
            - Source/PuddingRuntime/Tools/BuiltIns/Agents/SubAgentTool.cs:42
            RISKS:
            - Contract drift if schema is not updated.
            BLOCKERS: none
            """
        };
        var services = CreateServices(
            invocation,
            new AllowingDelegationPolicy(),
            CreateStore(depth: 0, maxDepth: 2));
        var tool = new SubAgentTool(services, NullLogger<SubAgentTool>.Instance);

        var result = await tool.ExecuteAsync(CreateRequest("""{"task":"Check protocol output","sync":true}"""));

        Assert.IsTrue(result.Success, result.Error);
        StringAssert.Contains(result.Output, "\"schema\": \"pudding-subagent-result\"");
        StringAssert.Contains(result.Output, "Checked the scope.");
        StringAssert.Contains(result.Output, "Source/PuddingRuntime/Tools/BuiltIns/Agents/SubAgentTool.cs:42");
    }

    [TestMethod]
    public async Task ExecuteAsync_AsyncSpawn_PropagatesTaskPlanningMetadata()
    {
        var invocation = new RecordingSubAgentInvocationService();
        var services = CreateServices(
            invocation,
            new AllowingDelegationPolicy(),
            CreateStore(depth: 1, maxDepth: 2));
        var tool = new SubAgentTool(services, NullLogger<SubAgentTool>.Instance);

        var result = await tool.ExecuteAsync(CreateRequest("""
        {
          "task": "Collect task planning risks.",
          "sync": false,
          "plan_id": "plan_1",
          "task_node_id": "task_1",
          "parent_task_node_id": "task_parent",
          "depth": 1,
          "max_depth": 2,
          "role_in_plan": "researcher"
        }
        """));

        Assert.IsTrue(result.Success, result.Error);
        Assert.IsNotNull(invocation.LastRequest);
        Assert.AreEqual("plan_1", invocation.LastRequest!.TaskPlanId);
        Assert.AreEqual("task_1", invocation.LastRequest.TaskNodeId);
        Assert.AreEqual("task_parent", invocation.LastRequest.ParentTaskNodeId);
        Assert.AreEqual(2, invocation.LastRequest.DelegationDepth);
        Assert.AreEqual(2, invocation.LastRequest.MaxDelegationDepth);
        Assert.AreEqual("researcher", invocation.LastRequest.RoleInPlan);
        Assert.IsFalse(invocation.LastRequest.AllowSubDelegation);
        Assert.AreEqual("Collect task planning risks.", invocation.LastRequest.AssignedObjective);
    }

    [TestMethod]
    public async Task ExecuteAsync_ParentSuppliedExecutionBudgetsAreIgnored()
    {
        var invocation = new RecordingSubAgentInvocationService
        {
            NextStatus = "completed",
        };
        var services = CreateServices(
            invocation,
            new AllowingDelegationPolicy(),
            CreateStore(depth: 0, maxDepth: 2));
        var tool = new SubAgentTool(services, NullLogger<SubAgentTool>.Instance);

        var result = await tool.ExecuteAsync(CreateRequest(
            """{"task":"Inspect the runtime","sync":true,"max_rounds":15,"timeout_seconds":30}"""));

        Assert.IsTrue(result.Success, result.Error);
        Assert.IsNotNull(invocation.LastRequest);
        Assert.IsNull(invocation.LastRequest!.MaxRounds);
        Assert.IsNull(invocation.LastRequest.TimeoutSeconds);
    }

    [TestMethod]
    public async Task ExecuteAsync_BudgetExhaustedResultIsHandledAndExposesResumeIdentity()
    {
        var invocation = new RecordingSubAgentInvocationService
        {
            NextStatus = "budget_exhausted",
            NextReply = "SUMMARY: checkpoint saved\nBLOCKERS: normal budget exhausted",
        };
        var services = CreateServices(
            invocation,
            new AllowingDelegationPolicy(),
            CreateStore(depth: 0, maxDepth: 2));
        var tool = new SubAgentTool(services, NullLogger<SubAgentTool>.Instance);

        var result = await tool.ExecuteAsync(CreateRequest(
            """{"task":"Continue implementation","sync":true,"resume_sub_agent_id":"session_parent-sub-child"}"""));

        Assert.IsTrue(result.Success, result.Error);
        Assert.AreEqual("session_parent-sub-child", invocation.LastRequest?.ResumeSubSessionId);
        StringAssert.Contains(result.Output, "\"status\": \"budget_exhausted\"");
        StringAssert.Contains(result.Output, "\"resumable\": true");
        StringAssert.Contains(result.Output, "\"resumeSubAgentId\": \"session_parent-sub-child\"");
    }

    [TestMethod]
    public async Task ExecuteAsync_ResumeIdentityRejectsBatchMode()
    {
        var invocation = new RecordingSubAgentInvocationService();
        var services = CreateServices(
            invocation,
            new AllowingDelegationPolicy(),
            CreateStore(depth: 0, maxDepth: 2));
        var tool = new SubAgentTool(services, NullLogger<SubAgentTool>.Instance);

        var result = await tool.ExecuteAsync(CreateRequest("""
        {
          "tasks": [{"task_id":"one","task":"Continue"}],
          "resume_sub_agent_id":"session_parent-sub-child"
        }
        """));

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "single task");
        Assert.IsNull(invocation.LastRequest);
    }

    [TestMethod]
    public async Task ExecuteAsync_PropagatesWorkingDirectoryAsExecutionSnapshot()
    {
        var invocation = new RecordingSubAgentInvocationService
        {
            NextStatus = "completed",
        };
        var services = CreateServices(
            invocation,
            new AllowingDelegationPolicy(),
            CreateStore(depth: 0, maxDepth: 2));
        var tool = new SubAgentTool(services, NullLogger<SubAgentTool>.Instance);
        var workingDirectory = Directory.GetCurrentDirectory();
        var arguments = System.Text.Json.JsonSerializer.Serialize(new
        {
            task = "Inspect the runtime",
            sync = true,
            working_directory = workingDirectory,
        });

        var result = await tool.ExecuteAsync(CreateRequest(arguments));

        Assert.IsTrue(result.Success, result.Error);
        Assert.IsNotNull(invocation.LastRequest);
        Assert.AreEqual(workingDirectory, invocation.LastRequest!.WorkingDirectory);
    }

    // 2026-11-15：steer 必须在 task 校验之前可达。
    // 教训：cancel 分支最初放在校验之后，导致「仅传 pool_action」永远被参数校验拦下而不可达。
    [TestMethod]
    public async Task ExecuteAsync_SteerAction_IsReachableWithoutTaskArgument()
    {
        var invocation = new RecordingSubAgentInvocationService { NextStatus = "completed" };
        var services = CreateServices(
            invocation,
            new AllowingDelegationPolicy(),
            CreateStore(depth: 0, maxDepth: 2));
        var tool = new SubAgentTool(services, NullLogger<SubAgentTool>.Instance);

        var result = await tool.ExecuteAsync(CreateRequest(
            """{"pool_action":"steer","sub_agent_id":"sub-x","message":"改成先看 churn"}"""));

        // 本用例不断言最终成功（测试容器里没必要装全量子代理服务），只断言它**没被参数校验拦下**：
        // 只要错误不是「task 或 tasks 是必需的」，就证明分支在校验之前可达。
        Assert.IsFalse(result.Success);
        Assert.IsFalse(
            result.Error?.Contains("是必需的", StringComparison.Ordinal) ?? false,
            $"steer must be reachable before task validation; got: {result.Error}");
    }

    // 2026-11-15：steer 缺正文时，错误必须点名工具 schema 里**真实声明过**的参数名。
    // 旧提示写 message，而 spawn_sub_agent 只声明 steer_message ⇒ 模型照提示传一个被参数绑定丢弃的值，
    // 只能看到同一条错误再来一次，永远修不好（本轮一次真实调用失败暴露）。
    [TestMethod]
    public async Task ExecuteAsync_SteerWithoutMessage_NamesTheDeclaredParameter()
    {
        var invocation = new RecordingSubAgentInvocationService { NextStatus = "completed" };
        var services = CreateServices(
            invocation,
            new AllowingDelegationPolicy(),
            CreateStore(depth: 0, maxDepth: 2));
        var tool = new SubAgentTool(services, NullLogger<SubAgentTool>.Instance);

        var result = await tool.ExecuteAsync(CreateRequest(
            """{"pool_action":"steer","sub_agent_id":"sub-x"}"""));

        Assert.IsFalse(result.Success);
        // 先断言顺序：参数校验必须先于服务解析，否则测试容器里“服务未注册”会提前返回，
        // 把参数错误全部遮住（旧的 reachability 用例就是这样碰巧通过的）。
        // 两条断言刻意分守两件事且顺序固定：变异“错误文案写错”只能打红第二条，
        // 变异“校验放在解析之后”只能打红第一条，两者不会互相代偿。
        Assert.IsFalse(
            result.Error?.Contains("服务未注册", StringComparison.Ordinal) ?? false,
            $"argument validation must run before service resolution; got: {result.Error}");
        Assert.IsTrue(
            result.Error?.Contains("steer_message", StringComparison.Ordinal) ?? false,
            $"steer must name the declared parameter steer_message; got: {result.Error}");
    }

    // 2026-11-14：未显式指定时继承父代理 cwd。
    // 旧行为回落到工作区根，子代理的相对路径全部失效（§九实测）。
    [TestMethod]
    public async Task ExecuteAsync_InheritsParentWorkingDirectory_WhenNotSpecified()
    {
        var invocation = new RecordingSubAgentInvocationService { NextStatus = "completed" };
        var services = CreateServices(
            invocation,
            new AllowingDelegationPolicy(),
            CreateStore(depth: 0, maxDepth: 2));
        var tool = new SubAgentTool(services, NullLogger<SubAgentTool>.Instance);
        var parentWorkingDirectory = Path.Combine(Directory.GetCurrentDirectory(), "repo-root");

        var result = await tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "call-1",
            ArgumentsJson = """{"task":"Inspect the runtime","sync":true}""",
            Context = new ToolExecutionContext
            {
                AgentInstanceId = "agent_parent",
                WorkspaceId = "workspace_1",
                SessionId = "session_parent",
                WorkingDirectory = parentWorkingDirectory,
            },
        });

        Assert.IsTrue(result.Success, result.Error);
        Assert.IsNotNull(invocation.LastRequest);
        Assert.AreEqual(
            parentWorkingDirectory,
            invocation.LastRequest!.WorkingDirectory,
            "未指定 working_directory 时必须继承父代理 cwd，而不是回落到工作区根");
    }

    // 反向对照：显式值优先，继承不得覆盖调用方明确指定的目录。
    [TestMethod]
    public void ResolveWorkingDirectory_ExplicitWinsOverInherited()
    {
        Assert.AreEqual("/explicit", SubAgentTool.ResolveWorkingDirectory("/explicit", "/parent"));
        Assert.AreEqual("/parent", SubAgentTool.ResolveWorkingDirectory(null, "/parent"));
        Assert.AreEqual("/parent", SubAgentTool.ResolveWorkingDirectory("   ", "/parent"));
        Assert.IsNull(SubAgentTool.ResolveWorkingDirectory(null, null), "两边都空时保持 null，不凭空造值");
    }

    [TestMethod]
    public async Task ExecuteAsync_PreservesOriginAndContextIsolationArguments()
    {
        var invocation = new RecordingSubAgentInvocationService
        {
            NextStatus = "completed",
        };
        var services = CreateServices(
            invocation,
            new AllowingDelegationPolicy(),
            CreateStore(depth: 0, maxDepth: 2));
        var tool = new SubAgentTool(services, NullLogger<SubAgentTool>.Instance);

        var result = await tool.ExecuteAsync(CreateRequest("""
        {
          "task": "Inspect the runtime",
          "sync": true,
          "origin_tool_id": "smart_develop",
          "reuse_parent_context": false
        }
        """));

        Assert.IsTrue(result.Success, result.Error);
        Assert.IsNotNull(invocation.LastRequest);
        Assert.AreEqual("smart_develop", invocation.LastRequest!.OriginToolId);
        Assert.IsNull(invocation.LastRequest.ParentContextSnapshot);
    }

    [TestMethod]
    public async Task ExecuteAsync_PreservesExplicitPoolRoutingArgument()
    {
        var invocation = new RecordingSubAgentInvocationService();
        var services = CreateServices(
            invocation,
            new AllowingDelegationPolicy(),
            CreateStore(depth: 0, maxDepth: 2));
        var tool = new SubAgentTool(services, NullLogger<SubAgentTool>.Instance);

        var result = await tool.ExecuteAsync(CreateRequest("""
        {
          "task": "Inspect the runtime",
          "sync": true,
          "pool_name": "developer"
        }
        """));

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "SubAgentPool");
        Assert.IsNull(invocation.LastRequest);
    }

    [TestMethod]
    public async Task ExecuteAsync_NestedDelegationKeepsPersistentConfigurationOwner()
    {
        var invocation = new RecordingSubAgentInvocationService
        {
            NextStatus = "completed",
        };
        var services = CreateServices(
            invocation,
            new AllowingDelegationPolicy(),
            CreateStore(depth: 1, maxDepth: 2));
        var tool = new SubAgentTool(services, NullLogger<SubAgentTool>.Instance);
        var request = CreateRequest(
            """{"task":"Inspect missing evidence","sync":true,"depth":1,"max_depth":2}""");
        request = request with
        {
            Context = request.Context with
            {
                AgentInstanceId = "ephemeral-planner-session",
                ConfigurationAgentInstanceId = "persistent-root-agent",
            },
        };

        var result = await tool.ExecuteAsync(request);

        Assert.IsTrue(result.Success, result.Error);
        Assert.IsNotNull(invocation.LastRequest);
        Assert.AreEqual("persistent-root-agent", invocation.LastRequest!.ParentAgentInstanceId);
        Assert.AreEqual("ephemeral-planner-session", invocation.LastRequest.ParentAgentId);
    }

    [TestMethod]
    public async Task ExecuteAsync_DeniesSpawnAtMaxDepth()
    {
        var invocation = new RecordingSubAgentInvocationService();
        var services = CreateServices(
            invocation,
            new DenyingDelegationPolicy("delegation_denied:max_depth_reached"),
            CreateStore(depth: 2, maxDepth: 2));
        var tool = new SubAgentTool(services, NullLogger<SubAgentTool>.Instance);

        var result = await tool.ExecuteAsync(CreateRequest("""
        {
          "task": "Spawn below max depth.",
          "sync": false,
          "plan_id": "plan_1",
          "task_node_id": "task_1",
          "depth": 2,
          "max_depth": 2
        }
        """));

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "delegation_denied:max_depth_reached");
        Assert.IsNull(invocation.LastRequest);
    }

    [TestMethod]
    public async Task ExecuteAsync_RouteResolutionFailure_FallsBackOnceWithAdvisory()
    {
        var invocation = new RecordingSubAgentInvocationService
        {
            NextStatus = "completed",
        };
        var resolver = new SelectiveLlmResolver("bad/model-x");
        var services = CreateServices(
            invocation,
            new AllowingDelegationPolicy(),
            CreateStore(depth: 0, maxDepth: 2),
            resolver);
        var tool = new SubAgentTool(services, NullLogger<SubAgentTool>.Instance);

        var result = await tool.ExecuteAsync(CreateRequest(
            """{"task":"Route fallback probe","sync":true,"model":"bad/model-x"}"""));

        Assert.IsTrue(result.Success, result.Error);
        StringAssert.Contains(result.Output, "模型路由回退告警");
        StringAssert.Contains(result.Output, "bad/model-x");
        StringAssert.Contains(result.Output, "deepseek/deepseek-flash");
        Assert.IsNotNull(invocation.LastRequest);
        Assert.AreEqual("deepseek", invocation.LastRequest!.LlmProfile.ProviderId);
        Assert.AreEqual("deepseek-flash", invocation.LastRequest.LlmProfile.ModelId);
        Assert.AreEqual(2, resolver.Calls);
    }

    [TestMethod]
    public async Task ExecuteAsync_RouteResolutionFailure_FallbackAlsoFails_ReportsOriginalErrorWithAttempt()
    {
        var invocation = new RecordingSubAgentInvocationService();
        var resolver = new SelectiveLlmResolver("bad/model-x", "deepseek/deepseek-flash");
        var services = CreateServices(
            invocation,
            new AllowingDelegationPolicy(),
            CreateStore(depth: 0, maxDepth: 2),
            resolver);
        var tool = new SubAgentTool(services, NullLogger<SubAgentTool>.Instance);

        var result = await tool.ExecuteAsync(CreateRequest(
            """{"task":"Route fallback probe","sync":true,"model":"bad/model-x"}"""));

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "bad/model-x");
        StringAssert.Contains(result.Error, "deepseek/deepseek-flash");
        Assert.IsNull(invocation.LastRequest);
        Assert.AreEqual(2, resolver.Calls);
    }

    [TestMethod]
    public async Task ExecuteAsync_ModelEqualsFallback_DoesNotRetryFallback()
    {
        var invocation = new RecordingSubAgentInvocationService();
        var resolver = new SelectiveLlmResolver("deepseek/deepseek-flash");
        var services = CreateServices(
            invocation,
            new AllowingDelegationPolicy(),
            CreateStore(depth: 0, maxDepth: 2),
            resolver);
        var tool = new SubAgentTool(services, NullLogger<SubAgentTool>.Instance);

        var result = await tool.ExecuteAsync(CreateRequest(
            """{"task":"Route fallback probe","sync":true,"model":"deepseek/deepseek-flash"}"""));

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "not registered");
        Assert.AreEqual(1, resolver.Calls);
        Assert.IsNull(invocation.LastRequest);
    }

    private static IServiceProvider CreateServices(
        RecordingSubAgentInvocationService invocation,
        ITaskDelegationPolicy policy,
        ITaskPlanStore store,
        ILlmResolver? resolver = null,
        ISessionStateManager? sessionState = null)
    {
        var services = new ServiceCollection()
            .AddSingleton<ILlmResolver>(resolver ?? new FakeLlmResolver())
            .AddSingleton<ISubAgentInvocationService>(invocation)
            .AddSingleton<ITaskDelegationPolicy>(policy)
            .AddSingleton<ITaskPlanStore>(store);
        if (sessionState is not null)
            services.AddSingleton(sessionState);
        return services.BuildServiceProvider();
    }

    private static ToolExecutionRequest CreateRequest(string input) => new()
    {
        ToolCallId = "call-1",
        ArgumentsJson = input,
        Context = new ToolExecutionContext
        {
            AgentInstanceId = "agent_parent",
            WorkspaceId = "workspace_1",
            SessionId = "session_parent",
        },
    };

    private static FakeTaskPlanStore CreateStore(int depth, int maxDepth)
    {
        var plan = new TaskPlanRun
        {
            PlanId = "plan_1",
            WorkspaceId = "workspace_1",
            RootSessionId = "session_parent",
            LeaderAgentId = "agent_parent",
            MaxDelegationDepth = maxDepth,
        };
        var node = new TaskNode
        {
            TaskNodeId = "task_1",
            PlanId = "plan_1",
            Depth = depth,
        };

        return new FakeTaskPlanStore(plan, node);
    }

    private sealed class RecordingSubAgentInvocationService : ISubAgentInvocationService
    {
        public SubAgentInvocationRequest? LastRequest { get; private set; }
        public string NextStatus { get; init; } = "running";
        public string? NextReply { get; init; }

        public Task<SubAgentInvocationResult> InvokeAsync(SubAgentInvocationRequest request, CancellationToken ct = default)
        {
            LastRequest = request;
            return Task.FromResult(new SubAgentInvocationResult
            {
                SubSessionId = "session_parent-sub-child",
                TaskId = request.TaskNodeId,
                Status = NextStatus,
                Reply = NextReply,
            });
        }

        public Task<SubAgentBatchInvocationResult> InvokeBatchAsync(
            SubAgentBatchInvocationRequest request,
            CancellationToken ct = default)
        {
            return Task.FromResult(new SubAgentBatchInvocationResult
            {
                BatchId = "subbatch-test",
                Status = "running",
                Results = request.Tasks
                    .Select(task => new SubAgentInvocationResult
                    {
                        SubSessionId = $"session_parent-sub-{task.TaskId}",
                        Status = "running",
                    })
                    .ToArray(),
            });
        }
    }

    /// <summary>
    /// 按路由名选择性失败的解析器：命中的路由抛 InvalidOperationException（复现路由解析失败），
    /// 其余路由按 'providerId/modelId' 正常解析。Calls 记录解析次数。
    /// </summary>
    private sealed class SelectiveLlmResolver(params string[] failingRoutes) : ILlmResolver
    {
        public int Calls { get; private set; }

        public Task<ResolvedLlmRoute> ResolveRouteAsync(
            string? modelRoute = null,
            IReadOnlyCollection<string>? requiredCapabilityTags = null,
            CancellationToken ct = default)
        {
            Calls++;
            if (modelRoute is not null
                && failingRoutes.Contains(modelRoute, StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"LLM route '{modelRoute}' is not registered under any enabled provider.");
            }

            var route = string.IsNullOrWhiteSpace(modelRoute)
                ? "deepseek/deepseek-flash"
                : modelRoute;
            var parts = route.Split('/', 2, StringSplitOptions.TrimEntries);
            var providerId = parts.Length == 2 ? parts[0] : "deepseek";
            var modelId = parts.Length == 2 ? parts[1] : parts[0];
            return Task.FromResult(new ResolvedLlmRoute
            {
                ProviderId = providerId,
                ModelId = modelId,
                Config = new LlmConfig
                {
                    Endpoint = "https://example.invalid/v1",
                    ModelId = modelId,
                },
            });
        }
    }

    // ════════════════════════════════════════════════════════════
    // 续跑继承原模型路由（P1，2026-11-21）
    // ════════════════════════════════════════════════════════════

    [TestMethod]
    public async Task ExecuteAsync_ResumeWithoutModel_InheritsOriginalSubAgentModelRoute()
    {
        var invocation = new RecordingSubAgentInvocationService();
        var services = CreateServices(
            invocation,
            new AllowingDelegationPolicy(),
            CreateStore(depth: 0, maxDepth: 2),
            sessionState: new StubSessionStateManager([
                CreateStatus("session_parent-sub-child", "gpt-6.2-sol"),
            ]));
        var tool = new SubAgentTool(services, NullLogger<SubAgentTool>.Instance);

        var result = await tool.ExecuteAsync(CreateRequest(
            """{"task":"Continue implementation","sync":false,"resume_sub_agent_id":"session_parent-sub-child"}"""));

        Assert.IsTrue(result.Success, result.Error);
        Assert.IsNotNull(invocation.LastRequest);
        Assert.AreEqual(
            "gpt-6.2-sol",
            invocation.LastRequest!.LlmProfile.ModelId,
            "续跑未显式指定 model 时必须继承原子代理的模型，而不是回到平台默认。");
        Assert.AreEqual("gpt-6.2-sol", invocation.LastRequest.LlmConfig.ModelId);
    }

    [TestMethod]
    public async Task ExecuteAsync_ResumeWithExplicitModel_DoesNotInheritAndExplicitWins()
    {
        var invocation = new RecordingSubAgentInvocationService();
        var services = CreateServices(
            invocation,
            new AllowingDelegationPolicy(),
            CreateStore(depth: 0, maxDepth: 2),
            sessionState: new StubSessionStateManager([
                CreateStatus("session_parent-sub-child", "gpt-6.2-sol"),
            ]));
        var tool = new SubAgentTool(services, NullLogger<SubAgentTool>.Instance);

        var result = await tool.ExecuteAsync(CreateRequest("""
        {
          "task": "Continue implementation",
          "sync": false,
          "resume_sub_agent_id": "session_parent-sub-child",
          "model": "deepseek/deepseek-flash"
        }
        """));

        Assert.IsTrue(result.Success, result.Error);
        Assert.IsNotNull(invocation.LastRequest);
        Assert.AreEqual(
            "deepseek-flash",
            invocation.LastRequest!.LlmProfile.ModelId,
            "显式传 model 是调用方明确意图，不得被继承逻辑覆盖。");
    }

    [TestMethod]
    public async Task ExecuteAsync_ResumeWithUnknownOriginalModel_WarnsInsteadOfSilentSwitch()
    {
        var invocation = new RecordingSubAgentInvocationService
        {
            NextStatus = "completed",
            NextReply = "SUMMARY: resumed\nBLOCKERS: none",
        };
        var services = CreateServices(
            invocation,
            new AllowingDelegationPolicy(),
            CreateStore(depth: 0, maxDepth: 2),
            sessionState: new StubSessionStateManager([]));
        var tool = new SubAgentTool(services, NullLogger<SubAgentTool>.Instance);

        var result = await tool.ExecuteAsync(CreateRequest(
            """{"task":"Continue implementation","sync":true,"resume_sub_agent_id":"session_parent-sub-child"}"""));

        Assert.IsTrue(result.Success, result.Error);
        Assert.AreEqual("test-model", invocation.LastRequest?.LlmProfile.ModelId);
        StringAssert.Contains(
            result.Output,
            "续跑未能继承原模型路由",
            "查不到原模型时必顶必须显式告警 —— 「静默换模型」正是本缺陷本体。");
    }

    private static SubAgentStatus CreateStatus(string subSessionId, string? modelId) => new()
    {
        RunId = "run-1",
        ParentSessionId = "session_parent",
        SubSessionId = subSessionId,
        Status = "completed",
        ModelId = modelId,
        TaskSummary = "stub",
        SpawnedAt = DateTimeOffset.UnixEpoch,
    };

    /// <summary>
    /// 只实现 <see cref="GetSubAgentsAsync"/> 与运行计数；其余成员一律抛 NotSupportedException，
    /// 以免测试静默依赖未预期的调用路径。
    /// </summary>
    private sealed class StubSessionStateManager(IReadOnlyList<SubAgentStatus> subAgents) : ISessionStateManager
    {
        public Task<IReadOnlyList<SubAgentStatus>> GetSubAgentsAsync(
            string sessionId, CancellationToken ct = default) => Task.FromResult(subAgents);

        // 本档只测任务规划元数据映射，不涉及清理：返回 0 即可。
        public Task<int> RemoveSubAgentProjectionsAsync(
            string parentSessionId, IReadOnlyCollection<string> subSessionIds, CancellationToken ct = default)
            => Task.FromResult(0);

        public Task<int> GetRunningSubAgentDescendantCountAsync(
            string rootSessionId, CancellationToken ct = default) => Task.FromResult(0);

        public Task<int> GetRunningSubAgentCountAsync(
            string parentSessionId, CancellationToken ct = default) => Task.FromResult(0);

        public Task<long> AppendAsync(
            string sessionId, string workspaceId, ServerSentEventFrame frame,
            CancellationToken ct = default, RuntimeTraceContext? trace = null,
            string? component = null, string? operation = null) => throw new NotSupportedException();

        public ChannelReader<ServerSentEventFrame>? Subscribe(string sessionId) => throw new NotSupportedException();

        public void Unsubscribe(string sessionId, ChannelReader<ServerSentEventFrame> reader) => throw new NotSupportedException();

        public ChannelReader<SessionNotification> SubscribeWorkspace(string workspaceId) => throw new NotSupportedException();

        public void UnsubscribeWorkspace(string workspaceId, ChannelReader<SessionNotification> reader) => throw new NotSupportedException();

        public Task<SessionState> GetSessionStateAsync(string sessionId, CancellationToken ct = default) => throw new NotSupportedException();

        public void Restore(string sessionId, SessionState state) => throw new NotSupportedException();

        public Task TrackSubAgentStartAsync(
            string parentSessionId, SubAgentSpawnInfo info, CancellationToken ct = default) => throw new NotSupportedException();

        public Task TrackSubAgentCompleteAsync(
            string subSessionId, SubAgentResult result, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<int> RecoverInterruptedSubAgentsAsync(
            DateTimeOffset startedBeforeUtc, int maxRows, CancellationToken ct = default) => throw new NotSupportedException();

        public Task MarkStreamCompleteAsync(string sessionId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task MarkSessionClosedAsync(string sessionId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<SessionTraceReport> GetTraceReportAsync(
            string sessionId, bool includeSubAgents = false, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeLlmResolver : ILlmResolver
    {
        public Task<ResolvedLlmRoute> ResolveRouteAsync(
            string? modelRoute = null,
            IReadOnlyCollection<string>? requiredCapabilityTags = null,
            CancellationToken ct = default)
        {
            var route = string.IsNullOrWhiteSpace(modelRoute)
                ? ["test", "test-model"]
                : modelRoute.Split('/', 2, StringSplitOptions.TrimEntries);
            var providerId = route.Length == 2 ? route[0] : "test";
            var modelId = route.Length == 2 ? route[1] : route[0];
            return Task.FromResult(new ResolvedLlmRoute
            {
                ProviderId = providerId,
                ModelId = modelId,
                Config = CreateConfig(modelId),
            });
        }

        private static LlmConfig CreateConfig(string? modelId) => new()
        {
            Endpoint = "https://example.invalid/v1",
            ModelId = modelId ?? "test-model",
        };
    }

    private sealed class AllowingDelegationPolicy : ITaskDelegationPolicy
    {
        public Task<TaskDelegationDecision> CanSplitAsync(TaskNode node, TaskPlanRun plan, CancellationToken ct = default)
            => Task.FromResult(Allow(node, plan));

        public Task<TaskDelegationDecision> CanAssignAsync(
            TaskNode node,
            TaskPlanRun plan,
            TaskAssignmentKinds assignmentKind,
            CancellationToken ct = default)
            => Task.FromResult(Allow(node, plan));

        public Task<TaskDelegationDecision> CanCreateTeamAgentAsync(TaskPlanRun plan, TaskNode? currentNode, CancellationToken ct = default)
            => Task.FromResult(Allow(currentNode ?? new TaskNode { TaskNodeId = "root", PlanId = plan.PlanId }, plan));

        private static TaskDelegationDecision Allow(TaskNode node, TaskPlanRun plan) => new()
        {
            Allowed = true,
            Reason = "allowed",
            CurrentDepth = node.Depth,
            MaxDepth = plan.MaxDelegationDepth,
        };
    }

    private sealed class DenyingDelegationPolicy(string reason) : ITaskDelegationPolicy
    {
        public Task<TaskDelegationDecision> CanSplitAsync(TaskNode node, TaskPlanRun plan, CancellationToken ct = default)
            => Task.FromResult(Deny(node, plan));

        public Task<TaskDelegationDecision> CanAssignAsync(
            TaskNode node,
            TaskPlanRun plan,
            TaskAssignmentKinds assignmentKind,
            CancellationToken ct = default)
            => Task.FromResult(Deny(node, plan));

        public Task<TaskDelegationDecision> CanCreateTeamAgentAsync(TaskPlanRun plan, TaskNode? currentNode, CancellationToken ct = default)
            => Task.FromResult(Deny(currentNode ?? new TaskNode { TaskNodeId = "root", PlanId = plan.PlanId }, plan));

        private TaskDelegationDecision Deny(TaskNode node, TaskPlanRun plan) => new()
        {
            Allowed = false,
            Reason = reason,
            CurrentDepth = node.Depth,
            MaxDepth = plan.MaxDelegationDepth,
        };
    }

    private sealed class FakeTaskPlanStore(TaskPlanRun plan, TaskNode node) : ITaskPlanStore
    {
        public Task<TaskPlanRun> CreatePlanAsync(TaskPlanCreateRequest request, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<TaskPlanRun?> GetPlanAsync(string planId, CancellationToken ct = default) =>
            Task.FromResult(plan.PlanId == planId ? plan : null);

        public Task<IReadOnlyList<TaskPlanRun>> QueryPlansAsync(TaskPlanQuery query, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<TaskNode> CreateNodeAsync(TaskNodeCreateRequest request, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<TaskNode?> GetNodeAsync(string taskNodeId, CancellationToken ct = default) =>
            Task.FromResult(node.TaskNodeId == taskNodeId ? node : null);

        public Task<IReadOnlyList<TaskNode>> QueryNodesAsync(TaskNodeQuery query, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<TaskNode> UpdateNodeStatusAsync(TaskNodeStatusUpdateRequest request, CancellationToken ct = default) =>
            throw new NotImplementedException();
    }
}
