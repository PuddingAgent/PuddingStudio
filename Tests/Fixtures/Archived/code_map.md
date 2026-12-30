# 归档测试夹具

[测试入口](../../code_map.md) · 这里保留已有行为样本及其独立编译边界。生产项目不能引用这些工程或程序集。恢复为产品组件前需重新验证并完成接入。

| 回归范围 | 实现 | 专用契约 |
|---|---|---|
| 授权与审批 | [Authorization](PuddingAuthorization/code_map.md) | [契约](PuddingAuthorization.Contracts/code_map.md) |
| 能力目录 | [CapabilityCatalog](PuddingCapabilityCatalog/code_map.md) | [契约](PuddingCapabilityCatalog.Contracts/code_map.md) |
| 上下文构建 | [Context](PuddingContext/code_map.md) | [契约](PuddingContext.Contracts/code_map.md) |
| MCP 生命周期 | [Mcp](PuddingMcp/code_map.md) | [契约](PuddingMcp.Contracts/code_map.md) |
| 只读工具目录 | [Tools](PuddingTools/code_map.md) | 复用[生产工具契约](../../../Source/PuddingTools.Contracts/code_map.md) |
| PDF 文本抽取 | [Finance.Documents](PuddingFinance.Documents/code_map.md) | 工程内定义 |
| 记忆图 | [MemoryGraph](PuddingMemoryGraph/code_map.md) | 工程内定义 |

[组件套件](../../Pudding.Components.Tests/code_map.md) 覆盖前六项，[检索套件](../../Pudding.Retrieval.Tests/code_map.md) 覆盖记忆图。项目登记在主解的测试夹具目录。
