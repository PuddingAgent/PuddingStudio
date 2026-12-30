<div align="center">

<img src="Docs/20_resources/Images/me-200.png" alt="PuddingStudio" width="140" />

# PuddingStudio

**A local-first Windows desktop AI assistant, multi-agent workbench, and Agent IDE.**

[English](README.md) · [简体中文](README_zh-CN.md) · [Documentation](Docs/README.md) · [Code Map](code_map.md)

<p>
  <img src="https://img.shields.io/badge/Platform-Windows%20First-0078D4?style=flat-square" alt="Windows First" />
  <img src="https://img.shields.io/badge/Runtime-.NET%2010-512BD4?style=flat-square" alt=".NET 10" />
  <img src="https://img.shields.io/badge/Desktop-WinUI%203%20%2B%20WebView2-0A66C2?style=flat-square" alt="WinUI 3" />
  <img src="https://img.shields.io/badge/Mobile-Flutter%20%C2%B7%20SM2-02569B?style=flat-square" alt="Flutter SM2" />
  <img src="https://img.shields.io/badge/License-Apache%202.0-2EA44F?style=flat-square" alt="Apache 2.0" />
</p>

</div>

---

PuddingStudio unifies conversation, multi-agent orchestration, durable task supervision, six-layer local memory, browser & code automation, and mobile companion approvals into one local-first personal Agent system.

## ✨ Highlights

<table>
  <tr>
    <td width="50%" valign="top">
      <strong>🖥️ Windows-First Shell & Self-Healing Guardian</strong><br/>
      <code>PuddingDesktop.exe</code> (WinUI 3 + WebView2) supervises an isolated <code>core/PuddingAgent.exe</code> child process over authenticated loopback HTTP/WS, backed by <code>PuddingDesktop.Guardian.exe</code> for isolated builds, health probes, and automatic rollback.
    </td>
    <td width="50%" valign="top">
      <strong>🤖 Unified API + Local CLI Model Pools</strong><br/>
      Mix API providers and local CLI agents (Codex, Antigravity, DSH, Claude Code) in global or workspace model pools with per-member parameters, concurrency limits, off-peak windows, and automatic infrastructure failover.
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <strong>📋 Task Center & Bug Workbench</strong><br/>
      Human-readable numbering (<code>#256</code> / <code>#256_01</code>), collapsible task/subtask hierarchy across List, Table, Board, and DAG views, stage policies with independent review, and a dedicated Bug/Defect workbench.
    </td>
    <td width="50%" valign="top">
      <strong>📱 PuddingMobile & Focus-Aware Approvals</strong><br/>
      Cross-platform Flutter companion app with GM/T <strong>SM2</strong> QR pairing &amp; remote QR SSO login, non-blocking <code>ask_user_question</code> wakeup, temporary approval leases, auto-rule promotion, and Feishu fallback.
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <strong>🧠 Six-Layer Memory & Background Learning</strong><br/>
      Context pruning, memory books, skills, durable goals with automatic archive snapshots, subconscious extraction, Auto-Dream, and guarded skill evolution.
    </td>
    <td width="50%" valign="top">
      <strong>🔐 On-Demand Tools, Browser &amp; Crypto Toolbox</strong><br/>
      Layered <code>search_tools</code> catalog, versioned WebView2 browser automation, Roslyn code index, and <code>PuddingCrypto</code> (SM2 / SM3 / SM4, RSA, X.509, PKCS#7 verification).
    </td>
  </tr>
</table>

## 🏗️ Architecture Overview

```mermaid
flowchart LR
    subgraph Clients["Clients & Surfaces"]
        Desktop["PuddingDesktop.exe<br/>WinUI 3 · WebView2 · Tray"]
        Mobile["PuddingMobile (Flutter)<br/>SM2 QR Auth · Inbox · Tasks · Chat"]
        Channels["Web Admin · Feishu · Connectors"]
    end

    Guardian["PuddingDesktop.Guardian.exe<br/>Isolated Build · Health Probe · Rollback"]

    subgraph Core["core/PuddingAgent.exe (.NET 10)"]
        API["Loopback HTTP &amp; WS Bridge"]
        Loop["Agent Loop · Hooks · Approvals"]
        Pools["Model Pools · API &amp; CLI Workers"]
        Data["SQLite · Six-Layer Memory · Code Index"]
    end

    Desktop <-->|"Authenticated HTTP / WS"| API
    Mobile <-->|"SM2 Signed HTTPS / WSS"| API
    Channels <--> API
    Guardian -.->|"Supervises &amp; Rolls Back"| Desktop
    API --> Loop --> Pools
    Loop --> Data
```

> **Core rule:** *Commands express intent. Functions do work. Hooks govern work. Events record facts. Projections explain facts.*

<details>
<summary><strong>Deep Architecture &amp; Design Specs</strong></summary>

| Contract | Role | Typical Use |
| :--- | :--- | :--- |
| **Command** | State-change intent | Start a run, approve a lease, dispatch or cancel a task |
| **Function** | Typed capability call | Invoke an agent, tool, graph, model, or artifact transform |
| **Hook** | Bounded lifecycle seam | Guard, transform, wrap, or observe (`IAgentLoopHook`) |
| **Event** | Immutable committed fact | Turn completed, approval resolved, failover recorded |
| **Projection** | Rebuildable read model | Chat timeline, task hierarchy, attention inbox, audit logs |

- [Architecture Volumes &amp; ADR Index](Docs/07_architecture/README.md) · [Layering Overview](Docs/07_architecture/架构.md)
- [Shell / Web / Separate Core ADR](Docs/12_features/ADR-Desktop-Shell-WebUI-Separate-Core-2026-09-29.md)
- [Unified Model Catalog, Custom Model Pools &amp; Subtask Folding](Docs/12_features/2026-12-26-统一模型目录-自定义模型池与任务子任务层级折叠架构设计.md)
- [PuddingMobile Flutter App &amp; SM2 Server Contract](Docs/12_features/2026-12-26-PuddingMobile-服务端功能-管理界面与SM2契约设计.md)
- [Plugin, Hook, Event &amp; Agent Loop Reference](Docs/19_references/deepseek_harness/deepseek-harness-pi-plugin-hook-event-architecture-2026-08-14.md)

</details>

## 🚀 Quick Start (Source Development)

**Prerequisites:** Windows 10/11 · PowerShell · .NET 10 SDK · Node.js + **pnpm** · Python 3 (optional: Flutter 3.24+ for `PuddingMobileApp`).

```powershell
# Manage local dev stack (Core + Web Admin + tooling)
python .\dev-up.py --status
python .\dev-up.py --restart
python .\dev-up.py --frontend-only
python .\dev-up.py --down
```

**Focused Builds:**

```powershell
# Backend Core & Desktop Shell
dotnet build PuddingRuntime --no-restore
dotnet build Source\PuddingDesktop\PuddingDesktop.csproj --no-restore --nologo

# Web Admin UI (pnpm only)
cd Source\PuddingPlatformAdmin
pnpm install && pnpm run build

# Flutter Mobile Companion App (Android APK)
cd Source\PuddingMobileApp
flutter pub get && flutter test && flutter build apk --debug
```

> **Note:** Build and test artifacts must stay under `temp\build` or `temp\test-out` — never write build outputs into your configured `DataRoot`.

## 📚 Documentation

| Entry | Description |
| :--- | :--- |
| [Docs/README.md](Docs/README.md) | Documentation map, naming conventions &amp; Front Matter gate |
| [code_map.md](code_map.md) | Root code map and per-project navigation |
| [Agents.md](Agents.md) | Repository rules: architecture, build, hygiene &amp; product boundaries |
| [Docs/08_how_debuge/README.md](Docs/08_how_debuge/README.md) | Debugging, log locations &amp; triage runbooks |
| [Docs/10_conventions/组件化交付规程.md](Docs/10_conventions/组件化交付规程.md) | Component delivery gate (S1–S5) &amp; pre-integration checklist |
| [Docs/00_changelog/README.md](Docs/00_changelog/README.md) | Dated change-log index and rules |
| [Source/PuddingMobileApp/README.md](Source/PuddingMobileApp/README.md) | PuddingMobile Flutter build, mock mode &amp; acceptance guide |

## 📄 License &amp; Acknowledgments

Released under the **[Apache License 2.0](LICENSE)**. See [thanks.md](thanks.md) for open-source acknowledgments.

---

<div align="center">
  <em>A quiet companion in the corner: reading, thinking, learning, and leaving evidence for every step.</em><br/>
  <sub>“Leave it to me.”</sub>
</div>
