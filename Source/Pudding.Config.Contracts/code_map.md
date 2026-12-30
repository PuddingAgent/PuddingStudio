# Pudding.Config.Contracts

[上级索引](../code_map.md) · [工程](Pudding.Config.Contracts.csproj)

- [PuddingSystemConfig.cs](PuddingSystemConfig.cs) 定义 system.json 根与全部嵌套字段，供两个启动器和 Core 使用同一套默认值。读取、写入和验证由调用方负责。
- [PuddingDataPaths.cs](PuddingDataPaths.cs) 按数据根计算路径，不加载宿主。
- 命名空间为 `PuddingCode.Configuration`。编译期禁止工程和包引用。
