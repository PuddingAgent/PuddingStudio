# PuddingTools.Contracts

[工程](PuddingTools.Contracts.csproj) 仅依赖 BCL，提供只读工具门面和工作区工具的参数契约，不含执行入口。

## 共享参数

- [ToolParamAttribute](ToolParamAttribute.cs) 提供参数描述，供工具定义生成参数结构。
- [文件与目录](FileArgs.cs)、[补丁](FilePatchArgs.cs)、[命令](HostShellToolArgs.cs) 与 [Git](GitArgs.cs) 参数由本地工具和[远程路由](../PuddingTools.Routing/code_map.md)共用。补丁操作与 Git 提交文件列表的 JSON 转换器随参数定义维护。

## 只读门面

| 文件 / 目录 | 用途 | 关键符号 | 关联 | 约束 |
|---|---|---|---|---|
| `ToolFacadePorts.cs` | 定义工具描述、查询与状态读取的统一端口 | `IToolCatalogSource`、`ToolDescriptor`、`ToolQuery`、`ToolState`、`ToolErrorCodes` | `Source/PuddingTools/ToolFacade.cs` | 不可见工具不得在搜索或状态里泄露存在性；未知可用性用字符串原样保留，不伪造可用 |
| `PuddingTools.Contracts.csproj` | 构建期锁死端口工程的零依赖边界 | — | — | `EnforceToolFacadePortsBoundary` 目标会失败构建：出现任何 ProjectReference 或 PackageReference 即报错 |
