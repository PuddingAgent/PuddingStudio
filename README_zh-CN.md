<div align="center">

<img src="Docs/20_resources/Images/me-200.png" alt="PuddingStudio" width="140" />

# PuddingStudio

**本地优先、Windows First 的桌面 AI 助手、多智能体工作台与 Agent IDE。**

[简体中文](README_zh-CN.md) · [English](README.md) · [文档地图](Docs/README.md) · [代码地图](code_map.md)

<p>
  <img src="https://img.shields.io/badge/Platform-Windows%20First-0078D4?style=flat-square" alt="Windows First" />
  <img src="https://img.shields.io/badge/Runtime-.NET%2010-512BD4?style=flat-square" alt=".NET 10" />
  <img src="https://img.shields.io/badge/Desktop-WinUI%203%20%2B%20WebView2-0A66C2?style=flat-square" alt="WinUI 3" />
  <img src="https://img.shields.io/badge/Mobile-Flutter%20%C2%B7%20SM2-02569B?style=flat-square" alt="Flutter SM2" />
  <img src="https://img.shields.io/badge/License-Apache%202.0-2EA44F?style=flat-square" alt="Apache 2.0" />
</p>

</div>

---

PuddingStudio 将对话协作、多智能体编排、持久任务监督、六层本地记忆、浏览器与代码自动化，以及移动端随时审批整合为一套本地优先的个人智能体工作台。

## ✨ 核心特性

<table>
  <tr>
    <td width="50%" valign="top">
      <strong>🖥️ Windows 原生壳与 Guardian 自愈守护</strong><br/>
      <code>PuddingDesktop.exe</code>（WinUI 3 + WebView2）以独立子进程监管 <code>core/PuddingAgent.exe</code>，通过认证 Loopback HTTP/WS 通信；配套 <code>PuddingDesktop.Guardian.exe</code> 实现隔离编译、健康探针与异常自动回滚。
    </td>
    <td width="50%" valign="top">
      <strong>🤖 统一模型目录与 API + CLI 混编模型池</strong><br/>
      将云端 API 服务商与本机 CLI 智能体（Codex、Antigravity、DSH、Claude Code）纳入全局及工作区模型池，支持单成员运行参数、并发限额、峰谷错峰与基础设施故障自动切换。
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <strong>📋 任务中心与缺陷工作台</strong><br/>
      人类可读递增编号（<code>#256</code> / <code>#256_01</code>）、列表/表格/看板/DAG 四视图任务与子任务折叠、依赖直显、独立验收阶段策略，以及一等「缺陷管理（Bug）」工作台。
    </td>
    <td width="50%" valign="top">
      <strong>📱 PuddingMobile 轻 App 与焦点感知审批</strong><br/>
      跨平台 Flutter 移动伴侣应用，采用国密 <strong>SM2</strong> 扫码绑定与远程扫码登录，支持非阻塞 <code>ask_user_question</code> 提问唤醒、临时审批租约、高频打扰自动放行晋升与飞书离线兜底。
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <strong>🧠 六层记忆与潜意识后台学习</strong><br/>
      涵盖上下文裁剪、Memory Books、Skills、自动归档快照的 Goal 生命周期、后台经验提取、Auto-Dream 与受控技能进化。
    </td>
    <td width="50%" valign="top">
      <strong>🔐 按需工具目录、浏览器自动化与国密工具箱</strong><br/>
      分层按需加载的 <code>search_tools</code> 目录、带页面版本校验的 WebView2 浏览器自动化、Roslyn 代码索引，以及 <code>PuddingCrypto</code>（SM2 / SM3 / SM4、RSA、X.509、PKCS#7 验签）。
    </td>
  </tr>
</table>

## 🏗️ 架构总览

```mermaid
flowchart LR
    subgraph Clients["多端入口"]
        Desktop["PuddingDesktop.exe<br/>WinUI 3 · WebView2 · 系统托盘"]
        Mobile["PuddingMobile (Flutter)<br/>SM2 扫码认证 · 待办 · 任务 · 对话"]
        Channels["Web 工作台 · 飞书 · 渠道连接器"]
    end

    Guardian["PuddingDesktop.Guardian.exe<br/>隔离构建 · 健康探针 · 程序集回滚"]

    subgraph Core["core/PuddingAgent.exe (.NET 10)"]
        API["认证 Loopback HTTP &amp; WS Bridge"]
        Loop["Agent Loop · Hook · 审批引擎"]
        Pools["统一模型池 · API &amp; CLI 执行器"]
        Data["SQLite · 六层记忆 · 代码索引"]
    end

    Desktop <-->|"认证 HTTP / WS"| API
    Mobile <-->|"SM2 签名 HTTPS / WSS"| API
    Channels <--> API
    Guardian -.->|"监管与自动回滚"| Desktop
    API --> Loop --> Pools
    Loop --> Data
```

> **核心信条**：*Command 表达意图；Function 执行工作；Hook 治理工作；Event 记录事实；Projection 解释事实。*

<details>
<summary><strong>深入架构与设计文档</strong></summary>

| 契约 | 定位 | 典型场景 |
| :--- | :--- | :--- |
| **Command** | 状态变更意图 | 启动运行、批准临时租约、派发或取消任务 |
| **Function** | 强类型能力调用 | 调用智能体、工具、编排图、模型或产物转换 |
| **Hook** | 有界生命周期扩展点 | Guard / Transform / Around / Observer（`IAgentLoopHook`） |
| **Event** | 已提交的不可变事实 | 回合完成、审批落定、模型自动切模记录 |
| **Projection** | 可重建读模型 | 对话时间线、任务层级树、待办收件箱、审计日志 |

- [架构分册与 ADR 索引](Docs/07_architecture/README.md) · [分层边界总览](Docs/07_architecture/架构.md)
- [Shell / Web / 独立 Core 架构决策（ADR）](Docs/12_features/ADR-Desktop-Shell-WebUI-Separate-Core-2026-09-29.md)
- [统一模型目录、自定义模型池与任务/子任务折叠设计](Docs/12_features/2026-12-26-统一模型目录-自定义模型池与任务子任务层级折叠架构设计.md)
- [PuddingMobile 服务端功能、管理界面与国密 SM2 契约设计](Docs/12_features/2026-12-26-PuddingMobile-服务端功能-管理界面与SM2契约设计.md)
- [插件、Hook、Event 与 Agent Loop 架构参考](Docs/19_references/deepseek_harness/deepseek-harness-pi-plugin-hook-event-architecture-2026-08-14.md)

</details>

## 🚀 快速开始（源码开发）

**环境要求**：Windows 10/11 · PowerShell · .NET 10 SDK · Node.js + **pnpm** · Python 3（开发移动 App 另需 Flutter 3.24+）。

```powershell
# 开发态一键监管（Core + Web 前端 + 调试工具）
python .\dev-up.py --status
python .\dev-up.py --restart
python .\dev-up.py --frontend-only
python .\dev-up.py --down
```

**定向构建**：

```powershell
# 后端 Core 与 WinUI 桌面壳
dotnet build PuddingRuntime --no-restore
dotnet build Source\PuddingDesktop\PuddingDesktop.csproj --no-restore --nologo

# Web 工作台前端（强制使用 pnpm）
cd Source\PuddingPlatformAdmin
pnpm install && pnpm run build

# Flutter 移动轻 App（Android APK）
cd Source\PuddingMobileApp
flutter pub get && flutter test && flutter build apk --debug
```

> **提示**：构建与测试产物须放在仓库 `temp\build` 或 `temp\test-out` 下，切勿写入配置的 `DataRoot` 用户数据目录。

## 📚 文档导航

| 入口 | 说明 |
| :--- | :--- |
| [Docs/README.md](Docs/README.md) | 文档总地图、目录分工与 Front Matter 门禁 |
| [code_map.md](code_map.md) | 仓库代码根索引与各子项目代码地图 |
| [Agents.md](Agents.md) | 仓库约束：产品边界、构建纪律与提交规范 |
| [Docs/08_how_debuge/README.md](Docs/08_how_debuge/README.md) | 调试与诊断手册（日志位置、埋点与分诊） |
| [Docs/10_conventions/组件化交付规程.md](Docs/10_conventions/组件化交付规程.md) | 组件化交付门禁（S1–S5）与接入检查清单 |
| [Docs/00_changelog/README.md](Docs/00_changelog/README.md) | 修改日志目录与记录规范 |
| [Source/PuddingMobileApp/README.md](Source/PuddingMobileApp/README.md) | PuddingMobile 移动端构建、Mock 仿真与验收说明 |

## 📄 开源协议与致谢

本项目基于 **[Apache License 2.0](LICENSE)** 协议开源。开源参考项目鸣谢详见 [thanks.md](thanks.md)。

---

<div align="center">
  <em>角落里安静的伙伴：阅读、思考、学习，并为每一步留下证据。</em><br/>
  <sub>「……交给我吧。」</sub>
</div>
