# PuddingSshTests 代码地图

> 上级索引：[Tests](../../Tests/code_map.md) · 对应源码：[PuddingSsh](../PuddingSsh/code_map.md) · 定位：SSH 远程执行与 SFTP 传输叶子组件的独立单元测试（仅引用目标组件，含假传输故障矩阵与 OpenSSH 夹具）。

| 路径 | 覆盖领域 |
|------|----------|
| [Fixtures/](Fixtures/) | 真实 OpenSSH `known_hosts` 等测试夹具资源 |
| [ComponentBoundaryTests.cs](ComponentBoundaryTests.cs) | 组件程序集依赖闭包（仅 BCL + `SSH.NET`）守卫与变异取红 |
| 根目录 `*Tests.cs` | `known_hosts`/pin 验证、POSIX 命令封装与限额校验、错误分类与退出完整性、有界双流采集、协调器故障矩阵、资源租约/身份所有权与 SFTP 传输测试 |
