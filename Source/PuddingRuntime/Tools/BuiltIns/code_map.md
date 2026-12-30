# PuddingRuntime / Tools / BuiltIns 代码地图

> 上级索引：[Tools](../code_map.md) · 定位：Core 内置 Agent 工具按领域分目录存放，统一由 `Tools/Platform/PuddingToolRegistry.cs` 注册。

| 目录 | 领域与典型工具 |
|------|----------------|
| [Agents/](Agents/) | [向用户提问](Agents/AskUserQuestionTool.cs)、子代理委派和插话（`spawn_sub_agent`）、[查看本会话子代理进度](Agents/QuerySubAgentsTool.cs)、休眠唤醒（`agent_sleep`） |
| [Files/](Files/) | 工作区文件读写、目录列表与安全补丁编辑，文本算法见 [TextPatch](../../../PuddingTools.TextPatch/code_map.md) |
| [Git/](Git/) | Git 状态、差异、提交、分支与历史操作工具 |
| [Shell/](Shell/) · [Terminal/](Terminal/) | 受控命令行与持久终端会话执行。`terminal_wait` 默认预览末尾 80 行，`full=true` 取完整增量，`terminal_read` 按行续读 |
| [Search/](Search/) · [CodeIntelligence/](CodeIntelligence/) · [Retrieval/](Retrieval/) | 工具发现（`search_tools`）、代码/文本检索（[检索参数校验](Search/RetrievalMatcher.cs) 与 [逐行匹配](../../../PuddingGrep/code_map.md)）、DeepSeek 网页搜索与符号查询 |
| [Http/](Http/) | HTTP 请求、网页抓取（`http_fetch`）与下载 |
| [Memory/](Memory/) | Library/Book/Chapter 记忆读写、检索与维护 |
| [SmartWorkflow/](SmartWorkflow/) | `smart_*` 复杂任务规划与结构化工作流 |
| [Management/](Management/) | [bootstrap_reboot](Management/BootstrapRebootTool.cs) 提交会中断工作的命令前只读检查 CLI 委派、子代理和活跃 Goal。紧急放行参数 `force` 和分级提示均不进入 Guardian 请求 |
| [Messaging/](Messaging/) | `send_message`、渠道消息与收件人查询 |
| [Plugins/](Plugins/) | `plugin_import` / `load` / `unload` 运行时可执行插件管理 |
| [Skills/](Skills/) | Skill 查询与按需加载 |
| [Context/](Context/) · [Sessions/](Sessions/) | 上下文交接摘要（`context_handoff`）与会话/日志查询（`query_session_logs`） |
| [Diagnostics/](Diagnostics/) | Agent 运行时与流式性能诊断工具 |
| [Computer/](Computer/) | 桌面控制工具通过 [IComputerInput](../../../PuddingTools.Contracts/IComputerInput.cs) 派发输入 |
| [Documents/](Documents/) · [Calendar/](Calendar/) · [Events/](Events/) · [Llm/](Llm/) | 文档、日历、事件与多模态/LLM 辅助工具（含 `provider_balance`、`cli_quota`） |
