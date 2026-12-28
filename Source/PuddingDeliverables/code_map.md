# PuddingDeliverables 代码地图

[上级地图](../code_map.md) · [工程](PuddingDeliverables.csproj) · [组件测试](../../Tests/Pudding.Components.Tests/PuddingDeliverables/)

本组件只依赖 .NET 基础类库，不读取工作区配置，不访问网络和数据库。调用方负责鉴权、路径校验和文件句柄复核。

| 入口 | 约束 |
|---|---|
| [DeliverableMediaCatalog](DeliverableMediaCatalog.cs) | 分类、MIME 与内联候选。图片另验尺寸和真实类型，其他内联格式必须匹配文件头 |
| [DeliverableLimits](DeliverableLimits.cs) | 下载、文档预览和打包的预算 |
| [OoxmlTextExtractor](OoxmlTextExtractor.cs) · [工作簿](OoxmlTextExtractor.Workbook.cs) | 只读指定 XML，限制真实解压量、输出和耗时。流归调用方所有 |
| [DeliverablePathExtractor](DeliverablePathExtractor.cs) | 生成未经授权的本地候选路径与外链，外链不参与打包 |
| [DeliverableZipPreview](DeliverableZipPreview.cs) | 只读取 ZIP 目录元数据，名称仅供展示，不打开条目。流归调用方所有 |
| [DeliverableZipBuilder](DeliverableZipBuilder.cs) | 先检查全部条目，再按预检大小写入 UTF-8 ZIP。只读端口每次返回新流，输出流保持打开 |
