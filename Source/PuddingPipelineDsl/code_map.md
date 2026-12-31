# PuddingPipelineDsl 代码地图

> [仓库代码地图](../../code_map.md) · 任务流水线多语言表达与 IR v3 编译器，支持 JSON、YAML、C# Fluent Builder 与声明式 JS。

| 路径 | 用途 | 关键约束 |
|------|------|----------|
| [PipelineDslModels.cs](PipelineDslModels.cs) | 不可变 JSON IR v3.1 模型，定义工作流节点及其出口与执行策略 | 仅引用 `PuddingPipelinePolicy.Contracts` 与 `PuddingWorkspaceIsolation.Contracts` |
| [PipelineYamlConverter.cs](PipelineYamlConverter.cs) | 零依赖 YAML ⇄ JSON IR 双向转换器 | — |
| [PipelinePortCatalog.cs](PipelinePortCatalog.cs) · [PipelineComponentCatalog.cs](PipelineComponentCatalog.cs) | 按节点配置解析端口、阈值，查询组件输入和结构化输出字段 | 校验器和目录消费者共用同一份端口定义 |
| [PipelineTemplateRenderer.cs](PipelineTemplateRenderer.cs) | 读取输入及上游 JSON，渲染模板和求值条件 | 条件仅允许受支持的路径、字面量和运算符 |
| [PipelineWorkflowCall.cs](PipelineWorkflowCall.cs) | 校验子工作流调用并按输入数组展开工作项 | 模板由定义指定，上游输出只提供工作项 |
| [CollaborationPlaybooks.cs](CollaborationPlaybooks.cs) | 三套内置协作剧本 | 单人交付、独立验收与并行汇合 |
| [PipelineGraphBuilder.cs](PipelineGraphBuilder.cs) | C# Fluent Builder SDK 与 `PipelineBuiltinTemplates` 内置模板 | 支持 Issue 修复、测试、审查、提交和主代理单步处理 |
| [DeclarativeJsPipelineCompiler.cs](DeclarativeJsPipelineCompiler.cs) | 零 `eval` 声明式 YAML/JSON/JS 工作流编译器与前向 DAG 环路 / 有限回退边校验器 | 严禁宿主进程内动态执行不可信脚本；单元测试见 `Tests/Pudding.Components.Tests/PuddingPipelineDsl/` |
