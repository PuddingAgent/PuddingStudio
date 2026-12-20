---
title: DeepSeek 纯视觉操作 Wireshark 验收
author: hyfree
date: 2026-12-16
last_reviewed: 2026-12-16
status: active
description: "DeepSeek 在真实 PuddingStudio 聊天中按窗口截图定位第 6 帧，展开 Server Hello 和证书，复核套件与序列号。"
categories: [docs, reports]
tags: [computer-use, vision, wireshark, deepseek]
related_docs: [Docs/13_runbooks/Computer-Use.md, Docs/14_reports/2026-12-16-PuddingStudio-DeepSeek自启动与Wireshark握手验收.md]
related_files: [Source/PuddingComputer.Worker/WindowVisual.cs, Source/PuddingComputer.WorkerTests/WorkerTests.cs]
slug: reports-2026-12-16-deepseek-visual-wireshark
draft: false
---

# DeepSeek 纯视觉操作 Wireshark 验收

DeepSeek 在当前 PuddingStudio 主实例中自行找到 Wireshark，选中第 6 帧，展开 Server Hello 和 Certificate，读出了协商套件、证书长度和证书签名算法。首次抄录序列号时漏了一位。独立会话对照同一张截图里的协议树和 DER 字节，复读正确。

## 取证范围

- [上一轮抓包](2026-12-16-PuddingStudio-DeepSeek自启动与Wireshark握手验收.md)由 DeepSeek 调用受限脚本启动 Wireshark，生成一条本机 TLS 1.2 连接，并用 TShark 核对。此次复用仍打开的同一份 15 帧回环抓包，文件 SHA-256 与上次一致。没有新开抓包，也没有验证图形界面上的开始和停止录制。
- 会话 `3d2c31bed83e40f9bc9507a89d565926` 使用独立智能体和 `deepseek-flash`。仅给出标题过滤词 `Studio-TLS-818f7833` 和操作目标。模型自行查询窗口，未预填句柄、进程号、坐标、帧号、套件或证书值。未使用 Shell、TShark、文件读取或控件树文本。操作方式见[电脑操作手册](../13_runbooks/Computer-Use.md)。
- 初次原生授权超时，未执行控制。用户确认可以继续后，两轮操作各在本机确认一次。结束后已撤销会话截图和操作授权，停用两个测试智能体并核对渠道为受限模式。
- Guardian 接受 Core 请求 `5c8af7c0-2698-49a4-b6db-f406affea3bc`，状态 `healthy`。核对运行目录 12 个文件的 SHA-256，全部与候选包相符，就绪检查返回 200。

## 截图证据

事件号取自会话记录。原图来自 945 × 658 像素的目标窗口，编号图只辅助定位。以下数值可在对应原图核对。

| 事件 | 画面或动作 | 核对结果 |
|---|---|---|
| 41、47、53 | 第一次点到第 5 帧，重新观察后改选第 6 帧 | 服务端报文 1256 字节，列表显示 Server Hello 和 Certificate |
| 83、89 | 展开 TLS 记录与 Server Hello，核对十六进制区 | 类型 2，长度 81，TLS 1.2（`0x0303`），`TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384`，套件字节 `c0 30` |
| 107、113、125、134 | 先展开相邻的 Server Key Exchange，再找到证书消息和列表 | Certificate 类型 11，消息体 749 字节，证书列表 746 字节，单张证书 743 字节 |
| 244、250、256、262 | 选中证书后连续两次点击文字，三个画面哈希相同。改点左侧箭头后展开 | 状态栏确认 743 字节，外层签名算法为 `sha256WithRSAEncryption` |
| 274、280 | 展开 signedCertificate | X.509 v3，序列号 `37 E6 6B 69 F0 50 09 CB`，内层签名算法与外层一致 |
| 286、298 | 展开 issuer 和 validity | 签发者被窗格截断，未展开主体和具体起止时间，无法据此确认完整名称和日期 |

套件名表示 ECDHE 密钥交换，RSA 身份认证，AES-256-GCM 加密及完整性保护，TLS 1.2 PRF 使用 SHA-384。证书自身的签名算法是另一个字段。曲线、握手签名、公钥位数、主体与有效期的独立结果见上次抓包记录。

## 操作记录与误差

| 轮次 | 窗口查询 | 图像快照 | 投递点击 | 投递滚动 | 拦截 | 调用合计 |
|---|---:|---:|---:|---:|---:|---:|
| `8b15c8981471496cb3e89b66de561c51` | 1 | 16 | 9 | 5 | 2 | 33 |
| `363a5535bd114a11aa28386e5da17fac` | 1 | 13 | 7 | 4 | 1 | 26 |
| 合计 | 2 | 29 | 16 | 9 | 3 | 59 |

- 计数来自工具请求事件，模型自报的 32 次和 27 次各有偏差。29 次快照都附有原图和编号图，无控件行。实际投递使用像素坐标。两次滚动因窗口或输入状态变化被拦截，另一次点击参数未通过控件与图像互斥校验。投递只表明消息发出，操作效果需看下一张截图。
- 首次报告把序列号写成 `37E66B69F0509CB`。独立读图会话 `8225fed43cd74952990e0360f29cd88a` 的轮次 `89393cf64688430c919999a58349bb8c` 只收到事件 280 原图和按字节核对要求，未提供答案或调用工具。它在偏移 `0x9D` 读到 `02 08`，随后 8 字节为 `37 E6 6B 69 F0 50 09 CB`，与左侧序列号及先前的独立解析一致。复核由测试者另行发起，未自动执行。
- [编号图生成](../../Source/PuddingComputer.Worker/WindowVisual.cs)原先在顶部密集区域耗尽 80 个候选。现在轮流从 5 × 8 个区域取点，并检测独立小图形，覆盖下方协议树。[回归测试](../../Tests/Pudding.Computer.Windows.Tests/PuddingComputer.Worker/WorkerTests.cs)验证密集工具栏不会挤掉底部目标。独立读图的 3 个编号定位问题答对 2 个，TCP 行选中了文字旁的编号。此次两轮点击与滚动未验证直接使用编号投递。
- 本机证据包位于 `.work/studio-visual/20261216-1448/Wireshark-DeepSeek-GUI.zip`。按轮次目录和事件号对应原图、编号图、步骤及未修改的模型回复。未验证其他 DPI、窗口缩放、TLS 1.3 或其他应用的操作可靠性。
