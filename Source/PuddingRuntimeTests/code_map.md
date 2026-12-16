# PuddingRuntimeTests 代码地图

> 上级索引：[Tests](../../Tests/code_map.md) · 对应源码：[PuddingRuntime](../PuddingRuntime/code_map.md) · 定位：Agent 运行时进程内单元测试套件。

| 目录 | 覆盖领域 |
|------|----------|
| [Services/](Services/) | AgentExecution Buffered/Streaming 主循环、AgentLoop Hook 与护栏、上下文管线与压缩、LLM 调用、子代理、插件与记忆维护测试 |
| [Tools/](Tools/) | 内置工具、工具注册与曝光预算、自动审批命令防火墙与分类器/LLM 审批测试 |
| [Classification/](Classification/) · [Operators/](Operators/) | 规则分类器、仲裁管线、临时完全访问授权与判定/评分算子测试 |
| [Architecture/](Architecture/) · [Diagnostics/](Diagnostics/) | 架构边界守卫与运行时诊断测试 |
