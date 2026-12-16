# PuddingFullTextIndexTests 代码地图

> 上级索引：[Tests](../../Tests/code_map.md) · 对应源码：[PuddingFullTextIndex](../PuddingFullTextIndex/code_map.md) · 定位：Lucene 全文索引引擎与供给协调的独立单元测试。

## 覆盖主题（全部测试位于本目录根下）

- **检索与分词**：Lucene 建索引、中文分词查询、分块索引与文档探针
- **局部维护与安全**：变更折叠、checkpoint 水位推进、mtime 重叠/时钟回拨、写入配额与完整性探针
- **供给与切换**：供给规划、跨进程租约、索引目录安全切换与回归门禁
- **组件边界**：独立程序集引用方向与隔离断言
