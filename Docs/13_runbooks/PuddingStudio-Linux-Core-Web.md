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

## 在两个实例之间复制服务商和主智能体设置

[迁移工具](../../Tools/Maintenance/PuddingConfigTransfer/code_map.md)只处理资源池、语音、主智能体的模型绑定、推理强度、检索方式、轮次、超时和调用预算。保留目标的主会话、身份、提示词、工作区、权限、管理员和登录密钥。导入时会关闭模拟模型开关，替换源端提供的同名配置项。目标端已有的其他服务商会保留，示例 `fake` 会移除。只应接受来自可信实例的包。预览时核对服务商、目标智能体和可用的模型，再执行导入。

### 导出

在有 Windows 源实例的机器上，用能启动该 Core 的 Windows 用户执行。例子从仓库根目录运行，先用 `Get-ChildItem D:\data\agents` 确认实例目录。选择含 `manifest.json` 和 `config/llm.json` 的实际实例。示例文件名不可覆盖已有文件。

```powershell
$dir = Join-Path $PWD '.work/config-transfer/run-01'
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$project = 'Tools/Maintenance/PuddingConfigTransfer/PuddingConfigTransfer.csproj'
dotnet build $project -c Release --artifacts-path "$dir/art" > "$dir/build.log" 2>&1
$cli = "$dir/art/bin/PuddingConfigTransfer/release/PuddingConfigTransfer.dll"
dotnet $cli export D:\data '<实例目录名>' "$dir/settings.pcfg" --include-keys
```

省略 `--include-keys` 可仅迁移参数。参数包不会自动启用源端密钥，目标同名且端点相同的条目保留原密钥。带密钥导出只支持命名的保管箱引用。终端提示时输入独立、高熵的传输口令，至少 16 个字符。包使用 PBKDF2-SHA256 和 AES-GCM 加密。不要将口令放入命令行、环境变量或仓库。只通过已验证的安全渠道传输包，口令分开传递。临时包和口令使用后清理。

### 导入 Docker 实例

宿主需已部署 Linux x64 版工具到 `maintenance/config-transfer/`。更新工具时用同一工程执行 `dotnet publish -c Release -r linux-x64 --self-contained false`，指定隔离的 `--artifacts-path` 和 `-o`。完整发布目录由 root 管理，容器 UID 995 只需读取权限。将加密包放进 `maintenance/packages/`，目录 0700，文件 0600，所有者为 root。

[迁移脚本](../../Tools/Maintenance/pudding-compose/maintenance/transfer.sh)在不联网的临时容器中运行。默认工作区只有一个智能体时自动选择。否则在运行前用 `export PUDDING_AGENT_DIR='<目标实例目录名>'` 明确指定。示例针对有两个智谱条目的配置，按现场需要选择选项，三个命令使用相同选项。

```bash
cd /raid10/docker/pudding
options=(--embedding bigmodel-embeddings/embedding-3 2048 --disable lmstudio-local --reuse-key bigmodel-embeddings bigmodel --replace-voice)
bash maintenance/transfer.sh preview settings.pcfg "${options[@]}"
bash maintenance/transfer.sh import settings.pcfg "${options[@]}"
bash maintenance/transfer.sh verify settings.pcfg "${options[@]}"
```

- `preview` 只读，列出新增、同名和移除的服务商、主模型、向量模型和密钥数量。它不会联系供应商验证余额或可用性。
- `import` 先预览，再短暂停止 Core 并把当前数据复制到 `backups/transfer-*/previous/`，取得数据目录租约后写入。Linux KeyVault 使用目标主密钥重新加密。遇到已有同名不同值的密钥时拒绝覆盖。启动失败时尝试恢复冷备，人工恢复步骤与下文相同。
- `verify` 复核配置及目标保管箱解密结果。反向导出可用 `bash maintenance/transfer.sh export new.pcfg --include-keys`。裸机使用同名子命令并指定数据目录、智能体目录名和文件名，裸机导入前需自行停服和备份。
- `--embedding` 同时更新全局和智能体向量路由。切换模型或维度后，已有索引要按新模型重建。使用外部向量服务会将待向量化的文本发给它。
- `--disable` 禁用一个本地服务商。`--reuse-key FOR FROM` 只允许两个 HTTPS 同源条目共用来源密钥，需带密钥导出。`--replace-voice` 会移除目标独有的语音条目，可用于清理依赖未设置环境变量的示例。

### 密钥读取边界

服务商文件只保存 `{{vault:名称}}` 引用，KeyVault 数据库保存密文。Nginx 应拒绝公网请求 `/api/keyvault/inject` 和读取 `/api/keyvault/secrets/{id}` 明文，保留经过认证的凭据列表及更新操作。换机时在原有反代配置的 HTTPS server 内、普通 API 路由之前加入以下规则，然后检查配置并重新加载。

```nginx
location ~* ^/api/keyvault/inject/?$ { return 403; }
location ~* ^/api/keyvault/secrets/[^/]+/?$ {
    if ($request_method !~ ^(PUT|DELETE)$) { return 403; }
    auth_request /_pudding_auth;
    proxy_pass http://puddingstudio_core;
}
```

这些规则只保护经过该反代的直接读取路径。控制宿主或容器的人仍可能接触运行时凭据。管理员可以使用额度和更改路由。公网开放时请更换默认密码并限制高权限操作。重置快照不包含后续迁入的服务商，重置后需要重新导入。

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
