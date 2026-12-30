---
title: Source 工程分层门禁
author: hyfree
date: 2026-12-30
last_reviewed: 2026-12-31
status: active
description: "Source 工程按 L0 至 L6 登记，MSBuild 检查直接依赖、可见编译闭包和禁用包。存量豁免只能删除。"
categories: [docs, conventions]
tags: [architecture, msbuild, layering]
related_docs: [Docs/12_features/2026-12-30-架构分层与耦合治理规划方案.md]
related_files: [Directory.Build.targets, build/layer-manifest.props, build/LayerGateExemptions.props, build/PuddingLayerGate.targets, build/PuddingLayerGate.cs, TestScripts/test-reference-direction-gate.ps1, TestScripts/test-layer-gate-mutations.ps1, TestScripts/check-staged-tests.ps1]
slug: conventions-source-layer-gate
draft: false
---

# Source 工程分层门禁

[架构分层规划](../12_features/2026-12-30-架构分层与耦合治理规划方案.md) 的 ARCH-G01 在编译时约束工程和程序集依赖。新增 `Source/**/*.csproj` 时，在 [layer-manifest.props](../../build/layer-manifest.props) 按项目文件名唯一登记 `PuddingLayer`，例如 `<PuddingProject Include="PuddingGrep" PuddingLayer="L1" />`。同一项目继续使用原有白名单或自定义边界检查。

## 构建怎样判定

[Directory.Build.targets](../../Directory.Build.targets) 为 Source 下的 C# 项目导入 [PuddingLayerGate.targets](../../build/PuddingLayerGate.targets)。WPF 生成的临时工程由原工程覆盖。测试、示例、工具目录没有生产层级限制。外部 GM 工程只在清单中作为引用目标。SDK 自带的任务工厂编译 [检查逻辑](../../build/PuddingLayerGate.cs)，产品不引用该任务。

| 报错 | 检查对象 | 处理方式 |
|---|---|---|
| PUDDING001 | 项目自身声明的直接引用白名单 | 复核组件边界和登记表。白名单不能放行下述两项检查。 |
| PUDDING002 | 缺失或无效层级、越层及越权直接项目引用 | 把共享接口放到契约层，在组合根接入实现。 |
| PUDDING003 | 禁用包、共享框架、Web SDK，以及编译器可见的传递项目和程序集 | 按错误中的工程、引用种类和目标找出引入链，隔离实现或移除依赖。 |

项目求值时记录直接引用，避免 `Rebuild` 清理阶段注入的传递项被当成直接边。`ReferenceOutputAssembly="false"` 的打包顺序边不向编译器提供程序集。解析引用后，在 `CoreCompile` 前检查当前目标框架和运行时的 `ReferencePath`，包括传递 NuGet 编译资产。仅供运行时加载的文件、未进入编译引用的包、源码中某个类型的使用次数不在此检查范围内。保留原有运行时边界测试。

## 允许的直接项目引用

| 层 | 职责 | 允许目标 |
|---|---|---|
| L0 | 契约与协议 | L0 基础契约 |
| L1 | 领域引擎与策略 | L0、L1 叶子 |
| L2 | 基础设施与适配器 | L0、L1 |
| L3 | 执行引擎与工具运行时 | L0、L1 |
| L4 | 控制面与应用服务 | L0 至 L3 |
| L5 | 传输与 API | L0、L4 |
| L6 | 组合根与边端进程 | L0 至 L5，受下述专门限制 |

- 平台应用层（L4 的 `PuddingPlatform` 及其子项目）不得直接或经编译闭包引用 `PuddingRuntime` 实现程序集。应用按执行契约调用，由组合根装配实现。
- 传递项目同样禁止向上、L2 以上同层互引和 L3 引入 L2。L5 可经 L4 间接访问下层。
- `PuddingNode.Agent` 只能引用 L0、L1。`PuddingDesktop` 只能引用 L0、L1。它与 `PuddingDesktop.WpfArchive` 均禁止直接或间接引入 `PuddingCore`、CliWrap、Serilog 与 Microsoft.ML.Tokenizers。WinUI 关闭传递编译引用时，仍校验 NuGet 还原清单中的 Core 项目。`PuddingDesktop.Guardian` 禁止引用其他项目。
- L0、L1、L3 禁用 EF Core、ASP.NET Core 和 `PuddingComputer.Windows`。L0 还禁用 CliWrap、Serilog 和额外的 Microsoft.Win32 包。BCL 共享框架自带的程序集不计为额外包。
- L0 至 L4 禁用 Web SDK，Roslyn 仅允许 `PuddingCodeIntelligence` 使用。L2 的 `.Persistence` 工程禁用 ASP.NET Core，L4 禁用单独的 MVC 包。

## 豁免与验证

[LayerGateExemptions.props](../../build/LayerGateExemptions.props) 每项只匹配 `工程|引用种类|目标`。例如 `PuddingRuntime|ResolvedPackage|Microsoft.CodeAnalysis.CSharp` 只允许已有的编译资产，新增直接 `PackageReference` 仍会失败。直接边与传递边、显式与隐式框架、SDK 与包分别计数。移除依赖时同步移除对应键，禁止扩大、置换或在项目内追加豁免。

[登记检查](../../TestScripts/test-reference-direction-gate.ps1) 对照 HEAD 校验工作树和暂存区。[提交门禁](../../TestScripts/check-staged-tests.ps1) 在构建配置或任务代码变化时调用它。合并时指定目标分支作为附加基线。要求实际消减债务的后续治理卡加 `-RequireDecrease`，未减少也会失败。

```powershell
./TestScripts/test-reference-direction-gate.ps1 -BaseRef master
./TestScripts/test-layer-gate-mutations.ps1
```

[变异脚本](../../TestScripts/test-layer-gate-mutations.ps1) 在 `.work/arch-g01/` 创建隔离工程并执行 `dotnet build -t:Rebuild`。反例必须返回非零且命中指定错误码和依赖键。移除违规后再构建应成功。最后用 `dotnet build PuddingAgentNetwork.slnx` 验证全解，按仓库约定隔离产物并为 Desktop 提供已构建的前端静态目录。

Windows 冷构建若在 Desktop 打包时提示 NETSDK1047 缺少 `net10.0/win-x64`，可在全解构建时加 `-m:1 -p:RuntimeIdentifiers=win-x64`，让还原包含打包所需的运行时目标。
