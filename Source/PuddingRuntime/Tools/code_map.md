# PuddingRuntime / Tools 代码地图

> 上级索引：[PuddingRuntime](../code_map.md) · 定位：工具注册与调用平台、自动审批防线及全部内置工具。

## 子级索引

| 目录 | 职责 | 地图入口 |
|------|------|----------|
| `BuiltIns/` | 24 个领域内置工具集（文件、Git、搜索、Shell、记忆、子代理等） | [BuiltIns/code_map.md](BuiltIns/code_map.md) |

## 核心子目录

| 目录 | 职责 | 关键入口 |
|------|------|----------|
| [Platform/](Platform/) | 工具注册表、激活诊断、权限策略、统一调用执行与 DI 装配 | [PuddingToolRegistry.cs](Platform/PuddingToolRegistry.cs) · [ToolInvocationService.cs](Platform/ToolInvocationService.cs) · [PuddingToolServiceCollectionExtensions.cs](Platform/PuddingToolServiceCollectionExtensions.cs) |
| [节点路由接口](../../PuddingCore/Runtime/DistributedNodePorts.cs) | 审批后按[工具执行位置](../../PuddingCore/Tools/ToolExecutionLocality.cs)选路，[宿主贡献](../Services/Plugins/HostToolContributions.cs)在挂载有效期内派发 | [单文件补丁](../../PuddingTools.TextPatch/WorkspaceTextPatch.cs) |
| [远程路由](../../PuddingTools.Routing/code_map.md) | 与本地工具共用[工作区参数](../../PuddingTools.Contracts/code_map.md) | [节点执行端口](../../PuddingExecution.Contracts/IRemoteToolResolver.cs) |
| [Platform/PtcHybridHost.cs](Platform/PtcHybridHost.cs) | 混合模式程序调用本轮可见工具，逐项走常规权限与审计 | [ToolInvocationService.cs](Platform/ToolInvocationService.cs) |
| [Approval/](Approval/) | 工具自动审批与命令防火墙（只读/构建秒放、危险秒拒、未知形态交分类器/LLM 审批） | [防火墙](Approval/ToolApprovalCommandFirewall.cs) · [审批入口](Approval/ToolApprovalPortalService.cs) · [分类器](Approval/ClassifierToolApprovalReviewer.cs) · [模型](Approval/LlmToolApprovalReviewer.cs) |
| [Presentation/](Presentation/) | 工具输出与交互面板呈现适配 | 目录内文件 |
| [Security/](Security/) | 凭据元数据、本地安全检测、二进制静态检查 | [KeyVaultListTool.cs](Security/KeyVaultListTool.cs) · [SecurityScanTool.cs](Security/Crypto/SecurityScanTool.cs) · [DecompileInspectTool.cs](Security/Crypto/DecompileInspectTool.cs) |
| [Legacy/](Legacy/) | 待退场的旧工具兼容适配 | 仅兼容保留，不新增能力 |
