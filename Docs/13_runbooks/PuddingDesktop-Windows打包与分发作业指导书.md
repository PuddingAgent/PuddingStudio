---
title: PuddingDesktop Windows 打包与分发作业指导书
author: hyfree
date: 2026-12-16
last_reviewed: 2026-12-30
status: active
description: "指导发布人员从干净提交构建 Windows x64 桌面候选包，验收首启、身份、模型和升级，按证据决定分发或回退。"
categories: [docs, runbooks]
tags: [desktop, windows, packaging, distribution, onboarding, guardian]
related_docs: [Docs/12_features/ADR-Desktop-Shell-WebUI-Separate-Core-2026-09-29.md, Docs/13_runbooks/Desktop-Guardian.md, Docs/13_runbooks/KeyVault-配置凭据迁移.md, Docs/13_runbooks/浏览器Bridge配套构建与部署-2026-10-18.md, Docs/13_runbooks/Core启动慢-实测归因-2026-10-30.md, Docs/13_runbooks/PuddingStudio-Linux-Core-Web.md, Docs/10_conventions/组件化交付规程.md]
related_files: [Source/PuddingDesktop/PuddingDesktop.csproj, Source/PuddingDesktop/Hosting/DesktopApplicationCoordinator.cs, Source/PuddingDesktop.Guardian/GuardianBuilder.cs, Source/PuddingDesktop.Guardian/GuardianContracts.cs, Source/PuddingDesktop.Guardian/GuardianStore.cs, Source/PuddingHost/Build/PuddingHostContent.props, Source/PuddingHost/Hosting/PuddingHostOptionsFactory.cs, Source/PuddingCore/Configuration/PuddingFileConfigLoader.cs, Source/PuddingPlatform.Api/Controllers/Api/BootstrapApiController.cs, Source/PuddingPlatformAdmin/src/pages/bootstrap/index.tsx, TestScripts/test-pudding-desktop-launcher.ps1, TestScripts/test-pudding-guardian.ps1]
slug: runbooks-puddingdesktop-windows-packaging-distribution
draft: false
---

# PuddingDesktop Windows 打包与分发作业指导书

**当前可做 Windows x64 内部候选包。普通用户版须先通过第 3 节的首启门槛。** 仅执行 Release 发布、放入 `portable.flag` 或移除测试配置，都无法交付“一键启动、一步配置”。

| 谁来做 | 按顺序执行 | 交给下一步的材料 |
|---|---|---|
| 构建人员 | [确定渠道](#1-确定渠道) → [构建候选包](#2-构建候选包) | 干净提交、测试结果、从未启动的发布目录 |
| 产品与开发 | [核对普通用户版准入条件](#3-普通用户版准入条件) | 发行配置、首启和登录策略、可用的模型清单 |
| 发布人员 | [审包与封装](#4-审包与封装) → [交给独立环境验收](#5-独立环境验收) | 签名结果、文件清单、压缩包摘要、验收记录 |
| 发布负责人 | [放行、升级或撤回](#6-放行升级与撤回) | 发行说明、准确的下载版本、可回退的完整旧包 |

## 1 确定渠道

保留 [WinUI 3 Shell、WebView2 和独立 Core](../12_features/ADR-Desktop-Shell-WebUI-Separate-Core-2026-09-29.md)。所有桌面渠道都从 `PuddingDesktop.exe` 进入。Shell 管窗口、托盘、启动与故障修复，Core 提供业务、身份、存储和模型，Web 负责引导与聊天。Guardian 接管时，稳定进程树为 `Guardian → Desktop → Core`。Desktop 始终是 Core 的直接父进程。

| 渠道 | 适用范围 | 数据与更新策略 |
|---|---|---|
| 内部候选包，现有工程 | 架构联调、离线审包、隔离实验室验证 | 显式隔离 DesktopHome 与 DataRoot，保留 Guardian。允许现行多步引导，任何测试配置都须注明。禁止作为用户版分发 |
| 便携 ZIP，首个用户版目标 | 小范围邀请内测，普通 Windows 账户解压即用 | 同一台机器、同一用户下可换目录。程序与可写数据分开，先支持整包替换 |
| 安装版，后续目标 | 公开发行、快捷方式、安装维护 | 默认按用户安装，程序与数据分离。选定一个更新执行方，验证静默升级、失败恢复和卸载保留数据 |
| 独立 Web，按需另立渠道 | 有明确浏览器或多人部署需求时 | 独立包、独立认证和远程访问审查。保留管理员初始化。服务端现有参考见 [Linux Core 与 Web](PuddingStudio-Linux-Core-Web.md) |

**建议保留 Guardian 的默认监督能力，在用户版隐藏编译和运维操作。** 无源码也能使用预构建包和健康监督。普通用户版应只接受已验证的预构建更新，在服务端限制源码构建、任意目录装载及开发调试，控制端点继续认证且仅限本机。若将来决定默认关闭，须先明确崩溃恢复与升级回退由谁接管，通过验收再同步修改默认配置和打包目标。禁止单独删掉 `guardian/` 或关闭它依赖的 Desktop 控制端点。

## 2 构建候选包

以下命令供独立 Windows x64 构建机或干净检出使用。在仓库根用同一个 PowerShell 7.4+ 会话依次执行。涉及**正在运行的产品**时走 [Guardian 手册](Desktop-Guardian.md) 的 `bootstrap_reboot`，不在安装目录执行以下命令。源码调试用的 `dev-up.py` 不参与发布。

### 2.1 锁定输入

准备 Git、.NET 10 SDK、Windows 构建工具、符合 [package.json](../../Source/PuddingPlatformAdmin/package.json) 的 Node.js 和仓库锁文件对应的 pnpm。记录构建机镜像、工具版本、渠道和完整提交。产品版本由发行记录指定，前端版本取自 `package.json`。仅打包不改前端版本。任何步骤报错即停，修复后用新批次重跑。

```powershell
#requires -Version 7.4
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repo = (Resolve-Path -LiteralPath '.').Path
$shell = 'Source/PuddingDesktop/PuddingDesktop.csproj'
if (!(Test-Path -LiteralPath $shell)) { throw '请在仓库根目录执行' }
if (git status --porcelain) { throw '请使用干净检出，保留其他人的改动' }
$sha = (git rev-parse HEAD).Trim()
$batch = "$(Get-Date -Format yyyyMMdd-HHmmss)-$($sha.Substring(0,12))"
$run = Join-Path $repo ".work/windows-release/$batch"
if (Test-Path -LiteralPath $run) { throw '批次已存在' }
New-Item -ItemType Directory -Path $run | Out-Null
$ui = Join-Path $run 'admin'
$pkg = Join-Path $run 'publish'
$art = Join-Path $run 'artifacts'
$sha > "$run/revision.txt"
dotnet --info > "$run/dotnet-info.txt" 2>&1
node --version > "$run/node.txt" 2>&1
pnpm.cmd --version > "$run/pnpm.txt" 2>&1
```

### 2.2 先构建 Web

[前端配置](../../Source/PuddingPlatformAdmin/config/config.ts) 支持独立输出目录。把同一路径传给 [Core 内容装配](../../Source/PuddingHost/Build/PuddingHostContent.props)，防止误用开发机的旧 `dist`。只通过 pnpm 安装、测试和构建。

```powershell
$previousOutput = $env:PUDDING_ADMIN_OUTPUT_PATH
Push-Location -LiteralPath 'Source/PuddingPlatformAdmin'
try {
    pnpm.cmd install --frozen-lockfile > "$run/pnpm-install.log" 2>&1
    pnpm.cmd run test --ci --runInBand > "$run/web-test.log" 2>&1
    $env:PUDDING_ADMIN_OUTPUT_PATH = $ui
    pnpm.cmd run build > "$run/web-build.log" 2>&1
} finally {
    $env:PUDDING_ADMIN_OUTPUT_PATH = $previousOutput
    Pop-Location
}
if (!(Test-Path -LiteralPath "$ui/index.html" -PathType Leaf)) { throw '前端入口缺失' }
```

### 2.3 串行测试并发布

[Desktop 工程](../../Source/PuddingDesktop/PuddingDesktop.csproj) 已启用 `WindowsAppSDKSelfContained`，并会将 `SelfContained` 传给 Core、ExitObserver、Guardian。仍须显式要求 [.NET 自包含发布](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/self-contained-deploy/deploy-self-contained-apps)。[Guardian 的源码构建](../../Source/PuddingDesktop.Guardian/GuardianBuilder.cs) 指定了 `--self-contained false` 并跳过 Guardian 自身，不能拿它的候选目录直接制作首装包。

```powershell
$tests = @(
    'Tests/PuddingDesktop.Tests/PuddingDesktop.Tests.csproj'
    'Source/PuddingDesktop.GuardianTests/PuddingDesktop.GuardianTests.csproj'
    'Tests/PuddingHost.Tests/PuddingHost.Tests.csproj'
    'Source/PuddingWebApiTests/PuddingWebApiTests.csproj'
)
foreach ($project in $tests) {
    $name = [IO.Path]::GetFileNameWithoutExtension($project)
    $opts = @('-c','Release','--artifacts-path',"$art/tests","-p:PuddingAdminDistPath=$ui")
    dotnet build $project @opts > "$run/$name-build.log" 2>&1
    dotnet test $project @opts --no-build --no-restore --results-directory "$run/trx" `
        --logger "trx;LogFileName=$name.trx" > "$run/$name-test.log" 2>&1
    if (!(Test-Path -LiteralPath "$run/trx/$name.trx")) { throw "缺少测试结果 $name" }
}
$publishOptions = @('--artifacts-path',"$art/release",'-r','win-x64',
    '-p:Configuration=Release','-p:SelfContained=true','-p:PublishReadyToRun=false',
    "-p:PuddingAdminDistPath=$ui")
dotnet restore $shell @publishOptions > "$run/restore.log" 2>&1
dotnet publish $shell @publishOptions --no-restore -o $pkg > "$run/publish.log" 2>&1
if ((git status --porcelain) -or (git rev-parse HEAD) -ne $sha) { throw '源码已变化' }
```

核对各套件实际执行数、失败、跳过与重试。零用例、缺报告或未解释的失败均停发。按改动追加组件与端到端用例，尤其注意 `PuddingDesktop.Tests` 引用了归档启动器工程，必须另测真实 WinUI 产物。不要启用跳过 Core、前端校验或 Guardian 的构建参数。保存依赖解析清单与日志，产物从 `$pkg` 取得。

首轮关闭 ReadyToRun，保持默认多文件发布，不做裁剪。用同一提交、同一机器镜像和全新批次仅切换 `PublishReadyToRun=true` 对照，记录 ZIP 大小、解压占用、首启与复启耗时后决定。微软的 [ReadyToRun 说明](https://learn.microsoft.com/en-us/dotnet/core/deploying/ready-to-run) 指出预编译会增大程序集，启动收益需测量。

## 3 普通用户版准入条件

本节是**待实现、待实测**的产品要求。内部候选包可以用于复现现状。首次对外邀请前，以下四项都要用最终下载包验证。

### 3.1 在选定单实例之前确定数据位置

现有 [App](../../Source/PuddingDesktop/App.xaml.cs) 用 DesktopHome 构造单实例标识。[路径提供器](../../Source/PuddingDesktop.WpfArchive/Configuration/DesktopBootstrapPathProvider.cs) 默认使用 `%LOCALAPPDATA%\Pudding`，支持测试覆盖 `PUDDING_DESKTOP_HOME`。当前 [启动协调器](../../Source/PuddingDesktop/Hosting/DesktopApplicationCoordinator.cs) 遇到空 DataRoot 会进入 `NeedsDataRoot`，设置页建议 `D:\data`。配置可用时已有令牌生成、Guardian 交接和 Core 自动启动逻辑。

[GuardianSettings.Validate](../../Source/PuddingDesktop.Guardian/GuardianContracts.cs) 明确拒绝程序目录、DataRoot 与 Guardian 状态目录相互包含。直接在 EXE 旁边建 `data/` 会导致 Guardian 校验失败。建议将**解压根目录和程序目录分开**，保留现有隔离校验。

```text
Pudding/                       解压根目录，可整体移动
  README.txt                   说明双击 app/PuddingDesktop.exe
  portable.flag                仅便携渠道提供
  app/                         原样放入完整发布目录，更新只针对这一层
    PuddingDesktop.exe         WinUI 入口与相邻运行依赖
    core/   observer/   guardian/
  state/                       首次运行创建，含 desktop.json 和 guardian/ 状态
  data/                        首次运行创建，含配置、工作区和数据库
```

1. **先确定模式和 DesktopHome。** 安装版沿用原 DesktopHome。便携版按 EXE 所在的 `app/` 定位上一级解压根，检查 `portable.flag`，使用本包独立的 `state/`，不读取安装版的 `desktop.json`。在获取单实例锁前完成判断。标记只选目录策略，不能授予身份、关闭认证或启用开发能力。
2. **再选择 DataRoot。** 隔离测试显式设置优先。正常使用优先读取该 DesktopHome 已保存的选择。全新便携版相对于解压根解析 `data/`，全新安装版建议 `%LOCALAPPDATA%\PuddingAgent\data`。只把用户显式改选的外部目录记为自定义路径。目录失联、权限不足、空间不够或配置损坏时保留原值，提供“重试”“选择目录”“查看诊断”。不得悄悄创建另一个空库。
3. **检查更新边界。** [GuardianStore](../../Source/PuddingDesktop.Guardian/GuardianStore.cs) 从受管 EXE 目录枚举程序文件。确认快照、替换、删除和恢复均不触及 `data/` 与 `state/` 中的用户内容。分别放入有已知摘要的测试文件，升级与回退后逐个核对。ZIP 内不得预装这两个运行目录。
4. **处理搬迁与冲突。** 同包重复双击激活已有窗口。不同包指向同一数据目录时，尊重 `.pudding-host.lock`，引导退出另一实例，禁止删锁。先完全退出再换目录，复核工作区绝对路径、Core 实际路径、浏览器配置和会话。移动数据与切换到空目录要分别确认。修改目录后重新启动 Desktop。
5. **明确便携边界。** [凭据保护实现](../../Source/PuddingSecretReferences/SecretProtection.cs) 在 Windows 使用当前用户的 [DPAPI](https://learn.microsoft.com/en-us/windows/win32/api/dpapi/nf-dpapi-cryptprotectdata)。只承诺通过实测的同机同用户搬迁。换电脑或换账户需要专门的导出、导入和重新授权。解密失败时保留原件，提示返回原设备或恢复备份。禁止静默生成替代密钥或打包已使用的目录转送他人。

### 3.2 先限制监听，再启用桌面免登录

**当前阻断点**　[启动器](../../Source/PuddingDesktop.WpfArchive/Core/CoreProcessSupervisor.cs) 和 [DesktopChild 参数校验](../../Source/PuddingHost/Hosting/PuddingHostOptionsFactory.cs) 使用固定 IPv4 通配监听，默认 `0.0.0.0:8080`。[宿主](../../Source/PuddingHost/Hosting/PuddingApplicationHost.cs) 会把监听地址转换为回环控制地址。看到 READY 里的 `127.0.0.1` 仍需核对实际监听。当前 [初始化控制器](../../Source/PuddingPlatform.Api/Controllers/Api/BootstrapApiController.cs) 允许匿名进入，靠初始化标志和已有管理员等条件限制写入。现有版本只在隔离网络的实验环境验证首次启动。

**建议的登录流程**

1. 普通桌面版默认仅限本机。让 Core 直接绑定 `127.0.0.1:0`，从 [Kestrel 实际绑定结果](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/kestrel/endpoints?view=aspnetcore-10.0) 获取端口。同步改协调器校验、启动参数、[能力通道重绑](../../Source/PuddingHost/Hosting/DesktopCapabilityChannelWiring.cs)、就绪解析及[现有固定端口测试](../../Tests/PuddingHost.Tests/Hosting/PuddingHostOptionsFactoryTests.cs)。现在直接把配置端口改成 0 会失败。Desktop 控制端点和 Guardian 的默认端口分别为 8199、8200，需要独立处理占用与身份冲突。
2. Shell 显示“正在准备工作区”。核对 `PUDDING_DESKTOP_READY` 的协议、子进程 PID 和实际回环地址，再检查 `/health/ready`。只允许配套、可信的 Core 接收控制请求。工作台尚未加载完时继续显示进度，失败可重试、修复设置或导出脱敏诊断。
3. **Core 在接受首个业务请求前确定身份模式。** 只有全新、可信桌面启动才可创建本机单人账户，禁用该账户的密码登录。创建默认工作区和助手须可重复执行。桌面模式拒绝匿名的 `/api/bootstrap/admin` 和 `/api/bootstrap/complete` 写入。已有管理员、多用户库或状态不一致时走原登录或恢复流程，不自动认领管理员。Console 与 Web 继续使用账号流程。
4. Shell 经已有认证控制通道申请独立、短时、单次有效的登录票据。建议有效期 30 秒，绑定本次 Core、桌面会话和用途。只向校验过完整来源的工作台主文档交付，通过同源 POST 原子兑换短期业务会话。票据过期、重复、跨进程或跨来源均拒绝。控制令牌仅在受信进程间使用。票据和密钥不得出现在 URL、命令行、环境变量、页面存储、日志或诊断包。
5. [前端启动逻辑](../../Source/PuddingPlatformAdmin/src/app.tsx) 目前先读 `localStorage` 里的 `pudding_token`。桌面路径应在登录重定向前完成兑换，业务凭据只驻留内存，刷新后重新申请，退出或重启即撤销。按 [WebView2 安全指引](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/security) 限制导航和消息来源，工作台与 Agent 浏览器隔离配置。服务端收紧 Host、Origin、CORS 和跨站写入校验。不能以本机 IP、请求头标记或端口作为用户身份，[Cookie 也不按端口隔离](https://www.rfc-editor.org/rfc/rfc6265#section-8.5)。
6. 局域网访问默认关闭。后续开放前单独设置访问凭据、加密传输和明确的监听范围。远程会话不能兑换桌面票据，也不能触达本机控制端点。

### 3.3 将账户就绪与模型可用分开

| 现状与风险 | 发行版要求 |
|---|---|
| [引导页](../../Source/PuddingPlatformAdmin/src/pages/bootstrap/index.tsx) 仍有管理员、模型、空间、确认四步，含开发密码提示。模型可跳过，完成后进入 `/admin/` | 已通过桌面身份验证时只显示模型选择。隐藏开发提示与预填密码。账号和空间初始化成功后关闭首次建号入口，模型配置可稍后独立完成 |
| [默认模型文件](../../Source/PuddingHost/default-data/config/llm.providers.json) 预置 `fake`、`fake-chat` 和关联配置。[配置校验](../../Source/PuddingCore/Configuration/PuddingFileConfigLoader.cs) 拒绝空服务商，[宿主装配](../../Source/PuddingHost/Extensions/PuddingServiceCollectionExtensions.Runtime.cs) 遇校验失败会中断启动 | 为全新未配置状态提供明确表示，启动和设置页均可用。缺失、损坏或引用悬空的旧配置单独报错。先用空配置启动测试证明可用，再去除测试种子、默认指向和相关角色引用 |
| [默认系统模板](../../Source/PuddingHost/default-data/config/system.json) 带开发选项，另有[匿名测试模型控制器](../../Source/PuddingStudio.Api/Controllers/FakeLlmController.cs) | 发布构建排除或禁用测试路由、开发调试和测试入口。确认测试接口无业务响应、UI 无测试模型、后台无测试调用。只改 `enableFakeLlm` 不足以证明路由已关闭 |
| [Shell 配置服务](../../Source/PuddingDesktop.WpfArchive/Configuration/SystemConfigurationService.cs) 可能先创建 `system.json`，[Core 初始化](../../Source/PuddingHost/Hosting/PuddingDataRootBootstrapper.cs) 仅补缺失文件 | 发布默认值在第一次读配置时即生效。分别检查包内模板、全新目录落盘值和运行时有效值。升级保留用户配置，识别旧测试路由并提示改选，禁止用新模板覆盖用户密钥 |
| 初始化跨数据库、文件和 [Bootstrap 状态](../../Source/PuddingPlatform/Services/BootstrapStateService.cs)，数据库提交与标记写入分开 | 在每一步中断后重启，验证只存在一个本机账户、一份默认空间和一个初始助手。发现部分成功时续办或提供恢复入口，禁止靠清库、删标志或重复注册修复 |

建议默认生成“默认工作区”和“布丁助手”。记录用户是否已跳过引导。未配置时可浏览和管理本地内容，聊天保留草稿，发送动作提供“连接模型”。暂停依赖模型的记忆整理、后台任务和重试，避免隐性调用。补填成功后恢复功能，由用户决定是否发送草稿。

### 3.4 一屏完成首次连接

```text
连接一个模型，开始和布丁聊天
[DeepSeek] [OpenAI] [Anthropic] [硅基流动] [OpenRouter] [本地 Ollama] [自定义]
API Key   [粘贴密钥                         ]     [如何获取]
本次测试将向所选服务发送一条短消息，可能产生少量费用。
[测试并开始使用]     暂不配置，先看看
数据保存在 <当前目录>    [修改]                    [高级设置]
```

- 卡片是候选清单。每张上线前由维护人核对服务商官方文档和实测账号，登记地址、协议、推荐模型、上下文上限、工具支持和复核日期。仅展示已验证项。云端默认只填 Key，Ollama 先查本机服务和已安装模型，无模型时给出安装指引与“重新检测”。自定义才展开地址、模型和协议。
- 由 Core 使用实际对话适配器做一次低成本、可取消、有超时的最小生成。模型列表只辅助选型。测试只发固定短句，禁带历史、工作区资料或工具。显示目标服务，切换供应商时清空输入，不向其他主机转发密钥。失败保留非敏感选项，分别给出“重新填写密钥”“换模型”“稍后重试”“检查本地服务”。失败不得覆盖上次可用配置。
- 成功后经[凭据存储](KeyVault-配置凭据迁移.md)保存引用，配置文件不落明文。按模型绑定 `openai`、`responses` 或 `anthropic`，聊天和记忆总结可引用同一模型，向量模型独立判断。通过[模型配置服务](../../Source/PuddingPlatform/Services/LlmProviderFileService.cs)保存后，复核默认助手实际选用的服务商和模型，重启再测一次。
- 进入 `/admin/chat`，给出“帮我列今天的计划”“把一段文字整理成要点”等示例，点击先填入输入框。已跳过时顶部保留“连接模型”。常用设置集中放模型、外观、托盘、数据目录和工具审批，专业管理页收进“高级设置”。建议默认标准档，保守档增加确认，宽松档仅减少已授权低风险操作的重复确认，三档均保留权限边界。

## 4 审包与封装

### 4.1 检查未启动的目录

以 `$pkg` 为唯一输入。以下是关键路径检查，后续仍要按完整文件清单核对。最终用户只需认识 `PuddingDesktop.exe`。保留 WinUI 所需的相邻 DLL、区域资源、PRI 和 XBF，禁止为了目录美观手搬依赖。安装版通过快捷方式提供单一入口。

```powershell
$required = @(
    'PuddingDesktop.exe', 'PuddingDesktop.dll', 'PuddingDesktop.pri', 'Assets/Pudding.ico',
    'core/PuddingAgent.exe', 'core/PuddingAgent.dll', 'core/PuddingHost.dll',
    'core/wwwroot/admin/index.html', 'core/default-data/config/system.json',
    'core/tools/plugin-worker/Pudding.ToolPlugins.Worker.exe',
    'observer/PuddingDesktop.ExitObserver.exe', 'guardian/PuddingDesktop.Guardian.exe'
)
foreach ($item in $required) {
    $file = Join-Path $pkg $item
    if (!(Test-Path -LiteralPath $file -PathType Leaf) -or !(Get-Item -LiteralPath $file).Length) {
        throw "缺失或空文件 $item"
    }
}
foreach ($item in @('PuddingHost.dll','desktop.json','guardian.json','data','state','core/data','.git','dev-up.py')) {
    if (Test-Path -LiteralPath (Join-Path $pkg $item)) { throw "混入非发布内容 $item" }
}
function Get-PuddingReleaseInventory([string]$Root) {
    Get-ChildItem -LiteralPath $Root -Recurse -Force | ForEach-Object {
        if ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw '包内存在重解析点' }
        if (!$_.PSIsContainer) {
            $rel = [IO.Path]::GetRelativePath($Root, $_.FullName).Replace('\','/')
            $hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
            "$hash  $rel"
        }
    } | Sort-Object
}
if (Compare-Object @(Get-PuddingReleaseInventory $ui) `
        @(Get-PuddingReleaseInventory "$pkg/core/wwwroot/admin") -CaseSensitive) {
    throw '打入 Core 的前端文件与本批次构建不一致'
}
```

**人工复核**（内部候选也必须做）

- 对照上个可信包逐项解释新增、移除和变化的可执行文件、脚本、原生库与默认配置。首版从工程发布清单建立基线。核对每个进程的运行时依赖和架构，尤其是从构建目录复制的插件 Worker。记录 SDK、依赖版本、第三方许可与软件物料清单，归档调试符号，审查源码映射、示例和基准数据是否确需随包。
- 对最终目录做凭据与恶意软件扫描。检查所有默认配置、语音与连接器模板、静态 JS、示例、脚本和压缩资源。禁止真实密钥、通用密码、证书私钥、数据库及旁文件、缓存、浏览器资料、运行日志、机器绝对路径和个人配置进入分发包。扫描报告只保留规则和相对路径。保留必要的 `default-data/`、`wwwroot/data/` 等产品资源，按用途审查，禁止按目录名批量删除。
- 对用户版再检查第 3 节。便携版先验证标记识别和目录隔离已实现，再按 3.1 的布局装配。加入简短的 `README.txt`，写清完整解压、启动入口、数据位置、托盘退出、备份升级、WebView2 修复和反馈渠道。标记、说明、许可等都应在计算摘要前就位。
- 对外包由受控签名服务签署自有可执行文件，保留第三方签名。要求 SHA-256、可信时间戳和预期发布者，逐一用 [SignTool](https://learn.microsoft.com/en-us/windows/win32/seccrypto/signtool) 的 `verify /pa /all /v` 核验签名和时间戳。安装器组装后另行签名验证。签名失败、警告未查清、签名后文件变动都须停发。未签名的实验室包不得外发。

### 4.2 压缩并回读

下例固定生成带 `internal` 标识、EXE 在根目录的内部 ZIP。便携版由正式流水线以 3.1 的完整解压根作为清单和压缩输入，推荐命名 `PuddingDesktop-<产品版本>-win-x64-portable.zip`。文件清单和 ZIP 摘要保存在包外，签名后生成，避免清单包含自身。新批次重新构建，禁止改名冒充另一渠道。

```powershell
$base = "PuddingDesktop-internal-$batch-win-x64"
$zip = Join-Path $run "$base.zip"
$check = Join-Path $run 'unpacked'
if ((Test-Path -LiteralPath $zip) -or (Test-Path -LiteralPath $check)) { throw '请使用新批次' }
$files = @(Get-PuddingReleaseInventory $pkg)
if (!$files.Count) { throw '拒绝空包' }
$files | Set-Content -LiteralPath "$run/$base.files.sha256" -Encoding utf8NoBOM
[IO.Compression.ZipFile]::CreateFromDirectory($pkg, $zip)
[IO.Compression.ZipFile]::ExtractToDirectory($zip, $check)
if (Compare-Object $files @(Get-PuddingReleaseInventory $check) -CaseSensitive) {
    throw '解压结果与签名后文件清单不一致'
}
$digest = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
"$digest  $base.zip" | Set-Content -LiteralPath "$zip.sha256" -Encoding ascii
```

所有验收都从同一 ZIP 另行解压，绝不启动 `$pkg` 后重新压包。向使用者提供可信发布渠道上的摘要和发布者信息，内部保存逐文件清单。下载回读时对比原始 ZIP 的 SHA-256、解压清单与签名。任何字节变化都要重新验收。

## 5 独立环境验收

### 5.1 先跑进程外回归

下例接续 4.2 的内部包，在 Windows 测试机上串行执行。使用专属的仓库副本、DesktopHome、DataRoot 和端口。对便携目标布局，两个 `-DesktopExe` 路径都要在解压根后加 `app/`。不要读取开发数据目录中的服务商密钥，不要在运行中的 Desktop 或 Guardian 所在目录注入故障。

```powershell
pwsh -NoProfile -File TestScripts/test-pudding-desktop-launcher.ps1 `
    -DesktopExe "$check/PuddingDesktop.exe" -EvidenceRoot "$run/launcher" > "$run/launcher.log" 2>&1
$guardianCopy = Join-Path $repo "temp/build/release-smoke-$batch"
if (Test-Path -LiteralPath $guardianCopy) { throw '验收目录已存在' }
[IO.Compression.ZipFile]::ExtractToDirectory($zip, $guardianCopy)
pwsh -NoProfile -File TestScripts/test-pudding-guardian.ps1 `
    -DesktopExe "$guardianCopy/PuddingDesktop.exe" > "$run/guardian.log" 2>&1
```

- [启动器脚本](../../TestScripts/test-pudding-desktop-launcher.ps1) 会预写目录、端口并关闭 Guardian。核对 `external-acceptance.json` 的实际 Core 路径、退出回收、端口和数据租约。启用能力通道的渠道再加 `-CapabilityChannelEnabled` 用新副本复测。
- [Guardian 脚本](../../TestScripts/test-pudding-guardian.ps1) 强制要求仓库 `temp/build/` 下的独立副本，结果写入 `temp/test-out/guardian-*/acceptance.json`。该脚本会构建、替换和损坏测试副本，须在有 SDK 的隔离测试机执行。记录本次准确路径，禁止复用该副本做发布。只跑 `-SkipBuilds` 不能证明部署回滚。未来受限用户版若关闭源码构建，保留工程回归，另用签名预构建包测真实升级。
- 两个脚本都会注入配置。**首次启动必须在另一台干净机器或还原后的虚拟机上另测**，不注入 `desktop.json`、`system.json` 或开发环境变量。当前内部包记录实际多步引导与监听范围，不能据此签署普通用户版通过。

### 5.2 再测用户实际拿到的包

以标准用户测试承诺支持的每个 Windows x64 版本。至少一台无源码、无 .NET 共享运行时、无 SDK、无 Node.js 和 pnpm。记录系统版本、WebView2 版本、包摘要、可用磁盘和网络条件。下表为普通用户版放行标准。

| 场景 | 执行动作与通过条件 |
|---|---|
| 空机首启 | 用 Windows 解压到含中文与空格的可写目录。双击后直接到连接页，无管理员注册、路径必填、手动启动或控制台闪窗。核实实际加载的 EXE、Core 子进程和前端徽标，版本、完整提交和时间一致，无 `+dirty` 或 `unknown` |
| 缺 WebView2 | 在缺失运行时的镜像首启。原生页能打开[微软 WebView2 下载入口](https://developer.microsoft.com/en-us/microsoft-edge/webview2/)，按[分发指南](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/distribution)在线使用 Evergreen Bootstrapper，离线提供 x64 Standalone Installer，安装后可重试。不能白屏或循环重启 |
| 断网与跳过 | 断网进入界面，跳过后重开不再强制引导。顶部能补填，未连接前无模型请求、模拟回复或重试风暴。离线浏览能力与本地推理能力分开记录 |
| 真实对话 | 用专用测试账户逐一验证发行包提供的服务商卡片。错误密钥、无权限模型、超时、限流、本地服务无模型均可恢复。正确配置后首条真实回复成功，退出重开仍可对话。确认实际模型、记忆总结路由和密钥脱敏 |
| 本机身份与隔离 | 按已核实的进程 PID 检查 `Get-NetTCPConnection -State Listen -OwningProcess <PID>`。仅有预期回环监听。普通浏览器、其他来源、过期或重复票据均无法获得桌面身份。旧管理员库不被接管，Web 端仍需登录 |
| 故障恢复 | 模拟目录只读、磁盘不足、旧目录失联、控制端口占用、Core 缺失或启动失败。Shell 可用，能修改或重试，原数据不变。分别在创建账号、写配置、写完成标记时中断并复测 |
| 进程与工具 | 重复双击只有一个工作台。关闭到托盘后仍可恢复，明确退出后相关进程、端口和租约释放。意外退出能恢复且有重试上限，主动停止不复活。另测插件 Worker 启动和[浏览器配套握手与基本操作](浏览器Bridge配套构建与部署-2026-10-18.md) |
| 便携与升级 | 同机换目录后再次登录及会话可用，安装版与便携版互不误认。用上版测试数据副本升级，验证会话、工作区、配置、助手和哨兵文件。模拟更新中断和坏包恢复，再验证完整退出与重开 |

**计时口径**　分别记录双击到启动画面、Core 就绪、首屏可操作、点“测试并开始使用”到进入 Chat、首次回复这五段的时间点与耗时。建议把“30 秒”定义为准备好 Key 后，从双击到进入可发消息的 Chat，另列服务商耗时。每个目标镜像先做 5 次恢复快照后的冷启动和 5 次复启，报告中位数、最大值和失败数，不能拿最快一次作承诺。慢启动按[启动分段诊断](Core启动慢-实测归因-2026-10-30.md)定位。

## 6 放行、升级与撤回

### 6.1 签署放行结论

1. **构建人员**核对干净提交、测试、依赖清单、包内容、签名和摘要，记录 `ready-for-external-deploy`。可复用[交付清单工具](../../TestScripts/delivery-manifest.ps1)，先核对批次目录、测试集与日志月份。该工具会触发额外构建，默认预览目录与本批次不同，不可混用结果。
2. **外部验收人员**从待发布的 ZIP 启动，核实进程身份、首屏及版本徽标。**新进程内的测试会话**完成真实对话与工具验证，记录 `in-product-functional-complete`。启动、重启、意外退出恢复和最终回收由外部验收人员独立签署。旧进程自测、仅看到窗口或健康接口成功均不够。
3. **发布负责人**核对目标渠道的全部必测项。漏测、泄密、用户版监听范围超出本机、无模型无法进入、身份隔离失败、数据丢失、签名或版本不符、回退未验证，均停止外发。只向内部隔离环境交付的包要写明限制和复测条件。
4. **分批开放**。先交付给指定内测组，复核从实际下载渠道取得的文件。通过后再扩大范围。发布说明写清系统与架构、是否需要联网、模型费用、数据与备份位置、升级限制、已知问题、SHA-256、反馈与回退入口。保留上一稳定包及签名、摘要和说明，禁止原链接下静默替换文件。

### 6.2 更新现有安装

1. 记录旧版本、安装位置、程序清单、在途任务与数据版本，确定维护窗口。验证上版完整包可取回。按一致性要求备份配置、工作区和数据库，数据库使用 SQLite 在线备份。只在隔离副本演练兼容性和恢复，禁止让旧代码直接打开活跃库。不能证明数据向后可读时，暂停自动降级和本批次放行，先确定数据恢复方案。
2. 核实 Guardian 身份和空闲状态。把已验签的新包解压到与安装、数据目录互不包含的新目录。核对全量哈希，确认没有运行数据或重解析点。整包更新通过 [bootstrap_reboot](../../Source/PuddingRuntime/Tools/BuiltIns/Management/BootstrapRebootTool.cs) 提交 `target=desktop`、`action=build-restart`、`deploymentMode=prebuilt-artifact`、`artifactDirectory=<包含 PuddingDesktop.exe 的绝对目录>`、`frontendMode=skip`。便携版应指向新包的 `app/`。前端已在包内。默认 `target=core` 只适合明确的 Core 独立修补。
3. 外部控制器按 `requestId` 跟踪 `GET /guardian/status`。认证信息仅来自本机配置解析，在内存和认证请求头使用。HTTP 202 表示已接单，`built` 表示仅构建，409 时先核对忙碌状态和请求内容。收到 `healthy` 后再核实运行模块、前端和会话。若为 `rolled-back`，记录新版未通过并核实旧版已恢复。遇 `failed` 或 `faulted` 停止推广，保留脱敏证据，按[故障处理步骤](Desktop-Guardian.md)恢复。
4. **Guardian 自身单独维护。** 它不会随受管程序在线更新。需要换版时由进程外控制器核验 PID、路径和启动时间，正常退出并停止相应 Guardian，备份后替换完整 Guardian 包，重新验收监督与健康。不要整树强杀或让安装器和 Guardian 同时替换程序集。

### 6.3 撤回与恢复

停止新增下载和自动更新，标记受影响版本与摘要。未升级用户继续使用上个稳定版。已升级用户先核实数据兼容性及 Guardian 回退目标，满足条件后用 `action=rollback` 恢复上次健康快照，或由外部控制器在停机后恢复完整配套包。回退后复核进程路径、版本、工作区、历史会话和真实对话。待处理任务逐条确认，避免重复执行已产生外部影响的操作。

**程序集回退不恢复数据库、用户文件或配置。** 发现数据不兼容时停止写入，保全当前数据和原备份，先在隔离副本演练恢复并确认新增数据处理方案。卸载默认保留数据。不得要求用户直接删除整个已使用的便携目录。

### 6.4 每批发行记录模板

复制以下字段到当批验收记录，长期证据放入 [验收目录](../16_qa/) 或 [报告目录](../14_reports/)，按仓库要求补齐 Front Matter。用户隐私、密钥和完整运行日志均不入库。

| 项目 | 当批填写 |
|---|---|
| 批次与责任人 | 日期、渠道、产品版本、前端版本、完整提交、构建人、外部验收人、放行人 |
| 构建与产物 | 工具链、RID、自包含与 ReadyToRun 参数、包名、字节数、签名者、时间戳、SHA-256、清单与许可位置 |
| 验收证据 | 测试通过／失败／跳过数、重试原因、镜像、首启与复启、模型实测、监听、进程回收及证据链接 |
| 升级与恢复 | 上版标识、备份验证、兼容结论、更新请求 ID、最终状态、回退演练、恢复后数据核对 |
| 最终决定 | 内部限定／邀请内测／公开发布／暂停／撤回，适用范围、未验证项、剩余风险和复测负责人 |

## 7 建议实施顺序

| 优先级 | 交付内容 | 完成判据 |
|---|---|---|
| P0，首个邀请包之前 | 先实现发行配置与数据隔离、回环监听和本机身份，再实现无模型启动、单屏引导和最低限度的签名封包检查 | 全新普通账户可跳过或连接真实模型，重复启动无重复建号。已有数据、非桌面登录与完整升级回退通过第 5 节 |
| P1，扩大内测之前 | 常用设置、审批预设、失败修复、诊断脱敏、更多已验证的模型卡片 | 常用操作无需进入管理后台，断网和模型不可用都有可点击的恢复路径 |
| P2，公开发行之前 | 将第 2、4、5 节固化为独立发布流水线，评估 Inno Setup 与 Velopack，确定唯一更新执行方 | 连续两版完成签名、下载校验、升级、中断恢复、回退和卸载保留数据演练 |

新组件遵循[组件化交付规程](../10_conventions/组件化交付规程.md)，先独立测试，再接入宿主。发布流水线只接收明确提交和渠道，向外输出经过验收的固定版本，发布动作单独授权。
