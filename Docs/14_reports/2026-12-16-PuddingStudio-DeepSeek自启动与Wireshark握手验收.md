---
title: PuddingStudio 真实会话与 Wireshark 握手验收
author: hyfree
date: 2026-12-16
last_reviewed: 2026-12-16
status: active
description: "DeepSeek 在当前主实例启动 Wireshark，定位图形窗口并只读解析一条测试连接。"
categories: [docs, reports]
tags: [computer-use, wireshark, tls, deepseek]
related_docs: [Docs/13_runbooks/Computer-Use.md]
related_files: [TestScripts/test-studio-tls-loopback.ps1, Source/PuddingComputer.Windows/WindowsAppLauncher.cs]
slug: reports-2026-12-16-studio-wireshark
draft: false
---

# PuddingStudio 真实会话与 Wireshark 握手验收

## 验收范围

当前主实例通过 Guardian 接受 Core 请求 `e570af4c-d7cc-4c95-82f5-c062feb3965f`，Desktop 未替换。核对 10 个文件哈希，健康检查返回 200。测试使用独立智能体、模型 `deepseek-flash` 和真实聊天会话 `7ba7f9a8f07d45c7b2ca61ac90672c3a`。测试指令没有给出窗口句柄、进程号、点击坐标、协商结果或证书信息。

Wireshark 通过聊天中的 Shell 调用[受限回环测试脚本](../../TestScripts/test-studio-tls-loopback.ps1)启动。该脚本只用本机固定的 Wireshark 程序、回环网卡和已绑定的两个端口，12 秒后停止。脚本为独立客户端和服务端建立一次 TLS 1.2 连接，信任只在该测试客户端内生效。选择 TLS 1.2 便于在报文中直接核对证书，未测试 TLS 1.3、外网服务或已有用户流量。模型通过窗口工具核对图形程序，用同包 TShark 读取 pcapng，没有通过鼠标点击录制按钮。

## 最终轮次

`ae34fa52375b4d209223cc4aee73b3e3` 一次启动，脚本返回窗口过滤词及文件路径。模型在事件 307 根据标题查到唯一窗口并核对进程，等停抓后读取包，从握手证书字段解码 DER。外部复核比对了每帧的端点、独立握手记录、证书指纹和模型答复。Wireshark 原始窗口可见第 6 帧的 Server Hello、Certificate、Server Key Exchange，状态栏为 15 帧，丢失 0。

| 核对项 | 报文或证书结果 |
|---|---|
| 连接 | 仅 127.0.0.1 的 8258 与 443 端口之间的 15 帧 |
| 第 4 帧 | Client Hello，提供候选套件 |
| 第 6 帧 | Server Hello、Certificate、Server Key Exchange、Server Hello Done，握手类型依次为 2、11、12、14 |
| 协商结果 | TLS 1.2，`0x0303`，`TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384`，`0xC030` |
| 密钥交换与身份 | ECDHE，secp384r1 / P-384，RSA 认证，握手签名 `rsa_pss_rsae_sha256`，`0x0804` |
| 加密与摘要 | AES-256-GCM 提供加密与完整性，TLS 1.2 PRF 使用 SHA-384 |
| 证书 | 自签名，主题和签发者均为 `CN=studio-loopback.test`，序列号 `37E66B69F05009CB` |
| 有效期 | 北京时间 2026-12-16 14:30:39 至 15:32:39 |
| 公钥与证书签名 | RSA 2048 位，指数 65537，证书签名 `sha256WithRSAEncryption`，DER 长度 743 字节 |
| 证书 SHA-256 | `635CDAED13775CE8476E47C9E272F30C116A86A943A8B4C5F11E2EDEE12ADEC0` |
| pcapng SHA-256 | `339CBBECCE95A345D5951DD8051634F4B6145B5B3F0BC4FA641D699500C6FEB0` |

本机证据位于 `.work/studio-tls/818f7833aaa6466083bd0025fa8c37f5/`，含抓包、公开证书、握手解析和窗口原图。可用显示过滤器 `tls.handshake.type == 2 || tls.handshake.type == 11`，展开第 6 帧的 TLS 记录核对。只在本地保留这些运行产物。

## 故障与复测

- 初次抓包时，GUI 继承输出管道，模型查询了包含其他 PowerShell 进程在内的命令行才找回文件路径。第二次脚本仍未回传，模型按要求停止。最终采用 Windows Shell 启动并使用独立配置和标题。验收轮次没有再枚举进程，也没有读取其他文件。会话 Shell 授权已撤销。
- 计算器初次启动时出现短暂的 CoreWindow，窗口被重新挂到应用宿主。排除过渡窗口后，模型成功区分已有同名窗口与新建实例。新建字符映射表也能按标题、进程和窗口身份匹配。运行方法见[电脑操作手册](../13_runbooks/Computer-Use.md)。
- 前台切换受 Windows 当前桌面状态限制。最终版本尝试切换 Wireshark 和字符映射表后未获得原生焦点，未发送键鼠。计算器在此前复测中也未成功输入，遮挡时的观察已被拒绝。没有把启动成功计为输入成功。
- 窗口工具按启动返回的身份在三个字符映射表中选出唯一实例。事件 426 请求控件访问，原生确认框显示，90 秒内未获用户确认。事件 427 返回 `window_access_timeout`，模型未重试，未切换“高级查看”。测试完成后已撤销控件工具授权，将专用智能体关闭并恢复受限渠道。
