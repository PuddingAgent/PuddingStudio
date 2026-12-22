# 致谢 / Thanks

PuddingStudio（Pudding Agent）的架构设计与实现参考了许多开源项目、公开研究与社区文档。
在此向下列项目的作者与社区致以诚挚的谢意。

> 说明：本文件列出的是**设计参考与灵感来源**，不代表这些项目的代码被直接复制到本仓库；
> 各项参考的具体落地文档见「我们的参考记录」列。第三方许可以其各自仓库的 `LICENSE` 为准，
> 如有出入以上游为准。本项目自身以 Apache License 2.0 发布（见 [`LICENSE`](LICENSE)）。

## 一、工程参考与灵感来源

| 项目 | 仓库 | 我们参考了什么 | 我们的参考记录 |
|------|------|----------------|----------------|
| **Orca** | [stablyai/orca](https://github.com/stablyai/orca) | 多 Agent 并行编排、基于 Git Worktree 的隔离、`handoff` 单向所有权转移与阻塞式决策门、Skill 入口 + CLI 动态指南的零改造接入 | [外部智能体编排环境感知与 Hub 通信交接设计方案](Docs/12_features/外部智能体编排环境感知与Hub通信交接设计方案-2026-12-11.md)、[19_references/README.md](Docs/19_references/README.md) |
| **T3 Code** | [pingdotgg/t3code](https://github.com/pingdotgg/t3code) | AI 编程 Agent 控制平面形态、ACP 协议兼容、基于隐藏 Git ref 的回合级 Checkpoint 与 Diff/回滚、强契约 + 事件溯源 | 同上 |
| **OpenHanako** | [liliMozi/openhanako](https://github.com/liliMozi/openhanako) | 双进程保活、渐进式四层记忆编译、Fingerprint 防抖、CheckpointStore、PathGuard/OS 沙箱与插件权限模型 | [OpenHanako 项目评估](Docs/19_references/openhanako/README.md) |
| **DeepSeek Harness / Super-agent** | [deepseek-ai/dsh-superagent-prototype](https://github.com/deepseek-ai/dsh-superagent-prototype) | 常驻事件驱动 Agent 原型：插件/Hook/事件契约、工具系统对齐、消息卡片、Goal 模式与常驻运行模型 | [`Docs/19_references/`](Docs/19_references/README.md) 下的系列研究文档 |
| **DeepSeek Harness（PTC）** | [deepseek-ai/deepseek-harness](https://github.com/deepseek-ai/deepseek-harness) | 编程式工具调用（PTC）的调用形态与边界设计 | [PuddingAgent PTC 编程式工具调用设计方案](Docs/12_features/PuddingAgent-PTC编程式工具调用设计方案-2026-12-16.md) |
| **DeepSeek Chat Demo** | [deepseek-ai/chat-demo](https://github.com/deepseek-ai/chat-demo) | 流式协议解析、聊天投影（block index 与显示 index 分离）、SSE 对照测试材料 | [DeepSeek Chat Demo 源码对照与改进优先级](Docs/19_references/deepseek-chat-demo-源码对照与改进优先级-2026-11-15.md) |
| **Hermes Agent** | [NousResearch/hermes-agent](https://github.com/NousResearch/hermes-agent) | 「经验沉淀为 Skill，并在未来会话复用」的产品闭环（不复制其具体实现） | [ADR-064：自进化 PuddingAgent vs Hermes Agent 对比与落地](Docs/07_architecture/65ADR-064自进化PuddingAgent%20vs%20Hermes%20Agent对比分析ADR.md) |
| **deepseek-whalechan** | [Neko3000/deepseek-whalechan](https://github.com/Neko3000/deepseek-whalechan) | 系统预制的角色助手模板思路 | [Agent 系统预制模板完整快照与 DeepSeek 鲸鱼娘模板设计方案](Docs/12_features/Agent系统预制模板完整快照与DeepSeek鲸鱼娘模板设计方案.md) |
| **Microsoft FreeHand** | [microsoft/FreeHand](https://github.com/microsoft/FreeHand) | Agent Harness 的「苦涩教训」：面向强模型收敛策略层/执行层/上下文层 | [PuddingAgent Harness 极简化优化方案](Docs/12_features/PuddingAgent-Harness极简化优化方案-2026-12-18.md) |
| **Freefall** | [walidboulanouar/freefall](https://github.com/walidboulanouar/freefall) | 实时桌面助手的规划循环与画面变化检测 | [Pudding 实时桌面助手目标与分阶段设计方案](Docs/12_features/Pudding实时桌面助手目标与分阶段设计方案-2026-12-19.md) |
| **Opensky** | [saadkamal/opensky](https://github.com/saadkamal/opensky) | 简单指令本地匹配、视觉任务按需调用模型的命令分发与模型适配 | 同上 |

## 二、随仓库收录的参考子模块（`external/references/`）

| 项目 | 仓库 | 用途 |
|------|------|------|
| **vue-element-admin** | [PanJiaChen/vue-element-admin](https://github.com/PanJiaChen/vue-element-admin) | 管理台前端基座（`Source/PuddingPlatformAdmin/vue-element-admin`，见 [`.gitmodules`](.gitmodules)） |
| **claude-reviews-claude** | [openedclaude/claude-reviews-claude](https://github.com/openedclaude/claude-reviews-claude) | 外部参考阅读材料（`external/references/claude-reviews-claude`） |
| **IndepthCoding-Guide** | [richardy2012/IndepthCoding-Guide](https://github.com/richardy2012/IndepthCoding-Guide) | 开源项目源码深度研究指南（`external/references/IndepthCoding-Guide`） |

## 三、基础生态

PuddingStudio 构建在 .NET 10、WinUI 3、Entity Framework Core、SQLite、Vue 3 等优秀开源生态之上，感谢这些项目的维护者与社区。

## 四、更正与补充

如果某个参考项目未被列出，或某条描述与事实不符，欢迎指出；我们会在核实后更新本文件。
