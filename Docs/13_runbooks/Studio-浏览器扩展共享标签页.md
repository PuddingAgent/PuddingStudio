---
title: PuddingStudio 共享 Chrome 或 Edge 标签页
author: hyfree
date: 2026-12-27
last_reviewed: 2026-12-27
status: active
description: "在浏览器扩展里把单个网页临时交给桌面端的一个主对话，按需允许操作并随时停止。"
categories: [docs, runbooks]
tags: [studio, browser, extension]
related_docs: [Docs/13_runbooks/Desktop-Guardian.md]
related_files: [Source/PuddingBrowser.Extension/chromium/manifest.json, Source/PuddingBrowser.Extension/ExtensionBridge.cs, Source/PuddingBrowser.AgentTools/BrowserExtensionTool.cs, TestScripts/test-browser-extension.mjs]
slug: runbooks-studio-browser-extension
draft: false
---

# PuddingStudio 共享 Chrome 或 Edge 标签页

当你希望助手查看已经登录的网站时，可以只把当前标签页共享给本机 PuddingStudio 的一个主对话。网页文字和控件名称会进入对话并交给所用模型处理。请避开包含密码、验证码、支付资料或其他敏感内容的页面。

## 安装一次

1. 使用包含 `browser_extension` 的桌面端 Core。源码升级走 [Desktop Guardian](Desktop-Guardian.md) 的 Core 更新流程。扩展目录为安装包的 `core/tools/browser-extension`，开发时可直接选用[源码目录](../../Source/PuddingBrowser.Extension/chromium/)。
2. 在 Chrome 打开 `chrome://extensions`，或在 Edge 打开 `edge://extensions`。开启开发者模式，选择「加载已解压的扩展程序」，选中直接包含 `manifest.json` 的目录。建议将「PuddingStudio · 共享标签页」固定到工具栏。
3. 使用内置模型驱动的通用助手。已有智能体若找不到工具，在工具权限中启用「共享浏览器标签页」。管理员可在「工作区 → 渠道管理 → 渠道信任 → Chat 页面」核对该智能体的信任设置。启用信任会影响该智能体已获授权的其他工具，请按实际需要选择。

## 每次共享

1. 在桌面端主对话发送「请用 browser_extension 连接我的浏览器，给我连接码，等我确认后再读取页面」。
2. 在目标网页点击扩展图标，核对网站地址，粘贴刚才对话给出的完整连接码。两分钟内有效，再次申请会替换旧码。不要使用网页、邮件或其他人给出的连接码。
3. 默认点「只读共享」。若需要助手代为操作，先勾选「允许点击、填写和滚动」。点击可能直接提交表单或使用你的登录身份完成操作。
4. 回到原对话，告诉助手「已共享，请概括当前页面」或给出具体操作要求。浏览器里保持目标标签页选中。只读时可自行滚动后让助手重读。
5. 完成后点扩展中的「停止共享」，也可让助手停止。每次最长十分钟。关闭页面、跳到不同来源或连接中断会结束共享。要换页或更改权限，先停止再重新连接。

## 能力与限制

- [扩展](../../Source/PuddingBrowser.Extension/code_map.md)使用 [activeTab](https://developer.chrome.com/docs/extensions/develop/concepts/activeTab) 和 [scripting](https://developer.chrome.com/docs/extensions/reference/api/scripting) 临时访问用户选择的普通 HTTP 或 HTTPS 页面。目标环境为支持 Manifest V3 的 Chromium 116 及以上，后台采用[扩展服务工作线程的 WebSocket 保活](https://developer.chrome.com/docs/extensions/how-to/web-platform/websockets)。
- 只处理主文档当前视口，快照最多返回 6,000 个字符和 80 个控件。不会主动读取表单值、Cookie、浏览历史或其他标签页。网页本身显示的个人信息仍可能出现在快照中。
- 支持普通按钮、同源链接和文本框。跨域框架、画布、需要真实键鼠事件的控件和浏览器内置页面可能无法操作。扩展不提供任意脚本执行、文件上传、截图或跨站导航工具。
- [工具](../../Source/PuddingBrowser.AgentTools/BrowserExtensionTool.cs)只对可信 Chat 主对话开放，按账号、工作区、智能体、会话及对话绑定。任务、子代理、其他渠道不能沿用共享。原有内置浏览器的工具与此扩展分开。
- `pair` 请求连接码，`status` 检查连接及读写权限，`snapshot` 返回页面版本和元素编号。每次 `click`、`fill` 或 `scroll` 都必须带上最新的 `expected_page_version`。点击和填写还需要 `ref`。收到已派发回执后重新获取快照确认效果。超时或断开时先检查页面，避免重复提交。`stop` 撤销连接或待用连接码。

## 排查

- 连接失败时确认桌面端仍在运行，重新申请连接码并核对扩展版本。更新源码后在扩展管理页点「重新加载」。无需粘贴系统密钥或开放新端口。
- 提示无法共享时切到普通网页，从工具栏重新打开扩展。若提示页面变化，让助手重新获取快照。操作被拒绝时检查是否只读或已切换标签页。
- 开发验收使用[宿主测试](../../Tests/PuddingHost.Tests/BrowserBridge/BrowserExtensionTests.cs)和[隔离浏览器脚本](../../TestScripts/test-browser-extension.mjs)。先用 pnpm 安装前端依赖和 Playwright Chromium。在仓库根目录将 `PUDDING_EXTENSION_TEST_ROOT` 设为当前仓库绝对路径，筛选宿主测试 `FullyQualifiedName~ChromiumSharesOnlyTheChosenTab`。测试启动临时浏览器资料目录和本地测试站点，无需登录个人账号。
