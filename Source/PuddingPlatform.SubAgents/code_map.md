# PuddingPlatform.SubAgents 代码地图

[Source](../code_map.md) · [程序集和引用边界](PuddingPlatform.SubAgents.csproj) · [平台持久层](../PuddingPlatform.Persistence/code_map.md)

负责子代理执行、池预热、运行归档和诊断。L4 只依赖下层组件，宿主负责跨模块装配。

## 入口

- [模块装配](SubAgentModule.cs)先注册投影工作线程，再注册预热服务。预热必须等待中断恢复完成。
- [运行管理](Services/SubAgentManager.cs)按运行标识配对委派和撤销，调度依赖执行契约。
- [持久池](Services/SubAgentPool.cs)与[预热](Services/AgentPoolWarmupService.cs)共享同一实例。未就绪时禁止把池视为空。
- [运行档案](../PuddingPlatform.Persistence/Services/FileSubAgentRunStore.cs) · [诊断](Services/SubAgentDiagnosticsService.cs) · [临时目录回收](Services/SubAgentTransientDirectoryGcService.cs)
