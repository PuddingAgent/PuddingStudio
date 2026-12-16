---
title: PuddingStudio 真实会话前台操作验收
author: hyfree
date: 2026-12-16
last_reviewed: 2026-12-16
status: archived
description: "解锁后，DeepSeek Flash 实际完成了计算器键盘编辑、看图点击加法和字符映射表选字。"
categories: [docs, changelog]
tags: [windows, computer-use, qa]
related_docs: [Docs/14_reports/2026-12-16-PuddingStudio解锁后计算器与字符映射表实测.md]
related_files: []
slug: changelog-studio-chat-visible-input-20261216
draft: false
---

# PuddingStudio 真实会话前台操作验收

解锁后，DeepSeek Flash 实际完成了计算器键盘编辑、看图点击加法和字符映射表选字。

- 新增[实测报告](../../../14_reports/2026-12-16-PuddingStudio解锁后计算器与字符映射表实测.md)及[截图](../../../20_resources/Images/computer-use/2026-12-16/)。四个成功回合共 6 次按键、5 次鼠标点击、2 次控件切换、20 次图像回读，保留 18 张不同原图。未修改产品代码。
- 计算器最终显示 −731，字符映射表选入 A 并核对 U+0041。已撤销窗口工具授权、停用测试助手，Guardian 健康。
- 控件操作先遇到授权超时和 `user_active`，用户重新确认后，模型完成“高级查看”关 → 开 → 关，控件数 189 → 236 → 189，初始与恢复原图哈希一致。首次计算器聚焦失败，字符框直接按键没有改变画面，均已记录。
