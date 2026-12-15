---
title: PuddingStudio Linux Core 与 Web 运维手册
author: hyfree
date: 2026-12-15
last_reviewed: 2026-12-15
status: active
description: "使用 systemd 管理只监听回环地址的 Core，容器内 Nginx 通过本机 Unix 套接字转发 HTTPS。"
categories: [docs, runbooks]
tags: [linux, systemd, nginx, deployment]
related_docs: [Docs/14_reports/PuddingStudio-Linux-x64-部署条件与首启验证-2026-12-15.md]
related_files: [Source/PuddingAgent/PuddingAgent.csproj, Source/PuddingHost/Build/PuddingHostContent.props, Source/PuddingSecretReferences/SecretProtection.cs, Source/Pudding.ToolPlugins.Windows/WindowsPluginWorkerFactory.cs, Source/PuddingLinuxTools/LinuxGrep.cs]
slug: runbooks-puddingstudio-linux-core-web
draft: false
---

# PuddingStudio Linux Core 与 Web 运维手册

适用于 Ubuntu x64 独立服务。Core 自带 `wwwroot/admin`，Web 从同一域名的 `/admin/` 加载。无需安装 Desktop、Guardian 或前端开发服务器。早期验证见[首启报告](../14_reports/PuddingStudio-Linux-x64-部署条件与首启验证-2026-12-15.md)。

## 运行位置

| 对象 | 路径及职责 |
| --- | --- |
| Core | `puddingstudio.service`，以无登录权限的 `puddingstudio` 用户运行。版本目录为 `/opt/puddingstudio/releases/<id>`，入口为 `/opt/puddingstudio/current/PuddingAgent.dll`。 |
| 业务数据 | `--data-root /var/lib/puddingstudio/data`，仅服务账户读写。不要在安装目录链接数据。 |
| 凭据 | `LoadCredentialEncrypted=pudding.key:/etc/puddingstudio/pudding.key.cred`。系统解封后通过凭据目录提供 32 字节密钥，[保护器](../../Source/PuddingSecretReferences/SecretProtection.cs)按用途派生启动缓存和 KeyVault 的加密密钥。 |
| 本机访问 | `ASPNETCORE_URLS=http://127.0.0.1:18080`，`P2P__DiscoveryEnabled=false`。本机维护使用 `/health/ready`。 |
| 容器转发 | `puddingstudio-proxy.socket` 在 `/raid10/docker/nginx/logs/pudding/core.sock` 创建专用套接字，`puddingstudio-proxy.service` 转发到回环地址。容器内对应路径为 `/etc/nginx/logs/pudding/core.sock`。 |
| 站点 | `/raid10/docker/nginx/conf.d/pudding.conf`，HTTP 跳到 HTTPS。站点入口跳转到 `/admin/`。登录限流，业务 API 先校验身份，禁止公开初始化写操作、健康探测与管理重载。 |
| TLS | `puddingstudio-cert.timer` 每日执行 `/usr/local/sbin/puddingstudio-sync-cert`。脚本检查宿主 ACME 续签结果、域名及密钥配对，变化时切换专用证书目录，检查 Nginx 再重载。 |

首次安装前生成独立服务凭据，先从本机完成管理员初始化，再启用公网反代。已初始化实例严禁重生成保护密钥。备份应覆盖业务数据、加密凭据以及与宿主绑定的解密材料，分开保管并验证恢复。仅复制数据目录无法在另一台设备上解密既有秘密。不要把密钥或令牌写进环境变量、命令行、诊断记录或仓库。

## 发布与切换

1. 使用确定的源码版本及子模块，在隔离目录进入 `Source/PuddingPlatformAdmin`，按顺序运行 `pnpm install --frozen-lockfile`、`pnpm run build`，记录前端版本和哈希。
2. 对[Core 项目](../../Source/PuddingAgent/PuddingAgent.csproj)使用 .NET 10 执行 `dotnet publish`，指定 `-c Release -r linux-x64 --self-contained false`、隔离的 `--artifacts-path`、`-o` 和 `-p:PuddingAdminDistPath=<绝对 dist 目录>`。核对 `wwwroot/admin/index.html`、`Tools/host-packages` 和 `PuddingLinuxTools.dll`。
3. 在目标机确认 ASP.NET Core 10 运行时和 GNU grep 可用。校验包 SHA-256，以 root 解包到新的只读版本目录。切换前保存当前版本路径，按应用一致性要求备份数据。先停止本服务，再用同文件系统临时符号链接配合 `mv -T` 原子替换 `current`，启动服务。禁止同时运行两个指向同一数据目录的 Core。
4. 依次核对就绪、TLS、登录、默认工作区和工具目录。若失败，停止服务并把 `current` 切回已验收的兼容版本。程序回退不会自动恢复数据库或凭据。首次安装没有可回退版本时保持停服并检查日志。站点配置回退单独执行，先核对原配置的证书和上游，检查通过后再重载。

## 验证与定位

在宿主执行以下命令，将 `SITE` 设为该站点域名。源站与 CDN 需要分别验证。

```sh
systemctl is-active puddingstudio.service puddingstudio-proxy.socket puddingstudio-cert.timer
systemctl is-enabled puddingstudio.service puddingstudio-proxy.socket puddingstudio-cert.timer
curl -fsS http://127.0.0.1:18080/health/ready -o /dev/null
ss -ltunp | grep -F "pid=$(systemctl show -p MainPID --value puddingstudio.service),"
docker exec nginx nginx -t
curl -fsSL --resolve "$SITE:443:127.0.0.1" "https://$SITE/" -o /dev/null
curl -fsSL "https://$SITE/" -o /dev/null
```

- 若服务未就绪，检查 `journalctl -u puddingstudio.service`、凭据权限、数据目录所有者和共享运行时。不要删除租约文件或重新初始化。
- 若就绪但站点返回 502，检查容器挂载和 Nginx worker 的数值 UID 是否与套接字所有者匹配。更换镜像后复查。不要为排错把 Core 开到所有网卡。
- 若直连源站正常而公网 TLS 失败，先检查 CDN 边缘证书及其续期。源站证书同步不会修改 CDN。回源保留站点 Host、SNI、Authorization、查询参数和流式响应，禁用登录、API 与 HTML 缓存。使用有效证书复测，未通过前不要向公网入口提交登录信息。
- 匿名访问工作区应返回 401，已初始化实例的引导状态返回 403。登录后再检查工作区和模型设置。模型服务商需另行配置。
- [GNU grep](../../Source/PuddingLinuxTools/LinuxGrep.cs)用于字面搜索预筛选。正则等场景仍用托管扫描。[可执行插件主管](../../Source/Pudding.ToolPlugins.Windows/WindowsPluginWorkerFactory.cs)依赖 Windows，Linux 发布不打包 Worker。宿主工具声明仍可加载。
