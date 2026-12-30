namespace PuddingCode.Tools;

public enum ToolExecutionLocality
{
    ControlPlaneOnly,
    WorkspaceNode,
    CapabilitySideRoute
}

/// <summary>
/// Execution location is independent of display categories and permission flags.
/// A missing entry is a registration error, never permission to execute on the host.
/// </summary>
public static class ToolExecutionLocalityMap
{
    public static ToolExecutionLocality? Resolve(ToolDescriptor tool) => tool.SourceKind switch
    {
        "BuiltIn" => ForBuiltIn(tool.ToolId),
        "Plugin" when tool.IsHostExport => ForBuiltIn(tool.ToolId),
        "Plugin" or "MCP" or "Mcp" => ToolExecutionLocality.ControlPlaneOnly,
        _ => null
    };

    public static ToolExecutionLocality? ForBuiltIn(string id) => id switch
    {
        // Workspace tools, including the aliases accepted by the remote translator.
        "file_read" or "read_file" or "file_write" or "write_file" or "file_patch" or "edit_file" or
        "apply_patch" or "workspace_open" or "list_dir" or "file_search" or "search_grep" or
        "shell" or "run_command" or "terminal_execute" or "terminal_start" or "terminal_wait" or
        "terminal_read" or "terminal_status" or "terminal_cancel" or "terminal_input" or
        "git_status" or "git_diff" or "git_log" or "git_blame" or "git_branch_list" or "git_remote" or
        "git_add" or "git_commit" or "git_push" or "git_branch_create" or "git_branch_switch" or
        "git_checkout" or "git_merge" or "git_stash" or "git_tag" or "git_init" or "git_reset" or
        "git_fetch" or "git_pull" or "git_clone" or
        "read_office_document" or "security_scan" or "decompile_inspect" or "openssl" or
        "code_outline" or "code_summary" or "project_map" or "workspace_search" or "code_symbol_search" or
        "code_explore" or "code_callers" or "code_callees" or "code_impact" or "code_index_status" or
        "code_index_list_projects" or "code_index_register_project" or "code_index_unregister_project"
            => ToolExecutionLocality.WorkspaceNode,

        "browser_context" or "browser_tabs" or "browser_navigate" or "browser_snapshot" or "browser_locate" or
        "browser_interact" or "browser_wait_for" or "browser_screenshot" or "browser_evaluate" or
        "browser_extension" or "screen_capture" or "computer_observe" or "computer_step" or
        "computer_snapshot" or "computer_act" or "computer_input" => ToolExecutionLocality.CapabilitySideRoute,

        "publish_artifact" or "manage_tasks" or "task_list" or "task_get" or "task_comments" or "task_claim" or "task_update" or "task_comment" or
        "task_goal_start" or "goal_start" or "goal_pause" or "goal_cancel" or "goal_resume" or
        "goal_read" or "goal_update" or "todo_write" or "todo_read" or "todo_check" or
        "manage_agents" or "manage_pipeline" or "event_subscribe" or "spawn_sub_agent" or "query_sub_agents" or
        "sleep" or "test_tool" or "ask_user_question" or "smart_explore" or "smart_research" or "smart_plan" or
        "smart_review" or "smart_develop" or "smart_deploy" or "smart_test" or "run_code" or
        "send_message" or "receive_messages" or "list_agents" or "list_feishu_recipients" or
        "slack_lookup_member" or "hub_board_get" or "hub_board_put" or "hub_peek_peer" or "hub_steer_peer" or
        "send_file" or "send_image" or "send_voice" or "mpcal_public_help" or "mpcal_record_feedback" or
        "search_memory" or "save_memory" or "manage_memory" or "grep_memory" or "save_preference" or
        "subconscious_trigger" or "query_sessions" or "query_session_logs" or "compact_session" or "context_handoff" or
        "http_fetch" or "anysearch_search" or "deepseek_search" or "deepseek_fetch" or "doubao_search" or
        "github_search" or "zhihu_search" or "zhihu_global_search" or "biying_market" or "biying_financial" or
        "biying_raw" or "biying_sector" or "biying_flow" or "ha_instances" or "ha_states" or "ha_history" or
        "ha_call_service" or "calendar_list" or "asr" or "image_reader" or "generate_image" or "import_image" or
        "list_panels" or "read_panel" or "render_panel" or "clear_panel" or "preview_document" or
        "agent_state" or "agent_skill" or "skill_hub" or "agent_status" or "agent_diagnostics" or "search_tools" or
        "list_llm_providers" or "llm_resource_pool" or "cli_quota" or "provider_balance" or "encoding_convert" or
        "crypto_hash" or "crypto_rsa" or "crypto_sm" or "cert_parse" or "bootstrap_reboot" or "keyvault_list" or
        "request_tool_approval" or "list_tool_approvals" or "classifier_status" or "plugin_catalog" or "plugin_search" or
        "plugin_import" or "plugin_load" or "plugin_unload" or "plugin_uninstall" or "plugin_diagnostics"
            => ToolExecutionLocality.ControlPlaneOnly,

        _ => null
    };
}
