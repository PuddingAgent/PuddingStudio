---
title: Guardian 部署与 DeepSeek Flash 多轮对照
author: hyfree
date: 2026-12-16
last_reviewed: 2026-12-16
status: active
description: "Guardian 已验收新 Core。相同的 12 次 shell 调用中，截断由 6 次降至 2 次。6 轮任务从服务端受理到完成的中位耗时由 5.43 秒降至 4.21 秒。"
categories: [docs, reports]
tags: [guardian, harness, deepseek, performance]
related_docs: [Docs/13_runbooks/Desktop-Guardian.md]
related_files: [Source/PuddingRuntime/Services/AgentExecution/ToolResultContextPolicy.cs, Source/PuddingCore/Platform/LlmOptions.cs, Source/PuddingRuntime/Services/AgentExecution/AgentExecutionService.Streaming.cs, Source/PuddingDesktop.Guardian/GuardianController.cs]
slug: reports-guardian-core-deepseek-comparison-2026-12-16
draft: false
---

# Guardian 部署与 DeepSeek Flash 多轮对照

Guardian 已验收新 Core。相同的 12 次 shell 调用中，截断由 6 次降至 2 次。6 轮任务从服务端受理到完成的中位耗时由 5.43 秒降至 4.21 秒。

**最可靠的收益是中等输出不再截断。** 前后两次执行的 6 条提示、12 条 shell 命令、12 份原始输出逐项相同，两版均算对 6 批订单，并在 4 次追问中正确引用前一批的金额。两边主模型各调用 20 次。新版首轮多一次 `search_tools`，计入执行耗时，单独从 shell 分母中排除。

## 耗时与截断

时间单位为毫秒，表中均取中位数。服务端受理到完成包括调度和执行。分项之间有嵌套，不能直接相加。

| 指标 | 每版样本量 | 原版 | 新版 | 变化 |
| --- | ---: | ---: | ---: | ---: |
| 受理到完成，turn.accepted → turn.completed | 6 | 5,425.5 | 4,206 | −22.5% |
| 受理到开始，turn.accepted → turn.started | 6 | 1,325.5 | 1,054 | −20.5% |
| 执行，TURN_COMPLETE total | 6 | 3,971.5 | 3,329.5 | −16.2% |
| 上下文组装，agent.context.assemble | 6 | 308.5 | 278.5 | −9.7% |
| 记忆召回，memory_recall | 5 | 316 | 264 | −16.5% |
| 每次模型请求准备，agent.llm.prepare | 20 | 81 | 18 | −77.8% |
| 模型流式调用，chat_stream | 20 | 581 | 572 | −1.5% |
| 每条消息首次模型响应，PROVIDER_TTFT | 6 | 190.5 | 223.5 | +17.3% |
| 每条消息的工具总耗时，TURN_COMPLETE tools | 6 | 1,135.5 | 885.5 | −22.0% |
| 主模型请求体，字节 | 20 | 35,011 | 41,457 | +18.4% |

每次工具调用按实际成功执行的 shell 审计记录计数。分子取同会话的 `Spilled oversized tool result tool=shell`。这里的截断表示只把预览放进模型上下文，完整结果仍在落盘文件中。

| 输出类型 | 每版调用数 | 原版截断 | 新版截断 |
| --- | ---: | ---: | ---: |
| 简短金额计算 | 6 | 0 | 0 |
| 2～8 KiB 订单明细 | 4 | 4 | 0 |
| 大于 8 KiB 订单明细 | 2 | 2 | 2 |
| 合计 | 12 | 6（50.0%） | 2（16.7%） |

截断率下降 33.3 个百分点，截断次数减少 66.7%。新版遥测记录的两次超限为 9,398 和 9,646 字节，预览均为 8,192 字节，未检测到回读或重跑。每个版本均有 12 次成功的 shell 审计记录，无失败。新版 6 条 Harness 记录的终止原因均为 Done。

## 逐轮核对

表中“执行”为 TURN_COMPLETE total，“受理至完成”取会话事件时间戳之差。每格均按原版 → 新版排列，单位为毫秒。

| 批次 | N / 除数 / 单价 | 总件数 / 金额 | 执行 | 受理至完成 | 明细截断 |
| --- | --- | --- | --- | --- | --- |
| A1 | 96 / 18 / 7 | 786 / 5,502 | 4,604 → 6,048 | 6,007 → 7,297 | 是 → 否 |
| A2 | 164 / 19 / 11 | 1,446 / 15,906 | 3,893 → 4,702 | 4,779 → 6,175 | 是 → 否 |
| A3 | 300 / 20 / 13 | 2,850 / 37,050 | 3,431 → 3,165 | 4,581 → 4,186 | 是 → 是 |
| B1 | 104 / 18 / 7 | 870 / 6,090 | 3,719 → 3,494 | 5,523 → 4,226 | 是 → 否 |
| B2 | 172 / 19 / 11 | 1,540 / 16,940 | 8,256 → 2,588 | 9,899 → 3,059 | 是 → 否 |
| B3 | 308 / 20 / 13 | 2,886 / 37,518 | 4,050 → 2,609 | 5,328 → 3,866 | 是 → 是 |

- **启动和外部波动影响明显。** 新版在健康验收后约 2 秒收到 A1，原版已运行约 17 分钟。新版 A1 首次请求准备耗时 537 ms，另有工具发现及短回复重试。A2 的首次记忆召回耗时 1,416 ms，其中分块检索为 1,327 ms。原版同轮召回为 316 ms。后四轮新版执行均较快。
- **总耗时对 B2 很敏感。** 6 轮执行耗时合计 27,953 → 22,606 ms。原版 B2 两次工具调用共 4,238 ms，新版 745 ms。将这一对同时排除，其余 5 轮的执行合计为 19,697 → 20,018 ms。保留全部样本报告中位数，不能据此承诺固定的提速比例。
- **短会话的适用范围有限。** 两版首条消息均无 memory_recall 记录。新版 5 次召回均未命中历史记忆，分块检索中位数为 227 ms。此前 2026-12-12 14:52 至 12-15 09:35 的 60 份日志里，主模型请求体中位数约 965 KB，准备耗时中位数为 1,083 ms，组装为 5,996 ms。同时间窗 shell 审计 206 次，系统记录 41 次截断（19.9%）。历史任务的负载和输出分布不同，仅作为背景。没有把缺少同口径审计分母的 terminal_* 纳入截断率。
- **下一项值得复测的是已有大历史会话。** 需使用同等历史长度、相近工具集和相同预热条件，分别测首次召回与后续轮次。当前对照无法证明原先约 950 KB 请求的耗时降幅。

## 部署范围与恢复记录

本次按[Guardian 运行手册](../13_runbooks/Desktop-Guardian.md)操作本仓库的 Desktop 和 `D:\Data`，经本机 Guardian 8200 端口执行。Core 地址由 Desktop 返回，实测端口为 80。另一工作树的 4300 实例使用独立数据目录，未参与部署或统计。时间均为北京时间。

| 步骤 | Guardian requestId | 验证 |
| --- | --- | --- |
| 启动原安装版 | `adb9cdc5460d4e66822c6d153affa188` | 07:42:01 healthy，Core PID 36424 |
| 仅构建 Core | `d8e272df1cbb4085b120eeb42dd85369` | 07:45:25 built，构建日志记录 0 个错误、213 条警告，主要为可空性和过时 API 警告 |
| 首次部署 | `32535fb049304760ae391fb627572ec4` | 部署进入回滚，08:00:55 自动回滚报 IOException，事务保留 |
| 恢复未完成事务 | `fb7056d691f349c9affd5d19b5d1b6c1` | 08:02:40 rolled-back，Desktop PID 7284，Core PID 18540，旧包抽查 6 项均一致，ready 200 |
| 重试同一候选包 | `d835493cb00e4589aaf6319e1ec515be` | 08:03:56 healthy，Desktop PID 7284，Core PID 42248，ready 200，pending=false，monitoring=true |

首次部署时，外部状态查询进程通过 `LoadFrom` 加载了在线 Core 目录的 `PuddingSecretReferences.dll`，存在占用文件的风险。停止该查询进程，改用候选包的程序集字节在内存中解析配置引用，随后由 Guardian 完成恢复。Guardian 只记录了异常类型，未指明冲突文件，无法确认唯一原因。恢复过程按产品设计重启了 Desktop 与 Core，重试只替换 Core。

原版 `PuddingCore.dll` 版本对应 `5bef44a`。构建时 HEAD 为 `71a9b83`，含 `b009813`、`a315e60`、`65e555c`、`196edb9`、`2f7cdbc`。当时工作树还包含 Harness 审计和 Buffered 路径的并行改动，共 16 个非测试 C# 或项目文件，构建前后这些文件的哈希一致。用实际产物标识此版本，不能单靠 HEAD 复现，也不能将时间变化归因于单个提交。

使用 `frontendMode=skip` 保留静态前端。部署重试指定 `prebuilt-artifact`、候选目录和入口程序集 SHA-256。下表给出安装目录独立复核的 SHA-256 前 12 位。

| 文件 | 原版 | 新版 |
| --- | --- | --- |
| PuddingAgent.dll | F47A7748AA72 | F80305AFB9E9 |
| PuddingRuntime.dll | 0B5826F3B8AB | 921192362073 |
| PuddingCore.dll | 6BB074CB665D | 1A72F4660FA2 |
| PuddingMemoryEngine.dll | DE69FCE94783 | 3A81A39062B7 |
| PuddingCodeIntelligence.dll | A625B46460F8 | F243525905DF |
| wwwroot/admin/index.html | 5D9320F28E82 | 5D9320F28E82 |

## 测试方法

每个版本使用一个新建的临时测试智能体和独立主会话，沿用通用助手模板，选择 `deepseek-flash`、深度记忆检索和 high 推理强度。仅在测试智能体上启用工作台登录身份校验和 shell，关闭文件写入和网络工具权限。通过本机工作台的会话接口逐条提交，等待每条进入完成状态，不并行。

每个版本按 A、B 顺序执行两组，每组 3 条连续用户消息。首条生成订单并汇总，后两条还要求报告上一批金额。每条都要求先用 PowerShell 输出按编号生成的订单明细和总件数，再单独调用 shell，将总件数乘以单价。订单编号从 1 到 N，每条的件数等于编号对指定除数取余。明细按 `order-0001,region=CN,units=01` 的格式输出，末尾附 TOTAL。测试指令明确禁止重跑和读取落盘文件，因此不能用这组数据估计减少的回读次数。

旧版启动后自动恢复的其他任务，以及正式测试前因发件身份未绑定而无法执行工具的两次会话探测，均按会话 ID 排除。后者表明仅凭回复中的算术答案无法判定工具执行成功。正式样本通过会话事件、系统日志和工具审计三方核对。

## 证据与收尾

- 原版窗口为 07:58:25 至 07:59:05，新版为 08:03:58 至 08:04:28。系统日志分别在 `D:\Data\logs\system\pudding-20261216_002.log` 和 `pudding-20261216_004.log`。只选取对应的两条正式会话。
- 会话事件核对模型、命令、输出、退出码和答案，服务端受理至完成取 UTC 时间戳差，逐条四舍五入至毫秒。另以客户端约 550 ms 轮询核验完成状态，提交至观测完成的中位数为 6,115 → 4,279 ms，含轮询误差。
- 工具审计在 `D:\Data\logs\audit\2026-12-16.jsonl`，新版脱敏遥测在 `D:\Data\telemetry\harness-2026-12-16.jsonl`。Guardian 时间线见 DesktopHome 下的 `guardian/guardian.log`。
- 已将测试智能体的 Web 渠道恢复为受限模式，关闭 shell，停用并移除工作区引用。测试会话已归档，日志与审计保留。复核新 Core 的进程路径与父进程，确认 Guardian 仍为 healthy，ready 200。
