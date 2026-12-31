# Tools 代码地图

> 上级索引：[根索引](../code_map.md) · 定位：源码开发、文档门禁、诊断运维与辅助工具集合（不进入产品交付包）。

| 目录 | 职责 | 关键入口 |
|------|------|----------|
| `Dev/` | 源码开发栈管理、全仓测试编译与桌面重部署 | [dev-up.py](Dev/dev-up.py) · [build-all-tests.cmd](Dev/build-all-tests.cmd) · [redeploy-desktop.ps1](Dev/redeploy-desktop.ps1) |
| `Dev/` | 任务交付、超时、失败执行与验收排队的只读审计 | [task-card-audit.py](Dev/task-card-audit.py) · [操作规程](../Docs/00_conventions/任务收口与状态流转纪律.md) |
| `Dev/` | 临时产物登记、盘点与回收 | [temp_artifacts.py](Dev/temp_artifacts.py) · [使用手册](../Docs/13_runbooks/Temp-artifacts.md) |
| `Dev/` | Git 工作树登记、复用和回收 | [worktree.py](Dev/worktree.py) · [使用手册](../Docs/13_runbooks/Git-worktree.md) |
| `Arch/` | 六个生产入口的项目引用闭包、Goal 策略和检索内核的调用方 | [check_arch_metrics.py](Arch/check_arch_metrics.py) |
| `Docs/` | Markdown 链接检查、Front Matter 门禁与 code_map 校验工具 | [check_md_links.py](Docs/check_md_links.py) · [front_matter.py](Docs/front_matter.py) · [code_map_check.py](Docs/code_map_check.py) |
| `Diagnostics/` | 数据库 schema 检查、任务看板审计与会话包导出 | [inspect_schema.py](Diagnostics/inspect_schema.py) · [audit_task_board.py](Diagnostics/audit_task_board.py) · [export_session_bundle.py](Diagnostics/export_session_bundle.py) |
| `Diagnostics/` | 按整理记录或会话 ID 对照压缩输出与首份模型输入 | [inspect_compaction.py](Diagnostics/inspect_compaction.py) |
| `Diagnostics/` | 只读汇总派单审批版本、档位、命令类别、拦截原因、重复拒绝与耗时 | [assignment-approvals.mjs](Diagnostics/assignment-approvals.mjs) |
| `Maintenance/` | Guardian 身份核对、过期配置清理与事件裁剪 | [check-guardian-identity.ps1](Maintenance/check-guardian-identity.ps1) · [prune-events.ps1](Maintenance/prune-events.ps1) |
| `Secrets/` | 配置凭据向 KeyVault / 环境变量引用迁移工具 | [migrate_config_credentials.py](Secrets/migrate_config_credentials.py) |
| `CodexPlugins/` | 本机 Codex 会话 HTTP 与消息总线插件 | [chat-http README](CodexPlugins/plugins/chat-http/README.md) · [PUDDING-BUS](CodexPlugins/plugins/chat-http/PUDDING-BUS.md) |
| `Tokenization/` | 分词词表资产准备脚本 | [Prepare-TokenizerAssets.ps1](Tokenization/Prepare-TokenizerAssets.ps1) |
| `UiaSidecar/` | UI Automation 观察辅助脚本 | [observe.ps1](UiaSidecar/observe.ps1) |
| `Charts/` · `Biying/` | 时序图表渲染与端点抽取辅助脚本 | [render-series-chart.ps1](Charts/render-series-chart.ps1) · [extract_endpoints.py](Biying/extract_endpoints.py) |
