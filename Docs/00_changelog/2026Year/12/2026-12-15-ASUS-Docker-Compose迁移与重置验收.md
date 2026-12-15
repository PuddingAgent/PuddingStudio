---
title: 2026-12-15 ASUS Docker Compose 迁移与重置验收
author: hyfree
date: 2026-12-15
last_reviewed: 2026-12-15
status: archived
description: "ASUS 的 Core 与 Web 迁入 Docker，原工作区和密钥保留，容器重建、隔离重置及公网 HTTPS 登录验证通过。"
categories: [docs, changelog]
tags: [docker, linux, nginx, deployment, reset]
related_docs: [Docs/13_runbooks/PuddingStudio-Linux-Core-Web.md, Docs/00_changelog/2026Year/12/2026-12-15-Linux独立服务与Web反代验收.md]
related_files: [Tools/Maintenance/pudding-compose/compose.yaml, Tools/Maintenance/pudding-compose/build/Dockerfile, Tools/Maintenance/pudding-compose/build/healthcheck.sh, Tools/Maintenance/pudding-compose/maintenance/pudding-credentials.service, Tools/Maintenance/pudding-compose/maintenance/reset.sh]
slug: changelog-2026-12-15-asus-docker-compose
draft: false
---

# 2026-12-15 ASUS Docker Compose 迁移与重置验收

在[独立服务](2026-12-15-Linux独立服务与Web反代验收.md)基础上改用[部署模板](../../../../Tools/Maintenance/pudding-compose/code_map.md)，更新[运行手册](../../../13_runbooks/PuddingStudio-Linux-Core-Web.md)。服务器项目目录为 `/raid10/docker/pudding`。沿用已验收的 Core 和 Web，使用固定摘要的 .NET 10.0.16 基础镜像。原服务已停用，保留原安装和迁移前冷备。宿主负责解封服务凭据及转发原 Nginx 套接字。业务数据与容器分开存放。

使用管理 API 修改已有管理员的初始密码，未清空正式数据。容器强制重建后就绪 200，密钥文件与迁移前一致。仅发布宿主回环端口，局域网直连被拒绝。5 份部署文件的 SHA-256 与仓库模板一致。独立测试容器验证未确认时拒绝重置、确认后恢复初始化快照、还原备份后原账号可用。测试容器已清理。

复测时 CDN 已提供有效证书，未修改云端配置。公网 HTTPS 首页 200，登录和身份接口 200，默认工作区返回 1 个助手，工具目录返回 20 个宿主工具包。认证前后匿名工作区请求均为 401，引导状态为 403。登录与业务响应禁止缓存。使用初始密码开放公网登录存在风险，应尽快更改密码。未重启整机，未配置模型服务商或执行模型调用。
