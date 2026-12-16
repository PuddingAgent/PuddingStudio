# PuddingMemoryEngineTests 代码地图

> 上级索引：[Tests](../../Tests/code_map.md) · 对应源码：[PuddingMemoryEngine](../PuddingMemoryEngine/code_map.md) · 定位：记忆库、FTS5 检索、潜意识召回与上下文压缩边界的进程内单元测试。

## 覆盖主题（测试文件位于本目录根下）

- **记忆库存储与初始化**：Library/Book/Chapter 持久化、存量表自愈、source MessageId/TurnId 透传与 ADR-029 契约
- **事实记忆与事件预处理**：`FactMemoryService` 写入监控与过滤、事件预处理与中文分词池（`JiebaSegmenterPool`）
- **上下文压缩与预算回归**：分段账本、压缩提交复核、压缩压力策略与 LLM 输入预算回归
