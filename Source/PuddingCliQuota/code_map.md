# PuddingCliQuota 代码地图

> 上级索引：[Source](../code_map.md) · 定位：CLI 额度查询零依赖叶子组件（本期支持 `agy` / `antigravity`），`AllowedProjectReferences = __none__` 编译期强制禁止反向引用。

## 文件入口

| 文件 | 职责 | 关键符号 |
|------|------|----------|
| [CliQuotaContracts.cs](CliQuotaContracts.cs) | 额度快照契约、窗口项/模型组、子进程与定位端口、TTL 配置 | `ICliQuotaService` · `CliQuotaSnapshot` · `CliQuotaOptions` |
| [AgyUsageParser.cs](AgyUsageParser.cs) | `agy usage` 4 列 tab 分隔纯函数解析（含 `disabled` 与格式校验） | `AgyUsageParser.Parse` |
| [CliQuotaProcessSupport.cs](CliQuotaProcessSupport.cs) | 本机 `agy` 定位与带超时/进程树回收的子进程执行器 | `DefaultAgyExecutableLocator` · `ProcessCliUsageCommandRunner` |
| [CliQuotaService.cs](CliQuotaService.cs) | 60–300s 内存缓存、并发合流、非阻塞读缓存与失败不伪造查询 | `CliQuotaService` |

## 关键不变量

- **失败不伪造**：未安装、超时、非零退出或解析失败一律返回 `IsAvailable = false` 且 `Groups = []`，绝不用 `0%` 冒充失败；`disabled` 窗口保留 `IsDisabled = true` 且 `RemainingPercent = null`。
- **读缓存不阻塞**：`TryGetCachedQuota` 同步只读内存缓存，命中且未过期才返回，绝不拉起子进程。
- **单向叶子边界**：零 `<ProjectReference>` 与零 `<PackageReference>`，由 MSBuild `PUDDING001` 与单元测试双重守卫。
