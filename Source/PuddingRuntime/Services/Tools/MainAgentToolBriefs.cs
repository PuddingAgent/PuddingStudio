using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Tools;
using PuddingRuntime.Services.Skills;
using PuddingRuntime.Services.TaskTools;

namespace PuddingRuntime.Services.Tools;

/// <summary>Short descriptions for model requests. Registry search and execution keep the original descriptors.</summary>
internal static class MainAgentToolBriefs
{
    private sealed record Brief(ToolDescriptor Source, string Purpose, IReadOnlyList<ToolParameter> Properties);
    private static readonly Dictionary<string, Brief> BuiltIns = Create();

    internal static LlmToolDefinition Project(LlmToolDefinition tool)
    {
        // A plugin or administrator may replace a definition under the same ID.
        // Only project the exact built-in contract. Preserve raw JSON Schema verbatim.
        if (!BuiltIns.TryGetValue(tool.Name, out var brief) || tool.Parameters.RawJsonSchema.HasValue
            || tool.Description != brief.Source.Description
            || !tool.Parameters.Required.SequenceEqual(brief.Source.Parameters.Required)
            || !tool.Parameters.Properties.SequenceEqual(brief.Source.Parameters.Properties))
            return tool;

        return tool with { Description = brief.Purpose, Parameters = tool.Parameters with { Properties = brief.Properties } };
    }

    private static Dictionary<string, Brief> Create()
    {
        var result = new Dictionary<string, Brief>(StringComparer.Ordinal);
        void Add<TTool, TArgs>(string purpose, Dictionary<string, string>? hints = null)
        {
            var source = ToolDescriptorFactory.Create<TTool, TArgs>();
            var properties = source.Parameters.Properties.Select(p =>
                hints != null && hints.TryGetValue(p.Name, out var hint) ? p with { Description = hint } : p).ToArray();
            result.Add(source.ToolId, new(source, purpose, Array.AsReadOnly(properties)));
        }

        Add<HostShellTool, HostShellToolArgs>("执行短命令。CMD 语法显式选 cmd，长任务查 terminal_start。", new()
        {
            ["command"] = "相对路径基于 working_directory", ["shell"] = "auto（Windows 优先 pwsh）/pwsh/powershell/cmd/wsl/bash",
            ["working_directory"] = "宿主目录，默认当前目录", ["timeout_seconds"] = "1–600，默认30",
            ["reason"] = "私有目录必填", ["tail_lines"] = "仅末 N 行，0 全部"
        });
        Add<FileReadTool, FileReadArgs>("读 UTF-8 文本，每次≤8 KiB，截断按返回偏移续读。", new()
        {
            ["path"] = "工作区文件", ["max_chars"] = "分页后字符上限", ["head_lines"] = "首 N 行，优先",
            ["tail_lines"] = "末 N 行", ["offset_lines"] = "跳过行数，从0起", ["limit_lines"] = "最多读 N 行",
            ["full_file"] = "跳过默认400行限制，仍受字节限制"
        });
        Add<FileWriteTool, FileWriteArgs>("新建或覆盖 UTF-8 文件，覆盖前先读，局部修改用 file_patch。", new()
        {
            ["path"] = "工作区文件", ["content"] = "写入文本", ["reason"] = "私有目录必填", ["append"] = "true 追加，默认覆盖"
        });
        Add<FilePatchTool, FilePatchArgs>("增量修改。删除匹配文本显式传 new_text=\"\"。", new()
        {
            ["path"] = "单文件路径", ["patch_text"] = "unified diff，优先于 path 和 operations",
            ["operations"] = "单文件操作，如 [{\"type\":\"replace\",\"old_text\":\"旧\",\"new_text\":\"新\"}]",
            ["patches"] = "批量 [{path,operations}]", ["reason"] = "私有文件必填", ["dry_run"] = "true 仅预览，默认写入",
            ["scope_start_line"] = "替换起始行，从1起", ["scope_end_line"] = "替换结束行，从1起"
        });
        Add<ListDirectoryTool, ListDirectoryArgs>("列目录和元数据，截断时收窄 pattern 或增大上限。", new()
        {
            ["path"] = "默认工作区根", ["recursive"] = "递归，默认否", ["max_entries"] = "默认100，上限2000",
            ["include_hidden"] = "含隐藏项", ["include_noise_dirs"] = "含构建和依赖等默认排除目录", ["pattern"] = "文件或相对路径 glob，保留目录"
        });
        Add<FileSearchTool, FileSearchArgs>("按文件名查绝对路径，无游标，截断请收窄范围。", new()
        {
            ["action"] = "search（默认）或 list 查提供方", ["provider"] = "优先 Everything，回退 BuiltInRecursiveFileSearch",
            ["require_provider"] = "禁用回退", ["pattern"] = "名称或 glob，默认 *", ["directory"] = "Everything 每次一个绝对根目录",
            ["recursive"] = "默认递归", ["max_results"] = "1–500，默认50", ["include_noise_dirs"] = "含构建与依赖等默认排除目录"
        });
        Add<SearchGrepTool, SearchGrepArgs>("查文件内容。扫描上限2000文件/64MB/10秒，部分覆盖不能证明不存在。", new()
        {
            ["query"] = "文本或正则", ["pattern"] = "文件 glob", ["file_ext"] = "扩展名如 cs;ts", ["case_sensitive"] = "true/false",
            ["max_results"] = "默认20，上限200", ["directory"] = "默认当前目录", ["exclude_dirs"] = "分号分隔，默认排除构建和依赖等目录",
            ["exclude_dirs_append"] = "追加排除，分号分隔", ["max_line_bytes"] = "单行默认8192，0不限",
            ["max_total_bytes"] = "总量默认16384，0不限", ["backend"] = "scan（默认）或 index（须已建索引）"
        });
        Add<SearchToolsTool, SearchToolsArgs>("检索并加载已授权工具，下轮可用。", new()
        {
            ["query"] = "已知 ID 只传原样 ID，不附加关键词。未知才用简短用途词", ["max_results"] = "加载1–8个，默认3"
        });
        Add<MemoryLibraryTool, SearchMemoryArgs>("查用户记忆、偏好或历史摘要。", new()
        {
            ["query"] = "关键词或问题", ["book"] = "如用户档案、用户偏好"
        });
        Add<GoalReadTool, GoalReadArgs>("只读当前 goal.md。心跳开始或目标不清时调用，超过16KB只返回尾部。");
        Add<AgentSkillTool, AgentSkillArgs>("本机私有技能。search 查简介，read_file 读正文，star/unstar 管常驻。删除不可恢复，push 会对外发布。", new()
        {
            ["action"] = "search/read_file/guidance/star/unstar/list/get_index/get/initialize/create/update/set_enabled/enable/disable/delete/push/rebuild_index",
            ["query"] = "search 关键词或 guidance 的 AGENTS/TOOLS/SOUL/MEMORY/BOOTSTRAP",
            ["skill_id"] = "读写单个技能必填", ["relative_path"] = "技能内路径，默认 SKILL.md", ["max_chars"] = "默认100000",
            ["include_disabled"] = "列表含停用项", ["name"] = "创建必填", ["version"] = "默认1.0.0",
            ["description"] = "描述", ["summary"] = "常驻简介", ["tags"] = "标签", ["keywords"] = "自动匹配关键词",
            ["skill_markdown"] = "创建必填，SKILL.md 正文", ["enabled"] = "set_enabled 的状态", ["push_version"] = "覆盖发布版本"
        });

        // These capabilities use the same projection when a main agent loads them on demand.
        Add<ListAgentsTool, ListAgentsArgs>("查当前工作区或房间的可通信智能体地址与状态。", new()
        {
            ["room_id"] = "默认 default", ["include_busy"] = "默认含忙碌", ["include_frozen"] = "含冻结项"
        });
        Add<SmartPlanTool, SmartPlanArgs>("委托规划，task 至少500字，含背景、项目路径、文件和约束。返回分步计划与依赖。");
        Add<ManageTasksTool, ManageTasksArgs>("跨智能体管理看板。留言公开，禁止泄露私聊。bulk_cancel 不可逆，须按 status 限定并写 reason。", new()
        {
            ["content"] = "公开留言", ["reply_to"] = "本任务 comment_id", ["deliverable"] = "标为待验收，不自动完成",
            ["document_name"] = "另存文档，仅文件名", ["before"] = "上一页 before", ["board_column"] = "Backlog/Todo/InProgress/Done/Failed，与 status 互斥",
            ["agent_id"] = "筛选或指派对象", ["priority"] = "p0–p3，默认p3", ["limit"] = "1–100，默认50", ["cursor"] = "{sortOrder}|{taskId}",
            ["children_of"] = "查此父卡的子卡", ["include_child_summary"] = "含子卡摘要", ["task_id"] = "查单卡、修改或发命令必填",
            ["execution_window"] = "inherit/anytime/off_peak_only", ["task_type"] = "默认 general，≤64字符",
            ["expected_version"] = "并发校验版本", ["parent_task_id"] = "单层父卡", ["clear_parent"] = "解除父关系，与 parent_task_id 互斥",
            ["depends_on_task_ids"] = "前置卡 ID，禁止成环", ["include_children"] = "get 附子卡", ["force"] = "取消或归档时级联取消子卡，默认否"
        });
        Add<SubAgentTool, SubAgentToolArgs>("委派独立子任务。给 task 或结构化问题，批量用 tasks。默认不共享父对话，异步结果由 subagent_result 通知。", new()
        {
            ["task"] = "含背景与验收条件的单任务", ["tasks"] = "每项须有 task_id 和 task 或 question，与 task 互斥",
            ["question"] = "待回答的问题", ["scope"] = "允许范围", ["already_known"] = "已知事实", ["effort"] = "quick/medium/thorough",
            ["stop_condition"] = "停止条件", ["output"] = "交付物与证据要求", ["agent_template"] = "模板", ["template"] = "模板别名",
            ["sync"] = "默认同步等待", ["model"] = "providerId/modelId，默认平台模型", ["fallback_model"] = "失败回退一次，与 model 相同禁用",
            ["reuse_parent_context"] = "复用父上下文，默认否", ["resume_sub_agent_id"] = "续接，禁配 tasks 或 pool_name",
            ["name"] = "同级唯一，建议2–16字符", ["avatar"] = "头像", ["responsibility"] = "职责", ["tools"] = "允许工具 ID，逗号分隔",
            ["permission_mode"] = "inherit/low", ["working_directory"] = "工作目录", ["allow_sub_delegation"] = "允许再委派",
            ["allow_agent_creation"] = "允许创建智能体", ["assigned_objective"] = "目标", ["expected_output_contract"] = "输出约定",
            ["pool_action"] = "create/execute(默认)/destroy/sleep/list/cleanup/cleanup-bulk/cancel/logs/steer，后三项需 sub_agent_id",
            ["steer_message"] = "steer 必填", ["cleanup_status"] = "failed/completed/all", ["dry_run"] = "cleanup-bulk 仅预览，默认实际清理"
        });
        Add<TerminalStartTool, TerminalStartArgs>("启动长任务。仅 Running 需 terminal_wait，续读用 output.next_offset。", new()
        {
            ["command"] = "命令，目录用 cwd", ["cwd"] = "工作目录", ["shell"] = "auto/pwsh/powershell/cmd/bash/wsl，Windows 优先 pwsh",
            ["yield_time_ms"] = "默认1000，0立即返回，上限10000"
        });
        Add<TerminalWaitTool, TerminalWaitArgs>("等待任务完成或输出截断，取消等待不会杀任务。", new()
        {
            ["job_id"] = "终端任务 ID", ["from_offset"] = "上次 output.next_offset",
            ["wait_seconds"] = "按预计耗时等待，构建或测试用180–600，勿短轮询"
        });
        Add<TerminalReadTool, TerminalReadArgs>("分页读缓冲输出。", new()
        {
            ["job_id"] = "终端任务 ID", ["from_offset"] = "上次 output.next_offset"
        });
        return result;
    }
}
