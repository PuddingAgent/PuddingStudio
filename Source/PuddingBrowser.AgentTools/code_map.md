# PuddingBrowser.AgentTools 代码地图

> 上级索引：[Source](../code_map.md) · 定位：Agent 可调用的浏览器自动化工具与工具区交互画布工具集（ADR-097）。

## 浏览器工具与基础契约

| 路径 | 工具 / 职责 | 关键约束 |
|------|-------------|----------|
| [BrowserExtensionTool.cs](BrowserExtensionTool.cs) | `browser_extension` 操作用户通过[扩展](../PuddingBrowser.Extension/code_map.md)共享的当前标签页 | 仅可信 Chat 主对话，不进入内置浏览器委派目录 |
| [BrowserContextTool.cs](BrowserContextTool.cs) · [BrowserTabsTool.cs](BrowserTabsTool.cs) · [BrowserNavigateTool.cs](BrowserNavigateTool.cs) | `browser_context` / `browser_tabs` / `browser_navigate` 上下文、页签与导航 | — |
| [BrowserSnapshotTool.cs](BrowserSnapshotTool.cs) | `browser_snapshot` 页面快照（`outline`/`interactive`/`full`/`text` 模式、预算、游标与 `since_revision`） | 游标绑定表示与页面版本，跨页/旧版明确拒绝 |
| [BrowserLocateTool.cs](BrowserLocateTool.cs) · [BrowserInteractTool.cs](BrowserInteractTool.cs) | `browser_locate` / `browser_interact` 定位与交互（DOM / native CDP） | `ref` 必须携带 `expected_page_version`；失败同样返回执行回执 |
| [BrowserWaitForTool.cs](BrowserWaitForTool.cs) | `browser_wait_for` 等待条件满足（含 `content_grows_above_nodes`） | 超时是正常结果（`timedOut`），不按异常抛错 |
| [BrowserScreenshotTool.cs](BrowserScreenshotTool.cs) · [IBrowserScreenshotPublisher.cs](IBrowserScreenshotPublisher.cs) | `browser_screenshot` 截图分块校验与视觉 Artifact 发布窄端口 | 以 `LlmImagePart(artifactId, detail)` 返回，不塞 base64 |
| [BrowserAgentToolBase.cs](BrowserAgentToolBase.cs) · [BrowserAgentToolIds.cs](BrowserAgentToolIds.cs) | 工具基类、工具/能力 ID 真源、输入输出契约与唯一错误映射表 | `BrowserCallerIdentitySource` 仅从执行上下文投影身份，模型不可自报 |
| [BrowserToolContracts.cs](BrowserToolContracts.cs) · [BrowserCapabilityFailure.cs](BrowserCapabilityFailure.cs) | 工具契约与错误映射 | — |
| [BrowserDelegationTasks.cs](BrowserDelegationTasks.cs) | 子代理浏览器委派信封工厂 | `browser_evaluate` 不向子代理开放 |

## 工具区画布工具（不操作浏览器，读写 `IPanelCanvasStore`）

| 路径 | 工具 | 用途 |
|------|------|------|
| [RenderPanelTool.cs](RenderPanelTool.cs) | `render_panel` | 保存自包含 HTML 画布（上限 256 KB）并请求展示 |
| [PanelInspectTools.cs](PanelInspectTools.cs) | `read_panel` / `list_panels` / `clear_panel` | 查询画布现状（含 0–999 归一化用户标注快照）、列表与幂等清理 |
