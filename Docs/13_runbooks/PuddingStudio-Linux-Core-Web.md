---
title: PuddingStudio Linux Core 与 Web 运维手册
author: hyfree
date: 2026-12-15
last_reviewed: 2026-12-15
status: active
description: "用 Docker Compose 重建、调试及重置 Core 和 Web，宿主机负责解封加密凭据及转发 Nginx 请求。"
categories: [docs, runbooks]
tags: [linux, docker, systemd, nginx, deployment]
related_docs: [Docs/14_reports/PuddingStudio-Linux-x64-部署条件与首启验证-2026-12-15.md]
related_files: [Tools/Maintenance/pudding-compose/compose.yaml, Tools/Maintenance/pudding-compose/build/Dockerfile, Tools/Maintenance/pudding-compose/maintenance/reset.sh, Tools/Maintenance/pudding-compose/maintenance/pudding-credentials.service, Source/PuddingAgent/PuddingAgent.csproj, Source/PuddingSecretReferences/SecretProtection.cs]
slug: runbooks-puddingstudio-linux-core-web
draft: false
---

# PuddingStudio Linux Core 与 Web 运维手册

Ubuntu x64 上的 Core 与 Web 共用一个 Docker 容器。管理员在宿主机以 root 进入 `/raid10/docker/pudding`，使用下列命令。日常调试可重建容器，工作区、密码和数据库会保留。早期基线见[首启报告](../14_reports/PuddingStudio-Linux-x64-部署条件与首启验证-2026-12-15.md)。

## 查看和重建

```sh
cd /raid10/docker/pudding
docker compose ps
docker compose logs --tail=100 -f core
docker compose exec core bash
```

日志跟踪用 Ctrl+C 退出。容器里的工作目录为 `/opt/puddingstudio/current`，账户为 UID/GID 995。用 `exit` 回到宿主机，再按需执行重启或重建。重建会短暂停服。

```sh
docker compose restart core
docker compose up -d --force-recreate --no-build --wait --wait-timeout 100 core
curl -fsS http://127.0.0.1:18080/health/ready -o /dev/null
```

## 数据与凭据

| 相对路径 | 用途 |
| --- | --- |
| [compose.yaml](../../Tools/Maintenance/pudding-compose/compose.yaml) | 项目名 `pudding`，服务名 `core`。只发布宿主 `127.0.0.1:18080` 到容器 8080，关闭局域网发现。Docker 按 `unless-stopped` 策略启动。 |
| [build/Dockerfile](../../Tools/Maintenance/pudding-compose/build/Dockerfile)、`build/release/` | 基础镜像按摘要固定。构建只读取 `build/`。Core 和 `wwwroot/admin` 一起进入只读镜像。 |
| `state/` | 可写挂载到 `/var/lib/puddingstudio`。业务数据根为 `state/data/`，含数据库、工作区、日志和应用密文。保留同级 `.aspnet/`。 |
| `secrets/pudding.key.cred` | 宿主绑定的加密凭据。[凭据单元](../../Tools/Maintenance/pudding-compose/maintenance/pudding-credentials.service)在 Docker 前解封，容器只读挂载 `/run/credentials/pudding-credentials.service`。明文密钥仅在运行时可用。 |
| `backups/pre-docker/` | 切换前停止原服务取得的冷备，保留原登录设置。 |
| `backups/initialized/` | 独立空白实例完成管理员初始化后的重置基线。无业务工作区内容、无模型供应商。 |
| [maintenance/reset.sh](../../Tools/Maintenance/pudding-compose/maintenance/reset.sh) | 仅在明确确认时执行数据重置。 |

宿主目录仅 root 可进入。镜像内使用独立非特权用户，写入掩码为 0077。密钥材料与数据应另做异地备份，并按主机的密钥保护方式验证解密恢复。仅复制密文到另一台设备无法解密。不要删除或重生成现有保护密钥，不要把密钥、令牌或登录密码写进 Compose、镜像或日志。

## 恢复到初始状态

**这会替换全部在用数据并恢复初始管理员密码。** 公网登录开放时应立即更换初始密码。普通的容器重建无需执行此操作。

```sh
cd /raid10/docker/pudding
bash maintenance/reset.sh --confirm
```

脚本先复制初始化快照，停掉 Core 后把当前 `state/` 原样保存在 `backups/reset-<时间>-<随机值>/previous/`，再切换数据、重建并等候健康检查。新容器启动失败时自动尝试还原。回到重置前状态时先核对脚本打印的备份路径，再执行下列命令。替换占位符并确保当前安装包版本兼容。

```sh
set -eu
cd /raid10/docker/pudding
previous='backups/reset-<时间>-<随机值>/previous'
test -s "$previous/data/secrets/keyvault.master"
saved=$(mktemp -d backups/before-restore-XXXXXXXX)
cp -a "$previous" "$saved/next"
docker compose down --timeout 45
mv -T state "$saved/current"
mv -T "$saved/next" state
docker compose up -d --no-build --wait --wait-timeout 100 core
```

## 更新镜像和启动依赖

1. 使用确认过的源码及子模块，在隔离目录对 Web 执行 `pnpm install --frozen-lockfile`、`pnpm run build`。用 .NET 10 对 [Core](../../Source/PuddingAgent/PuddingAgent.csproj) 执行 `dotnet publish`，指定 `-c Release -r linux-x64 --self-contained false`、隔离的 `--artifacts-path`、`-o` 和 `-p:PuddingAdminDistPath=<绝对 dist 目录>`。
2. 校验发布包 SHA-256，把完整产物解包到新的目录后切换到 `build/release/`。不要混入业务数据。核对 `wwwroot/admin/index.html`、`Tools/host-packages/` 和 `PuddingLinuxTools.dll`。Linux 保留宿主工具和 GNU grep，省略 Windows 专用插件进程。
3. 给 Compose 的 `image` 换用新标签。执行 `docker compose config --quiet`、`docker compose build core`。停服后做冷备，执行 `docker compose up -d --no-build --wait --wait-timeout 100 core`。程序回退时切回先前的镜像标签，数据按需要单独恢复。
4. 本机已安装 [pudding-credentials.service](../../Tools/Maintenance/pudding-compose/maintenance/pudding-credentials.service)。重新安装单元时确保服务账户的 UID/GID 和本机凭据匹配，把单元复制到 `/etc/systemd/system/`，执行 `systemctl daemon-reload`、`systemctl enable --now pudding-credentials.service`。如需重启凭据单元，先 `docker compose down`，再重建容器以重新挂载凭据。
5. 旧 `puddingstudio.service` 保持停用。紧急恢复旧部署前先停止 Compose，确认数据和账号基线，原服务使用迁移前的独立副本。禁止两个 Core 共享同一数据目录或争用同一端口。

## Nginx 和外部访问

原站点配置在 `/raid10/docker/nginx/conf.d/pudding.conf`。Nginx 通过 `puddingstudio-proxy.socket` 和 `puddingstudio-proxy.service` 把 Unix 套接字请求转到宿主回环地址。容器内路径是 `/etc/nginx/logs/pudding/core.sock`。若站点返回 502，先检查 Core 就绪、套接字和 Nginx worker 的数值 UID。不要把 Core 端口发布到所有网卡。

```sh
systemctl is-active pudding-credentials.service puddingstudio-proxy.socket puddingstudio-cert.timer
systemctl is-enabled pudding-credentials.service puddingstudio-proxy.socket puddingstudio-cert.timer
docker exec nginx nginx -t
SITE=pudding.morenote.top
curl -fsSL --resolve "$SITE:443:127.0.0.1" "https://$SITE/" -o /dev/null
curl -fsSL "https://$SITE/" -o /dev/null
```

源站证书通过 `puddingstudio-cert.timer` 同步宿主 ACME 续签结果，CDN 边缘证书需独立维护。若直连源站成功而公网证书验证失败，请先处理 CDN，不要跳过 TLS 验证提交凭据。回源保留站点 Host、SNI、Authorization、查询参数和流式响应，禁用登录、API 与 HTML 缓存。匿名访问工作区应返回 401，已初始化实例的引导状态应返回 403。登录后检查默认工作区、模型设置和工具目录。
