using System.Text.Json;
using PuddingCode.Tools;
using PuddingExecution.Contracts;

namespace PuddingTools.Routing.Tests;

[Trait("Component", "PuddingTools.Routing")]
public sealed class RemoteToolRouterTests
{
    // Fixed expectations independent of the production switch, including host-export aliases.
    private const string WorkspaceNode =
        """
        file_read read_file file_write write_file file_patch edit_file apply_patch workspace_open
        list_dir file_search search_grep shell run_command terminal_execute terminal_start terminal_wait
        terminal_read terminal_status terminal_cancel terminal_input git_status git_diff git_log
        git_blame git_branch_list git_remote git_add git_commit git_push git_branch_create
        git_branch_switch git_checkout git_merge git_stash git_tag git_init git_reset git_fetch git_pull
        git_clone read_office_document security_scan decompile_inspect openssl code_outline code_summary
        project_map workspace_search code_symbol_search code_explore code_callers code_callees
        code_impact code_index_status code_index_list_projects code_index_register_project
        code_index_unregister_project
        """;

    private const string CapabilitySideRoute =
        """
        browser_context browser_tabs browser_navigate browser_snapshot browser_locate browser_interact
        browser_wait_for browser_screenshot browser_evaluate browser_extension screen_capture
        computer_observe computer_step computer_snapshot computer_act computer_input
        """;

    private const string ControlPlaneOnly =
        """
        publish_artifact manage_tasks task_list task_get task_claim task_update task_comment task_goal_start goal_start
        goal_pause goal_cancel goal_resume goal_read goal_update todo_write todo_read todo_check
        manage_agents manage_pipeline event_subscribe spawn_sub_agent query_sub_agents sleep test_tool
        ask_user_question smart_explore smart_research smart_plan smart_review smart_develop
        smart_deploy smart_test run_code send_message receive_messages list_agents
        list_feishu_recipients slack_lookup_member hub_board_get hub_board_put hub_peek_peer
        hub_steer_peer send_file send_image send_voice mpcal_public_help mpcal_record_feedback
        search_memory save_memory manage_memory grep_memory save_preference subconscious_trigger
        query_sessions query_session_logs compact_session context_handoff http_fetch anysearch_search
        deepseek_search deepseek_fetch doubao_search github_search zhihu_search zhihu_global_search
        biying_market biying_financial biying_raw biying_sector biying_flow ha_instances ha_states
        ha_history ha_call_service calendar_list asr image_reader generate_image import_image
        list_panels read_panel render_panel clear_panel preview_document agent_state agent_skill
        skill_hub agent_status agent_diagnostics search_tools list_llm_providers llm_resource_pool
        cli_quota provider_balance encoding_convert crypto_hash crypto_rsa crypto_sm cert_parse
        bootstrap_reboot keyvault_list request_tool_approval list_tool_approvals classifier_status
        plugin_catalog plugin_search plugin_import plugin_load plugin_unload plugin_uninstall
        plugin_diagnostics
        """;

    private static ToolDescriptor Tool(string id) => new() { ToolId = id, Name = id, Description = id };
    private static ToolExecutionRequest Request(string json = "{}") => new()
    {
        ToolCallId = "call", ArgumentsJson = json,
        Context = new() { WorkspaceId = "w", AgentInstanceId = "a", SessionId = "s" }
    };

    public static IEnumerable<object[]> Locations()
    {
        foreach (var (ids, location) in new[]
        {
            (WorkspaceNode, ToolExecutionLocality.WorkspaceNode),
            (ControlPlaneOnly, ToolExecutionLocality.ControlPlaneOnly),
            (CapabilitySideRoute, ToolExecutionLocality.CapabilitySideRoute)
        })
            foreach (var id in ids.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                yield return [id, location];
    }

    [Theory]
    [MemberData(nameof(Locations))]
    public async Task OnlyWorkspaceToolsResolveAndNeverFallBackAfterSelectionFailure(string id, ToolExecutionLocality expected)
    {
        var node = new RecordingToolNode { Offline = true };
        var router = new RemoteToolRouter(node);
        foreach (var tool in new[] { Tool(id), Tool(id) with { SourceKind = "Plugin", IsHostExport = true } })
        {
            Assert.Equal(expected, ToolExecutionLocalityMap.Resolve(tool));
            var result = await router.TryExecuteAsync(tool, Request(), default);
            if (expected == ToolExecutionLocality.WorkspaceNode)
            {
                Assert.NotNull(result);
                Assert.Equal("node.offline", result.Status);
                Assert.Null(result.RemoteEvidence);
            }
            else Assert.Null(result);
        }
        Assert.Equal(expected == ToolExecutionLocality.WorkspaceNode ? 2 : 0, node.Selections);
    }

    [Fact]
    public async Task UnboundWorkspaceAndExternalProvidersBypassRemoteButUnknownToolsFailClosed()
    {
        var node = new RecordingToolNode { Unbound = true };
        var router = new RemoteToolRouter(node);
        Assert.Null(await router.TryExecuteAsync(Tool("file_read"), Request(), default));
        foreach (var source in new[] { "Plugin", "MCP", "Mcp" })
            Assert.Null(await router.TryExecuteAsync(Tool("file_read") with { SourceKind = source }, Request(), default));
        foreach (var tool in new[] { Tool("new_tool"), Tool("file_read") with { SourceKind = "unknown" } })
            Assert.Equal("node.tool_unsupported", (await router.TryExecuteAsync(tool, Request(), default))?.Status);
        Assert.Equal(1, node.Selections);
    }

    [Fact]
    public async Task UnsupportedWorkspaceCallsDoNotFallBackOrCreateReceipts()
    {
        var node = new RecordingToolNode();
        var router = new RemoteToolRouter(node);
        var result = await router.TryExecuteAsync(Tool("workspace_open"), Request(), default);
        Assert.NotNull(result);
        Assert.Equal("node.tool_unsupported", result.Status);
        Assert.Null(result.RemoteEvidence);
        Assert.Equal(1, node.Selections);
        Assert.Null(node.Operation);
    }

    [Theory]
    [InlineData("file_read", """{"path":"a","tail_lines":1}""", "read_file", """{"path":"a"}""", "two")]
    [InlineData("read_file", """{"path":"a","max_chars":2}""", "read_file", """{"path":"a"}""", "on")]
    [InlineData("file_write", """{"path":"b","content":"x"}""", "write_file", """{"path":"b","data":"x"}""")]
    [InlineData("write_file", """{"path":"b","content":"x"}""", "write_file", """{"path":"b","data":"x"}""")]
    [InlineData("list_dir", "{}", "list_directory", """{"path":".","pattern":null}""")]
    [InlineData("list_dir", """{"pattern":"*.cs"}""", "find_files", """{"path":".","pattern":"*.cs"}""")]
    [InlineData("shell", """{"command":"x","timeout_seconds":0}""", "run_command", """{"command":"x","cwd":".","timeoutMs":1000}""")]
    [InlineData("run_command", """{"command":"x","shell":"auto"}""", "run_command", """{"command":"x","cwd":".","timeoutMs":900000}""")]
    [InlineData("git_status", "{}", "git", """{"action":"status","cwd":"."}""")]
    [InlineData("git_diff", "{}", "git", """{"action":"diff","cwd":"."}""")]
    [InlineData("git_commit", """{"message":"x"}""", "git", """{"action":"commit","message":"x","cwd":"."}""")]
    [InlineData("git_push", """{"remote":"https://example.org","branch":"b"}""", "git", """{"action":"push","url":"https://example.org","branch":"b","cwd":"."}""")]
    public async Task TranslatesApprovedOperations(string id, string json, string operation, string args, string output = "one\ntwo")
    {
        var node = new RecordingToolNode();
        var result = await new RemoteToolRouter(node).TryExecuteAsync(Tool(id), Request(json), default);
        Assert.NotNull(result);
        Assert.True(result.Success);
        Assert.Equal(operation, node.Operation);
        Assert.Equal(args, node.Payload);
        Assert.Equal(output, result.Output);
        Assert.Equal("n", result.RemoteEvidence?.NodeId);
    }

    [Theory]
    [InlineData("file_patch", """{"path":"f","operations":[{"oldText":"x","newText":"y"}]}""", "y", "write")]
    [InlineData("edit_file", """{"path":"f","operations":[{"old_text":"x","new_text":"y"}],"dry_run":true}""", "y", "read")]
    [InlineData("apply_patch", """{"patch_text":"diff","dry_run":true}""", "diff", "read")]
    public async Task PatchKeepsLastConfirmedReceipt(string id, string json, string output, string op)
    {
        var result = await new RemoteToolRouter(new RecordingToolNode()).TryExecuteAsync(Tool(id), Request(json), default);
        Assert.NotNull(result);
        Assert.True(result.Success);
        Assert.Equal(output, result.Output);
        Assert.Equal(op, result.RemoteEvidence?.OpId);
    }

    [Theory]
    [InlineData("file_write", """{"path":"f","content":"x","append":true}""")]
    [InlineData("file_read", "{")]
    [InlineData("edit_file", """{"path":"f","old_text":"x","new_text":"y","dry_run":true}""")]
    [InlineData("git_commit", """{"message":"x","files":"f"}""")]
    [InlineData("file_patch", """{"path":"f","operations":[{"unknown":true}]}""")]
    public async Task InvalidParametersNeverDispatch(string id, string json)
    {
        var node = new RecordingToolNode();
        var result = await new RemoteToolRouter(node).TryExecuteAsync(Tool(id), Request(json), default);
        Assert.NotNull(result);
        Assert.Equal("node.param_unsupported", result.Status);
        Assert.Null(result.RemoteEvidence);
        Assert.Null(node.Operation);
    }

    [Fact]
    public async Task FailedOperationPreservesOutputAndBoundedEvidence()
    {
        var result = await new RemoteToolRouter(new RecordingToolNode { Failed = true })
            .TryExecuteAsync(Tool("git_status"), Request(), default);
        Assert.NotNull(result);
        Assert.False(result.Success);
        Assert.Equal("node.busy", result.Status);
        Assert.Equal(9, result.ExitCode);
        Assert.Equal("one\ntwoerr", result.Output);
        Assert.NotNull(result.RemoteEvidence);
        Assert.Equal(9, result.RemoteEvidence.ExitCode);
        Assert.Equal(new ToolEgressDenial("rule", "target", true, 2), Assert.Single(result.RemoteEvidence.Denials));
        Assert.Equal(3u, result.RemoteEvidence.OmittedDenials);
    }

    private sealed class RecordingToolNode : IRemoteToolResolver, IRemoteToolNode
    {
        public bool Offline { get; init; }
        public bool Unbound { get; init; }
        public bool Failed { get; init; }
        public int Selections { get; private set; }
        public string? Operation { get; private set; }
        public string? Payload { get; private set; }
        private Action<ConfirmedOperation> _receipt = null!;
        public ExecutionRuntimeContext Runtime { get; } = new("linux", "x64", "sh", [], [], ConcurrencyMode.SingleAgentExclusive);
        public DateTimeOffset DeadlineFor(OperationId id) => DateTimeOffset.UnixEpoch;

        public IRemoteToolNode? Resolve(string workspace, string agent, string? task, Action<ConfirmedOperation> onReceipt)
        {
            Selections++;
            Assert.Equal(("w", "a", (string?)null), (workspace, agent, task));
            if (Offline) throw new NodeUnavailableException("offline") { ErrorCode = "node.offline" };
            _receipt = onReceipt;
            return Unbound ? null : this;
        }

        public Task<RemoteResult> InvokeAsync(ExecutionCall call, string tool, object args, CancellationToken ct)
        {
            Operation = tool;
            Payload = JsonSerializer.Serialize(args);
            Assert.Equal(DateTimeOffset.UnixEpoch, call.Deadline);
            var exit = Failed ? 9 : 0;
            _receipt(new("n", call.OperationId.Value, exit, [new("rule", "target", true, 2)], 3));
            return Task.FromResult(new RemoteResult("one\ntwo"u8.ToArray(), Failed ? "err"u8.ToArray() : [],
                new(call.OperationId, Failed ? OperationState.Failed : OperationState.Completed, 0, exit, Failed ? "node.busy" : null)));
        }

        public Task<string> EditPatchTextAsync(ExecutionCall call, string patch, bool preview, CancellationToken ct) =>
            EditTextAsync(call, "f", _ => patch, preview, ct);

        public Task<string> EditTextAsync(ExecutionCall call, string path, Func<string, string> transform,
            bool preview, CancellationToken ct)
        {
            Assert.Equal("f", path);
            _receipt(new("n", "read", 0, [], 0));
            var output = transform("x");
            if (!preview) _receipt(new("n", "write", 0, [], 0));
            return Task.FromResult(output);
        }
    }
}
