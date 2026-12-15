---
title: 2026-12-15 PuddingStudio Linux 部署检查
author: hyfree
date: 2026-12-15
last_reviewed: 2026-12-15
status: archived
description: "记录 Ubuntu 只读环境检查、Linux x64 两种发布方式和三种首启配置的复现结论。"
categories: [docs, changelog]
tags: [puddingstudio, linux, deployment]
related_docs: [Docs/14_reports/PuddingStudio-Linux-x64-部署条件与首启验证-2026-12-15.md]
related_files: [Source/PuddingHost/Hosting/PuddingDataRootBootstrapper.cs, Source/PuddingSecretReferences/BootstrapSecretFile.cs]
slug: changelog-2026-12-15-puddingstudio-linux-readiness
draft: false
---

# 2026-12-15 PuddingStudio Linux 部署检查

新增 [Linux x64 部署条件与首启验证报告](../../../14_reports/PuddingStudio-Linux-x64-部署条件与首启验证-2026-12-15.md)，记录目标机只读核对、隔离复现和后续验收顺序。未改产品源码、目标机配置或运行服务。

在 `f821fc0` 对应源码上，前端生产构建与体积检查通过，Core 自包含和框架依赖发布均成功。隔离 Linux 环境下，2 种发布方式各测 3 种配置，6 次均在登录密钥写入 Windows DPAPI 缓存时退出，HTTP 就绪 0 次。

未完成 Linux 凭据存储适配、目标机部署与功能验收。本次范围为可部署性检查。
