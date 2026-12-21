---
title: PTC 只读试点
author: hyfree
date: 2026-12-16
last_reviewed: 2026-12-21
status: active
description: "在混合模式中按当前权限组合常规工具，或在仅 PTC 模式中核对只读范围、预算和审计记录。"
categories: [docs, runbooks]
tags: [ptc, runtime, deepseek]
related_docs: [Docs/12_features/PuddingAgent-PTC编程式工具调用设计方案-2026-12-16.md, Docs/13_runbooks/Desktop-Guardian.md]
related_files: [Source/PuddingCore/Runtime/PtcExecutionOptions.cs, Source/PuddingRuntime/Services/AgentExecution/PtcTurn.cs, Source/PuddingRuntime/Services/AgentExecution/PtcSampleLease.cs, Source/PuddingRuntime/Tools/Platform/PtcReadOnlyBridge.cs, Source/PuddingRuntime/Tools/Platform/PtcReadCatalog.cs, Source/PuddingRuntime/Tools/BuiltIns/Search/ScopedFileSearch.cs, Source/Pudding.Ptc/Windows/PtcSourceSnapshot.cs, Source/PuddingRuntime/Tools/BuiltIns/Files/ScopedCodeFiles.cs]
slug: runbooks-ptc-read-only-pilot
draft: false
---

# PTC 只读试点

PTC 默认关闭。启用后，模型可在一次 `run_code` 中用 TypeScript 组织多个工具调用，通过 `inspect` 返回选定的 JSON。设计背景见[方案](../12_features/PuddingAgent-PTC编程式工具调用设计方案-2026-12-16.md)。

## 在智能体设置中开启

1. 在 Chat 左侧编辑使用接口模型的主智能体，在“启用状态”下找到“编程式工具调用（PTC）”。后台也可以从工作区的智能体列表进入编辑页，在“基础信息”中修改同一项。本机命令行工具不显示此开关。
2. 开启后默认选择“混合”。保存即可继续普通会话。使用过旧版只读快照且已绑定范围的会话需新建会话。若 Chat 受限，请管理员在工作区的渠道设置中检查“渠道信任”下该智能体的“Chat 页面”。仅在允许已登录且可写工作区的用户使用该智能体时启用信任。
3. 管理员显式配置的 `ptc` 启用状态、实例和模板名单、运行预算优先。程序、子调用与常规调用共享本轮总预算。

## 混合模式

无需配置源码目录。空工作区和旧目录失效都不会阻断对话。模型每次回复可以请求一组常规工具，或单独提交一次 `run_code`。只有执行程序时才启动隔离环境。

模型使用常规工具别名时，系统先换成正式名称，再检查本轮的函数定义。工具目录和旧对话中的名称只能作参考。用 `search_tools(action=loaded)` 核对可用列表，用 `action=list` 浏览目录。加载多个工具时，在 `query` 中用空格或逗号分隔名称。命中准确名称时按顺序选取最多 8 个，无准确命中时按用途搜索，默认取 3 个。以返回的 `loaded_tool_ids` 和下一轮的实际函数定义为准。

若常规调用缺少定义，系统先拦下整组操作。以下恢复步骤受剩余轮次、时间和用量限制。

- 如果整组名称都在本次授权目录内、调用标识有效且可以使用 `search_tools`，系统自动补载缺少的定义。每次请求累计最多补载 8 个。模型须根据下一轮定义重新提交，执行时照常检查权限，已完成的操作不会自动重放。
- 名称无法匹配、混发程序与常规工具、程序参数或调用标识有误时，系统最多提示模型纠正一次。遇到未知名称时，提示模型先按用途搜索。若纠正后仍请求不可用工具，系统关闭工具入口，让模型根据已确认的结果回答并说明未完成的部分。
- 仅 PTC 模式不自动补载。程序内部的子调用仍须在当轮可见范围内，实际执行后的拒绝不会触发重放。

混合模式只在已核验用户发起的回合挂载 `run_code`（`PtcTurn.OpenAsync` 要求来源 `FromKind=user`）：心跳、系统投递等非用户来源的回合不提供该入口，`search_tools` 也不会列出它。验证混合模式请新开会话并由用户发一条消息。

程序用 `tools.call` 调用本轮可见的常规工具，名称和参数与直接调用相同，返回值是文本。图片等非文本结果请使用常规工具直接获取。程序不能嵌套调用 `run_code` 或直接访问文件系统和网络。

```ts
const text = await tools.call({name: "file_read", args: {path: "README.md", head_lines: 10}})
inspect(text)
```

每个子调用都以当前智能体身份接受 PuddingStudio 的权限检查，目录与功能范围沿用常规工具规则。“自动审批”逐次裁决，“完全访问”持续到撤销，“完全访问（5 分钟）”到期后恢复自动审批。写入等操作会实际生效，后续调用被拒绝时不会自动撤销已经完成的操作。可在 `<DataRoot>/runtime/ptc/audit/` 核对各子调用的工具名和终态。

## 仅 PTC 模式与只读试点

下文适用于使用 DeepSeek 接口模型的“仅 PTC”模式。选择此模式后，在“PTC 只读目录”按行填写 1 至 16 个本工作区已有的相对目录，例如 `src/lib`。单独填 `.` 表示整个工作区。配置、敏感或构建目录与链接仍被排除。“搜索与并发设置”可单独关闭文本或文件名搜索，同时调用的工具数为 1 到 4。保存后新建会话。管理员可以统一指定只读范围，源码目录与固定样本二选一。

## 真实代码工作区

选择可以向当前 DeepSeek 服务商披露的源码。获准文件可能通过 `inspect` 返回模型。目录按轮次重新读取，也会包含新的、尚未提交的源码。凭据特征过滤和密钥服务检查无法识别所有敏感信息。不要授权包含私密内容的目录。

按下文前两项准备 Windows、Node、智能体和账号。确认实际工作目录与 `codeWorkspaceRoot` 相同。在指定实例的 `runtime` 内设置 `"toolMode": "ptc"`。在 `<DataRoot>/config/runtime.execution.json` 合并以下配置并替换实例、模板、路径。删除 `sampleRoot` 与 `sampleSha256`。保留其他运行配置。

```json
{
  "ptc": {
    "enabled": true,
    "allowedTemplateIds": ["general-assistant"],
    "allowedAgentIds": ["replace-with-agent-instance-id"],
    "allowedBindings": ["list_dir", "file_read", "file_search", "search_grep"],
    "preloadBindings": ["list_dir", "file_read", "file_search", "search_grep"],
    "codeWorkspaceRoot": "D:\\Projects\\Example",
    "codeDirectories": ["Source/Library", "Tests/LibraryTests"],
    "maxParallelSubCalls": 4
  }
}
```

智能体需获准使用对应工具，文件读取权限需包含选定目录及其路径前缀。若限制了读取规则，使用虚拟根目录时也需允许 `.`。不需要写文件、Shell 或网络权限。配置调整后按 [Guardian 手册](Desktop-Guardian.md)更新 Core，确认健康并新开会话。目录授权改变后旧会话拒绝继续。

### 使用和检查范围

可直接提问“查找 Library 中处理取消的实现，比较调用方如何传入 CancellationToken，引用文件名和行号”。程序可以先搜索再并行读取命中附近的内容。

```ts
const hits = await tools.search_grep({
  directory: ".", query: "CancellationToken", pattern: "*.cs", max_results: 4
})
const pages = await Promise.all(hits.matches.map(async hit => {
  const first = Math.max(0, hit.line - 2)
  const page = await tools.file_read({path: hit.path, offset_lines: first, limit_lines: 3})
  return {path: hit.path, line: hit.line, excerpt: page.text, state: page.completeness}
}))
inspect({pages, truncated: hits.truncated})
```

- `.` 表示可见目录树的根。路径使用正斜杠，大小写与源码一致。列目录仅返回一层的相对名称，文件名和文本搜索递归返回工作区相对路径。文本匹配按字面、区分大小写，不指定模式时搜索全部获准语言。行号从 1 开始，读取偏移从 0 开始。
- 单次读取最多 400 行及 8192 个 UTF-8 字节。`end` 表示读到末尾，`more` 表示还有完整行，`clipped` 表示首行本身过长。文件选择和内容在本轮冻结，下一轮重新捕获。不同文件可在捕获期间被编辑，因此视图不保证对应单一 Git 提交。
- [源码视图](../../Source/Pudding.Ptc/Windows/PtcSourceSnapshot.cs)只接受 1 到 16 个互不重叠的相对目录（`.` 表示整个工作区），限本地固定盘。每轮最多枚举 65536 个条目、处理 8192 个文件、读取 96 MiB。超过总限额、遇到硬链接或无法可靠打开的文件时停止本轮，请缩小授权目录或等待写入结束。
- 仅收录允许的 UTF-8 源码与文本扩展名（C#、TypeScript、JavaScript、Python、Java、Go、Rust、C++ 以及 Markdown、JSON/YAML、文本、CSV、SQL、配置等）。不展示隐藏项、重解析点、构建依赖、凭据和配置等受保护项、无权限文件、空文件、单文件超过 512 KiB 的内容或超出路径规则的条目。搜索和截断仅描述可见视图，不能据此推断整个项目没有其他命中。
- 可用审计中 `phase=opened` 事件的 `sourceFiles` 核对文件数量。若模型请求前即被拒绝，检查实际工作目录、路径大小写、目录重叠、授权、内容过滤和容量。若需关闭，按文末恢复流程操作。

## 准备固定样本测试环境

1. 在独立 DataRoot 中准备测试工作区和已绑定用户的主智能体，使用内置 API 路由，服务商 ID 为 `deepseek`，协议为 `openai` 或 `responses`。如果有执行快照，服务商、模型 ID 和协议都必须与快照一致。需要正常的工作区授权、工具防火墙与密钥服务。访客、子代理、CLI 会话和文本控制信封无权启动程序。
2. Windows x64 机器的 `%ProgramFiles%\nodejs\node.exe` 需匹配 [PtcPackage](../../Source/Pudding.Ptc/Windows/PtcPackage.cs) 固定的 Node v24.21.0 哈希。首次运行时按组件版本准备专用目录，启动受限进程自检。无法通过隔离检查时停止。
3. 在本地固定磁盘的测试工作区根下创建 `src`，仅放 1 到 64 个经人工确认可以发给模型的合成文件。每个文件为 1 到 65536 字节的 UTF-8 文本，文件名用英文字母或下划线开头，后接英文字母、数字或下划线，主名最长 63 个字符，扩展名为小写 `.cs`。不接受目录链接、硬链接、子目录或额外文件。样本不得含凭据或私人数据，程序可以通过 `inspect` 选择返回文件内容。
4. 用 `Get-FileHash -Algorithm SHA256 -LiteralPath <样本路径>` 核对每个文件。清单的相对路径区分大小写，使用正斜杠。运行时对文件持有只读句柄，并在请求模型前检查整份清单。

## 同时设置两处配置

从 Web 测试时，用有权访问该工作区的账号向单一智能体发起会话，确认该智能体的 Web 渠道已启用账号验证。服务端会校验该条消息的回执并复查当前访问权限。仅登录、修改消息字段或复用其他会话的记录均不能取得执行权限。

在 `<DataRoot>/agent-templates/<templateId>/manifest.json` 的 `runtime` 内设置 `"toolMode": "ptc"` 后再创建实例。模板配置只在创建时复制。已有测试实例直接修改 `<DataRoot>/agents/<agentInstanceId>/manifest.json` 的同一字段。保留其它配置。

在 `<DataRoot>/config/runtime.execution.json` 中合并下面的 `ptc` 对象。换成实际模板 ID（去掉 `global:` 前缀）、完整实例 ID 及绝对工作区根。示例哈希对应仅含 `// CancellationToken` 的 UTF-8 文件，无 BOM，无换行。

```json
{
  "ptc": {
    "enabled": true,
    "allowedTemplateIds": ["pilot"],
    "allowedAgentIds": ["replace-with-agent-instance-id"],
    "allowedBindings": ["list_dir", "file_read"],
    "preloadBindings": ["list_dir", "file_read"],
    "sampleRoot": "D:\\PuddingPtcLab\\workspaces\\sample",
    "sampleSha256": {
      "src/A.cs": "9BECB32AF8B51AF20EFF200FEC1C5BD1D88003656C01AB052C7E9D7F3077A470"
    },
    "maxParallelSubCalls": 4,
    "maxSubCalls": 32,
    "timeoutMs": 30000,
    "maxProgramBytes": 16384,
    "maxValueBytes": 65536,
    "maxTotalValueBytes": 524288,
    "maxInspectBytes": 6144
  }
}
```

若要启用搜索，在 `allowedBindings` 和 `preloadBindings` 两处同时加入 `search_grep` 或 `file_search`，也可同时加入两项。保留两个基础工具。两份列表必须包含完全相同的工具名，不得重复。确保智能体有对应工具和全部样本的读取权限。每次调用仍须经过权限检查。

配置由 Core 缓存。部署或更新后按 [Guardian 手册](Desktop-Guardian.md)启动对应测试构建，确认健康，再新建会话。工具清单和接口签名在会话内固定，变更后请新开会话。以上数值为试点上限，可调低。用 `maxParallelSubCalls=1` 可做串行对照。

## 验证调用

给测试智能体发送“检查 src 中哪些文件的前 40 行提到了 CancellationToken，只返回文件名”。一次模型回复最多一个 `run_code`，必填非空 `description` 和 `code`。下面是可用的程序体。

```ts
const dir = await tools.list_dir({path: "src", pattern: "*.cs", max_entries: 64})
const matches = await Promise.all(dir.entries.map(async entry => {
  const page = await tools.file_read({path: "src/" + entry.path, head_lines: 40})
  return page.text.includes("CancellationToken") ? entry.path : null
}))
inspect({matches: matches.filter(Boolean), truncated: dir.truncated})
```

- 仅 PTC 模式的请求函数清单只有 `run_code`。程序内目录枚举独占执行，每个独立文件读取均单独授权，最多并发四项，按提交顺序回传。读取接受 `head_lines`，也接受从 0 开始的 `offset_lines` 配合 `limit_lines`，窗口长度为 1 至 400 行。
- 预算由根和子调用共享。一个程序、一次枚举、两次读取占四次。刚好用完时，下一轮可以直接回答。历史中只保留根调用配对、程序摘要和经处理的输出。程序未显式输出的中间值不进入模型消息。
- 在 `<DataRoot>/runtime/ptc/audit/` 按运行 ID 的 SHA-256 查找 JSONL。核对调用 ID、子项序号、阶段、终态、用量和峰值。同一运行 ID 不可重放。若只见打开记录，先核验样本、模型回复格式及本轮是否调用了工具。若出现拒绝或中断，检查授权和截止时间，用新的运行 ID 重试。保留原日志。

## 验证搜索与短答

启用两种搜索后，可以要求模型仅返回找到的文件数及包含指定文本的行数。若结果截断，输出应注明数量只是下限。

```ts
const files = await tools.file_search({directory: "src", pattern: "*.cs", max_results: 64})
const hits = await tools.search_grep({
  directory: "src", query: "CancellationToken", pattern: "*.cs", max_results: 64
})
inspect({files: files.paths.length, lines: hits.matches.length,
  truncated: files.truncated || hits.truncated})
```

- `directory` 固定为 `src`，`max_results` 必填，范围 1 到 64。文件名模式不区分大小写，仅允许 1 到 64 个英文字母、数字、下划线、点、短横线、星号或问号。文本搜索可以省略模式，默认 `*.cs`。
- `query` 为区分大小写的字面文本，最长 128 个 UTF-16 代码单元，不能全为空白或含控制字符。按行返回，每条有相对路径 `path`、从 1 开始的 `line`、行首预览 `text` 和裁剪标记 `clipped`。预览最多 120 个 UTF-16 代码单元。命中位置可能在预览之后，可用 `file_read` 读取对应行。
- 搜索独占执行，仅使用本轮校验过的文件名和只读句柄。无索引查询、递归遍历、正则或外部命令回退。两次搜索加一次根调用消耗三次预算。
- 在首次请求模型前完成一次性 Worker 自检。首个程序使用自检通过的进程，根调用通过检查后才能提交代码。后续程序使用新进程。审计中的 `workerReadyMs` 记录前置准备耗时，包括等待可用槽位、准备运行环境和自检。根工具执行耗时不含这段时间。
- 流式回复中，若最近一次程序成功、`inspect` 有输出且输出未被截断，非空短答可直接结束。空答、工具失败以及原生工具调用保留原有处理。

## 关闭与恢复

只关闭某个智能体时，在任一编辑入口关闭 PTC，保存并新建会话。关闭会清除该智能体选择的只读目录，不影响其他智能体或部署策略。

将部署配置的 `ptc.enabled` 设为 `false`，将试点实例及其模板的 `runtime.toolMode` 改为 `native`，按上述流程重启并新建普通会话。单独关闭部署时，仍显式选择 PTC 的实例会拒绝运行。旧 PTC 会话保留模式标记，禁止切回原生工具继续执行。
