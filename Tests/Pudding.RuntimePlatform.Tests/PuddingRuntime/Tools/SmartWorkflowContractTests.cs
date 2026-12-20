using System.Text.Json;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tools;
using PuddingRuntime.Services;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntimeTests.Tools;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class SmartWorkflowContractTests
{
    private const string ValidDetailedReport = """
        SUMMARY:
        The requested work completed with a concrete outcome, a bounded scope, and enough detail for the parent Agent to use without repeating the delegated task.
        CHANGES:
        none — this contract-test response does not mutate files, but it explicitly records the inspected scope and intended behavior.
        EVIDENCE:
        Verified the delegated behavior using an exact command and a concrete source reference at E:\workspace\Source\Component.cs:42; the observed result matched the expected contract and produced a reproducible record.
        RISKS:
        The response is synthetic test evidence; live provider formatting and runtime integration remain covered by their dedicated execution tests.
        BLOCKERS:
        none — all required inputs and execution services were available to the test.
        """;

    [TestMethod]
    public void AllSmartWorkflowArgumentsUseTaskAsPrimaryInstruction()
    {
        Type[] argumentTypes =
        [
            typeof(SmartExploreArgs),
            typeof(SmartResearchArgs),
            typeof(SmartPlanArgs),
            typeof(SmartReviewArgs),
            typeof(SmartDevelopArgs),
            typeof(SmartDeployArgs),
            typeof(SmartTestArgs),
        ];

        foreach (var argumentType in argumentTypes)
        {
            Assert.IsNotNull(
                argumentType.GetProperty(nameof(SmartWorkflowArgs.Task)),
                $"{argumentType.Name} must expose task.");
            Assert.IsNull(argumentType.GetProperty("What"));
            Assert.IsNull(argumentType.GetProperty("Goal"));
            Assert.IsNull(argumentType.GetProperty("Question"));
            Assert.IsNull(argumentType.GetProperty("Target"));
        }
    }

    [TestMethod]
    [DataRow("question")]
    [DataRow("what")]
    [DataRow("query")]
    public async Task SmartWorkflowAcceptsLegacyInstructionAliasesWithoutExposingThemInSchema(
        string alias)
    {
        const string instruction = "Research the runtime delegation contract and report concrete evidence.";
        var recorder = new RecordingToolExecutionService();
        var services = new ServiceCollection()
            .AddSingleton<IPuddingToolExecutionService>(recorder)
            .BuildServiceProvider();
        var tool = new SmartResearchTool(
            services,
            NullLogger<SmartResearchTool>.Instance);
        var arguments = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            [alias] = instruction,
            ["already_known"] = "The caller already found the context pipeline.",
            ["effort"] = "medium",
        });

        var result = await tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = $"smart-alias-{alias}",
            ArgumentsJson = arguments,
            Context = new ToolExecutionContext
            {
                WorkspaceId = "workspace",
                SessionId = "session",
                AgentInstanceId = "agent",
            },
        });

        Assert.IsTrue(result.Success, result.Error);
        using var delegatedArguments = JsonDocument.Parse(recorder.ArgumentsJson!);
        StringAssert.Contains(
            delegatedArguments.RootElement.GetProperty("task").GetString(),
            instruction);

        var publicParameterNames = tool.Descriptor.Parameters.Properties
            .Select(parameter => parameter.Name)
            .ToArray();
        CollectionAssert.Contains(publicParameterNames, "task");
        CollectionAssert.DoesNotContain(publicParameterNames, "question");
        CollectionAssert.DoesNotContain(publicParameterNames, "what");
        CollectionAssert.DoesNotContain(publicParameterNames, "query");
    }

    [TestMethod]
    public void RuntimeAssemblyExposesOnlyCanonicalSmartWorkflowToolIds()
    {
        var smartToolIds = typeof(SmartExploreTool).Assembly.GetTypes()
            .Select(type => type.GetCustomAttribute<ToolAttribute>())
            .Where(attribute => attribute?.Id.StartsWith("smart_", StringComparison.Ordinal) == true)
            .Select(attribute => attribute!.Id)
            .OrderBy(toolId => toolId, StringComparer.Ordinal)
            .ToArray();

        CollectionAssert.AreEquivalent(
            new[]
            {
                "smart_deploy",
                "smart_develop",
                "smart_explore",
                "smart_plan",
                "smart_research",
                "smart_review",
                "smart_test",
            },
            smartToolIds);
        CollectionAssert.DoesNotContain(smartToolIds, "smart_search");
        CollectionAssert.DoesNotContain(smartToolIds, "smart_query_session_log");
    }

    [TestMethod]
    public async Task SmartPlanDoesNotExposeOrForwardExecutionBudget()
    {
        var recorder = new RecordingToolExecutionService();
        var services = new ServiceCollection()
            .AddSingleton<IPuddingToolExecutionService>(recorder)
            .BuildServiceProvider();
        var tool = new SmartPlanTool(services, NullLogger<SmartPlanTool>.Instance);

        var result = await tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "smart-plan",
            ArgumentsJson = JsonSerializer.Serialize(new
            {
                task = "Plan the runtime hardening work. " + new string('x', 520),
            }),
            Context = new ToolExecutionContext
            {
                WorkspaceId = "workspace",
                SessionId = "session",
                AgentInstanceId = "agent",
            },
        });

        Assert.IsTrue(result.Success, result.Error);
        using var document = JsonDocument.Parse(recorder.ArgumentsJson!);
        Assert.IsFalse(document.RootElement.TryGetProperty("max_rounds", out _));
        Assert.IsFalse(document.RootElement.TryGetProperty("timeout_seconds", out _));
        Assert.IsFalse(document.RootElement.GetProperty("allow_sub_delegation").GetBoolean());
        Assert.AreEqual(0, document.RootElement.GetProperty("depth").GetInt32());
        Assert.AreEqual(2, document.RootElement.GetProperty("max_depth").GetInt32());
        Assert.IsFalse(document.RootElement.GetProperty("reuse_parent_context").GetBoolean());
        Assert.IsFalse(document.RootElement.TryGetProperty("pool_name", out _));
        var planTools = document.RootElement.GetProperty("tools").GetString();
        StringAssert.Contains(planTools, "file_read");
        Assert.IsFalse(planTools!.Contains("file_write", StringComparison.Ordinal));
        Assert.IsFalse(planTools.Contains("shell", StringComparison.Ordinal));
        Assert.IsFalse(planTools.Contains("smart_explore", StringComparison.Ordinal));
        Assert.AreEqual(SubAgentExposure.MainAgentOnly, tool.Descriptor.SubAgentExposure);
    }

    [TestMethod]
    public async Task SmartDevelopUsesFreshIsolatedChildWithBoundedToolSet()
    {
        var recorder = new RecordingToolExecutionService();
        var services = new ServiceCollection()
            .AddSingleton<IPuddingToolExecutionService>(recorder)
            .BuildServiceProvider();
        var tool = new SmartDevelopTool(
            services,
            NullLogger<SmartDevelopTool>.Instance);

        var result = await tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "smart-develop-isolated",
            ArgumentsJson = """{"task":"In Source/Foo/Bar.cs, implement one atomic change"}""",
            Context = new ToolExecutionContext
            {
                WorkspaceId = "workspace",
                SessionId = "session",
                AgentInstanceId = "agent",
            },
        });

        Assert.IsTrue(result.Success, result.Error);
        using var document = JsonDocument.Parse(recorder.ArgumentsJson!);
        Assert.IsFalse(document.RootElement.GetProperty("reuse_parent_context").GetBoolean());
        Assert.IsFalse(document.RootElement.TryGetProperty("pool_name", out _));
        var tools = document.RootElement.GetProperty("tools").GetString()!
            .Split(',', StringSplitOptions.RemoveEmptyEntries);
        Assert.IsLessThanOrEqualTo(16, tools.Length);
        CollectionAssert.Contains(tools, "file_read");
        CollectionAssert.Contains(tools, "file_patch");
        CollectionAssert.Contains(tools, "terminal_start");
        CollectionAssert.DoesNotContain(tools, "shell");
        CollectionAssert.DoesNotContain(tools, "search_memory");
    }

    [TestMethod]
    public async Task SmartWorkflowDoesNotFallbackUnlessCallerOptsIn()
    {
        var recorder = new RecordingToolExecutionService();
        recorder.Responses.Enqueue(ToolExecutionResult.Fail("HTTP 503"));
        var services = new ServiceCollection()
            .AddSingleton<IPuddingToolExecutionService>(recorder)
            .BuildServiceProvider();
        var tool = new SmartDevelopTool(
            services,
            NullLogger<SmartDevelopTool>.Instance);
        var context = new ToolExecutionContext
        {
            WorkspaceId = "workspace",
            SessionId = "session",
            AgentInstanceId = "agent",
        };

        var primaryOnly = await tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "smart-develop-no-fallback",
            ArgumentsJson = """{"task":"In Source/Foo/Bar.cs, implement one atomic change"}""",
            Context = context,
        });

        Assert.IsFalse(primaryOnly.Success);
        Assert.AreEqual(1, recorder.CallCount);

        recorder.Responses.Enqueue(ToolExecutionResult.Fail("HTTP 503"));
        recorder.Responses.Enqueue(ToolExecutionResult.Ok(recorder.ResponseOutput));
        var explicitFallback = await tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "smart-develop-explicit-fallback",
            ArgumentsJson = """{"task":"In Source/Foo/Bar.cs, implement one atomic change","allow_fallback":true}""",
            Context = context,
        });

        Assert.IsTrue(explicitFallback.Success, explicitFallback.Error);
        Assert.AreEqual(3, recorder.CallCount);
        using var fallbackArguments = JsonDocument.Parse(recorder.ArgumentsJson!);
        Assert.AreEqual(
            "deepseek/deepseek-flash",
            fallbackArguments.RootElement.GetProperty("model").GetString());
    }

    [TestMethod]
    public async Task SmartWorkflowPreservesSpawnEnvelopeWhenSubAgentIsClassifiedAsFailed()
    {
        var spawnEnvelope = JsonSerializer.Serialize(new
        {
            schema = "pudding-subagent-result",
            version = 1,
            subAgentId = "sub-session-failed",
            runId = "run-failed",
            status = "failed",
            rawOutput = ValidDetailedReport,
            error = "recoverable tool error was retained by terminal classification",
        });
        var recorder = new RecordingToolExecutionService();
        recorder.Responses.Enqueue(new ToolExecutionResult
        {
            Success = false,
            Output = spawnEnvelope,
            Error = "recoverable tool error was retained by terminal classification",
            ExitCode = 1,
        });
        var services = new ServiceCollection()
            .AddSingleton<IPuddingToolExecutionService>(recorder)
            .BuildServiceProvider();
        var tool = new SmartExploreTool(services, NullLogger<SmartExploreTool>.Instance);

        var result = await tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "smart-preserve-failed-envelope",
            ArgumentsJson = """{"task":"In Source/PuddingRuntime, inspect the terminal classification"}""",
            Context = new ToolExecutionContext
            {
                WorkspaceId = "workspace",
                SessionId = "session",
                AgentInstanceId = "agent",
            },
        });

        Assert.IsFalse(result.Success);
        Assert.AreEqual(spawnEnvelope, result.Output);
        StringAssert.Contains(result.Error, "sub-agent FAILED");
    }

    [TestMethod]
    public async Task SmartExploreRequiresSelfContainedVerifiedEvidencePackage()
    {
        var recorder = new RecordingToolExecutionService();
        var services = new ServiceCollection()
            .AddSingleton<IPuddingToolExecutionService>(recorder)
            .BuildServiceProvider();
        var tool = new SmartExploreTool(
            services,
            NullLogger<SmartExploreTool>.Instance);

        var result = await tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "smart-explore",
            ArgumentsJson = """{"task":"In Source/PuddingRuntime, locate and explain the heartbeat implementation","max_results":8}""",
            Context = new ToolExecutionContext
            {
                WorkspaceId = "workspace",
                SessionId = "session",
                AgentInstanceId = "agent",
            },
        });

        Assert.IsTrue(result.Success, result.Error);
        using var document = JsonDocument.Parse(recorder.ArgumentsJson!);
        Assert.IsFalse(document.RootElement.TryGetProperty("timeout_seconds", out _));
        Assert.IsFalse(document.RootElement.TryGetProperty("max_rounds", out _));
        Assert.IsFalse(document.RootElement.GetProperty("allow_sub_delegation").GetBoolean());
        var exploreTools = document.RootElement.GetProperty("tools").GetString();
        StringAssert.Contains(exploreTools, "file_read");
        Assert.IsFalse(exploreTools!.Contains("file_write", StringComparison.Ordinal));
        Assert.IsFalse(exploreTools.Contains("shell", StringComparison.Ordinal));
        Assert.IsFalse(exploreTools.Contains("spawn_sub_agent", StringComparison.Ordinal));
        Assert.AreEqual(
            "SUMMARY, CHANGES, EVIDENCE, RISKS, BLOCKERS",
            document.RootElement.GetProperty("output").GetString());
        Assert.AreEqual(
            "SUMMARY, CHANGES, EVIDENCE, RISKS, BLOCKERS",
            document.RootElement.GetProperty("expected_output_contract").GetString());
        Assert.AreEqual(SubAgentExposure.DelegatedSubAgent, tool.Descriptor.SubAgentExposure);
        var task = document.RootElement.GetProperty("task").GetString();
        Assert.IsNotNull(task);
        StringAssert.Contains(task, "without repeating file_search");
        StringAssert.Contains(task, "normalized absolute path");
        StringAssert.Contains(task, "RESPONSIBILITY:");
        StringAssert.Contains(task, "RELATIONSHIPS:");
        StringAssert.Contains(task, "DIRECT_ANSWER:");
        StringAssert.Contains(task, "Maximum verified artifacts: 8");
    }

    [TestMethod]
    public async Task OtherSmartWorkflowPromptsRequireRoleSpecificDetailedReports()
    {
        var recorder = new RecordingToolExecutionService();
        var services = new ServiceCollection()
            .AddSingleton<IPuddingToolExecutionService>(recorder)
            .BuildServiceProvider();
        var context = new ToolExecutionContext
        {
            WorkspaceId = "workspace",
            SessionId = "session",
            AgentInstanceId = "agent",
        };
        var longPlanTask = "Produce an implementation-ready architecture plan. " + new string('p', 520);
        (IPuddingTool Tool, string ArgumentsJson, string RoleMarker)[] cases =
        [
            (new SmartResearchTool(services, NullLogger<SmartResearchTool>.Instance),
                """{"task":"Research the runtime execution contract"}""", "CLAIMS_SUPPORTED:"),
            (new SmartPlanTool(services, NullLogger<SmartPlanTool>.Instance),
                JsonSerializer.Serialize(new { task = longPlanTask }), "DETAILED_TASKS:"),
            (new SmartReviewTool(services, NullLogger<SmartReviewTool>.Instance),
                """{"task":"In Source/PuddingRuntime, review the runtime execution contract"}""", "POSITIVE_OBSERVATIONS:"),
            (new SmartDevelopTool(services, NullLogger<SmartDevelopTool>.Instance),
                """{"task":"In Source/PuddingRuntime, implement the runtime execution contract"}""", "MANUAL_VERIFICATION:"),
            (new SmartTestTool(services, NullLogger<SmartTestTool>.Instance),
                """{"task":"In Source/PuddingRuntime, test the runtime execution contract"}""", "COVERAGE_GAPS:"),
            (new SmartDeployTool(services, NullLogger<SmartDeployTool>.Instance),
                """{"task":"In Source/PuddingRuntime, deploy the runtime execution contract"}""", "HEALTH_CHECKS:"),
        ];

        foreach (var testCase in cases)
        {
            var result = await testCase.Tool.ExecuteAsync(new ToolExecutionRequest
            {
                ToolCallId = "smart-report-contract",
                ArgumentsJson = testCase.ArgumentsJson,
                Context = context,
            });

            Assert.IsTrue(result.Success, result.Error);
            using var document = JsonDocument.Parse(recorder.ArgumentsJson!);
            var task = document.RootElement.GetProperty("task").GetString();
            Assert.IsNotNull(task);
            StringAssert.Contains(task, "Return a complete, self-contained work report");
            StringAssert.Contains(task, "SUMMARY:");
            StringAssert.Contains(task, "CHANGES:");
            StringAssert.Contains(task, "EVIDENCE:");
            StringAssert.Contains(task, "RISKS:");
            StringAssert.Contains(task, "BLOCKERS:");
            StringAssert.Contains(task, testCase.RoleMarker);
            Assert.IsFalse(
                document.RootElement.TryGetProperty("max_rounds", out _),
                $"{testCase.Tool.Descriptor.ToolId} must not select a child round budget.");
            Assert.IsFalse(
                document.RootElement.TryGetProperty("timeout_seconds", out _),
                $"{testCase.Tool.Descriptor.ToolId} must not select a child timeout budget.");
        }
    }

    [TestMethod]
    public void DelegatedSmartExposureRequiresExplicitPermissionAndRemainingDepth()
    {
        var descriptor = new SmartExploreTool(
            new ServiceCollection().BuildServiceProvider(),
            NullLogger<SmartExploreTool>.Instance).Descriptor;
        var subAgentIdentity = new RuntimeExecutionIdentity
        {
            Kind = RuntimeExecutionKind.SubAgent,
            ConversationId = "conversation",
            RunId = "run",
            TraceId = null,
        };

        string? Denial(bool allow, int depth, int maxDepth) =>
            PuddingToolExecutionService.GetSubAgentExposureDenial(
                descriptor,
                new ToolExecutionContext
                {
                    WorkspaceId = "workspace",
                    SessionId = "sub-session",
                    AgentInstanceId = "sub-session",
                    ExecutionIdentity = subAgentIdentity,
                    AllowSubDelegation = allow,
                    DelegationDepth = depth,
                    MaxDelegationDepth = maxDepth,
                });

        Assert.IsNull(Denial(allow: true, depth: 1, maxDepth: 2));
        StringAssert.Contains(Denial(allow: false, depth: 1, maxDepth: 2), "explicit sub-delegation");
        StringAssert.Contains(Denial(allow: true, depth: 2, maxDepth: 2), "depth=2");
    }

    [TestMethod]
    public async Task SmartWorkflowRejectsTerseCompletionWithoutDetailedReport()
    {
        var recorder = new RecordingToolExecutionService
        {
            ResponseOutput = JsonSerializer.Serialize(new
            {
                schema = "pudding-subagent-result",
                version = 1,
                subAgentId = "sub-session-1",
                runId = "run-1",
                status = "completed",
                rawOutput = "completed",
            }),
        };
        var services = new ServiceCollection()
            .AddSingleton<IPuddingToolExecutionService>(recorder)
            .BuildServiceProvider();
        var tool = new SmartResearchTool(
            services,
            NullLogger<SmartResearchTool>.Instance);

        var result = await tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "smart-terse-report",
            ArgumentsJson = """{"task":"Research the runtime execution contract"}""",
            Context = new ToolExecutionContext
            {
                WorkspaceId = "workspace",
                SessionId = "session",
                AgentInstanceId = "agent",
            },
        });

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "incomplete work report");
        StringAssert.Contains(result.Error, "report is too short");
        StringAssert.Contains(result.Error, "invalid_smart_workflow_report");
        StringAssert.Contains(result.Error, "sub-session-1");
        StringAssert.Contains(result.Error, "run-1");
        Assert.AreEqual(recorder.ResponseOutput, result.Output);
    }

    [TestMethod]
    public async Task SmartPlanValidatesCanonicalRawOutputInsteadOfTerseStructuredSummary()
    {
        var doneEnvelope = JsonSerializer.Serialize(new
        {
            status = "DONE",
            message = ValidDetailedReport,
            tool = (object?)null,
        });
        var recorder = new RecordingToolExecutionService
        {
            ResponseOutput = JsonSerializer.Serialize(new
            {
                schema = "pudding-subagent-result",
                version = 1,
                subAgentId = "sub-session-plan",
                runId = "run-plan",
                status = "completed",
                summary = "Now I have sufficient evidence to produce the comprehensive engineering plan. Let me compile the final report.",
                rawOutput = $"Planner finished its investigation.\n```json\n{doneEnvelope}\n```",
            }),
        };
        var services = new ServiceCollection()
            .AddSingleton<IPuddingToolExecutionService>(recorder)
            .BuildServiceProvider();
        var tool = new SmartPlanTool(
            services,
            NullLogger<SmartPlanTool>.Instance);

        var result = await tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "smart-plan-fenced-report",
            ArgumentsJson = JsonSerializer.Serialize(new
            {
                task = "Produce an implementation-ready architecture plan. " + new string('p', 520),
            }),
            Context = new ToolExecutionContext
            {
                WorkspaceId = "workspace",
                SessionId = "session",
                AgentInstanceId = "agent",
            },
        });

        Assert.IsTrue(result.Success, result.Error);
        Assert.AreEqual(recorder.ResponseOutput, result.Output);
    }

    [TestMethod]
    public async Task SmartWorkflowIgnoresLegacyBudgetFieldsAndPreservesParentDeadlineReserve()
    {
        var recorder = new RecordingToolExecutionService();
        var services = new ServiceCollection()
            .AddSingleton<IPuddingToolExecutionService>(recorder)
            .BuildServiceProvider();
        var tool = new SmartResearchTool(
            services,
            NullLogger<SmartResearchTool>.Instance);

        var parentDeadlineUtc = DateTimeOffset.UtcNow.AddMinutes(10);
        var result = await tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "smart-parent-deadline",
            ArgumentsJson = """{"task":"Research the runtime deadline contract","timeout_seconds":1800}""",
            Context = new ToolExecutionContext
            {
                WorkspaceId = "workspace",
                SessionId = "session",
                AgentInstanceId = "agent",
                ExecutionDeadlineUtc = parentDeadlineUtc,
            },
        });

        Assert.IsTrue(result.Success, result.Error);
        using var document = JsonDocument.Parse(recorder.ArgumentsJson!);
        Assert.IsFalse(document.RootElement.TryGetProperty("timeout_seconds", out _));
        Assert.IsFalse(document.RootElement.TryGetProperty("max_rounds", out _));
    }

    [TestMethod]
    public async Task SmartWorkflowRejectsDispatchWhenParentHasNoFinalizationBudget()
    {
        var recorder = new RecordingToolExecutionService();
        var services = new ServiceCollection()
            .AddSingleton<IPuddingToolExecutionService>(recorder)
            .BuildServiceProvider();
        var tool = new SmartResearchTool(
            services,
            NullLogger<SmartResearchTool>.Instance);

        var result = await tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "smart-no-budget",
            ArgumentsJson = """{"task":"Research the runtime deadline contract"}""",
            Context = new ToolExecutionContext
            {
                WorkspaceId = "workspace",
                SessionId = "session",
                AgentInstanceId = "agent",
                ExecutionDeadlineUtc = DateTimeOffset.UtcNow.AddSeconds(60),
            },
        });

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "insufficient_execution_budget");
        Assert.IsNull(recorder.ArgumentsJson);
    }

    private sealed class RecordingToolExecutionService : IPuddingToolExecutionService
    {
        public string? ArgumentsJson { get; private set; }
        public int CallCount { get; private set; }
        public Queue<ToolExecutionResult> Responses { get; } = new();
        public string ResponseOutput { get; set; } = JsonSerializer.Serialize(new
        {
            schema = "pudding-subagent-result",
            version = 1,
            status = "completed",
            rawOutput = ValidDetailedReport,
        });

        public Task<ToolExecutionResult> ExecuteAsync(
            string toolId,
            string argumentsJson,
            ToolExecutionContext context,
            CapabilityPolicy? policy,
            CancellationToken ct = default)
        {
            Assert.AreEqual("spawn_sub_agent", toolId);
            ArgumentsJson = argumentsJson;
            CallCount++;
            if (Responses.Count > 0)
                return Task.FromResult(Responses.Dequeue());
            return Task.FromResult(ToolExecutionResult.Ok(ResponseOutput));
        }
    }
}
