# PuddingMemoryEngine.Core 代码地图

> 上级索引：[Source](../code_map.md) · L1 记忆处理，供执行层和存储层共用。

| 入口 | 用途 |
|---|---|
| [BookRegistry](BookRegistry.cs) | 标准书籍与别名解析 |
| [TranscriptIdentity](TranscriptIdentity.cs) | 读写转录行的回合与消息身份 |
| [MemoryContentHash](MemoryContentHash.cs) | 转录、分块和压缩共用的内容摘要 |
| [VectorSimilarity](VectorSimilarity.cs) | 向量编解码与相似度 |
| [Services](Services/) | 目录条目解析、事实写入端口与健康判定 |

仅引用 [PuddingCore](../PuddingCore/code_map.md)。数据库上下文与事务归 [L2 存储](../PuddingMemoryEngine/code_map.md)。
