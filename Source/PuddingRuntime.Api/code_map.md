# PuddingRuntime.Api 代码地图

> 上级索引：[Source](../code_map.md) · L5 运行时 HTTP 控制面。

| 入口 | 用途 |
|---|---|
| [运行](Controllers/RuntimeExecuteController.cs) | 回合执行与会话控制 |
| [会话](Controllers/RuntimeSessionController.cs) | 会话查询与终止 |
| [原生能力](Controllers/NativeCapabilityController.cs) | 能力枚举与调用 |
| [插件目录](Controllers/PluginCatalogController.cs) | 清单、安装与诊断 |
| [可执行插件](Controllers/ExecutablePluginsController.cs) | 管理可执行插件的生命周期 |

[Host](../PuddingHost/Hosting/PuddingApplicationHost.cs) 通过 MVC ApplicationPart 发现控制器。所有操作沿用管理员授权。
项目仅依赖 [运行时控制端口](../PuddingCore/Runtime/RuntimeControlPorts.cs)、[插件目录端口](../PuddingCore/Runtime/PluginCatalogPorts.cs) 和 [插件控制端口](../Pudding.ToolPlugins.Contracts/IExecutablePluginControl.cs) 所在的契约工程。
