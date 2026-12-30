# PuddingTaskActions 代码地图

> [Source](../code_map.md) · API 与 CLI 共用的任务和队员操作

- [任务操作](ManageTasksActionExecutor.cs) 处理看板操作参数、授权后的命令分发与返回值投影。
- [队员操作](ManageAgentsActionExecutor.cs) 共用任务队员与常驻智能体动作。
- 身份由调用方提供。运行时工具和 CLI Hub 保留各自的权限校验。
