# PuddingVectorIndex 代码地图

> 上级索引：[Source](../code_map.md) · 定位：纯逻辑内存向量索引叶子组件（`ProjectReference=0`、`PackageReference=0`），通过 `IEmbeddingProvider` 端口外部喂入向量，不解析配置、不持密钥、不直连 HTTP。

## 核心文件

| 路径 | 用途 | 关键约束 |
|------|------|----------|
| [EmbeddingContracts.cs](EmbeddingContracts.cs) | `EmbeddingRoute`（`provider/model`）、`EmbeddingModelInfo` 与唯一外部端口 `IEmbeddingProvider` | 独立于记忆域旧 `IEmbeddingService` |
| [VectorMath.cs](VectorMath.cs) | `Dot` / `Norm` / `Cosine` / `Normalize` | `double` 累加；维度不符或零向量直接抛错，不静默截断 |
| [VectorIndexEntry.cs](VectorIndexEntry.cs) · [InMemoryVectorIndex.cs](InMemoryVectorIndex.cs) | 浮点向量条目与内存暴力余弦检索 | 降序排序，同分按 `id` 序数打破平局保证可复现 |
| [VectorQuantization.cs](VectorQuantization.cs) · [QuantizedVectorEntry.cs](QuantizedVectorEntry.cs) · [QuantizedVectorMath.cs](QuantizedVectorMath.cs) · [QuantizedInMemoryVectorIndex.cs](QuantizedInMemoryVectorIndex.cs) | 对称 absmax `int8` 量化与就地扫描有界 top-k | 误差界 `|x - x'| ≤ scale/2`；默认关闭，与浮点索引并存 |
| [VectorIndexBuilder.cs](VectorIndexBuilder.cs) · [VectorTierFilter.cs](VectorTierFilter.cs) | 批量构建与嵌入前分层过滤 | `TierFilter` 在嵌入前过滤；区分「输入真空」与「被过滤为空」 |
