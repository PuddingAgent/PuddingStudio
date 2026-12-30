# PuddingTools.TextPatch 代码地图

[上级索引](../code_map.md) · [工程](PuddingTools.TextPatch.csproj) · [独立测试](../../Tests/Pudding.Retrieval.Tests/PuddingTools.TextPatch/)

L1 纯文本算法，仅依赖 BCL。输入由调用方读取，输出由调用方决定预览或写入。路径是补丁中的文本，解析不会访问工作区。

## 入口

- [WorkspaceTextPatch.Prepare](WorkspaceTextPatch.cs) 校验单文件约束，返回路径与文本变换。节点控制面在执行文本补丁时调用。
- [UnifiedDiffParser 与 UnifiedDiffApplier](UnifiedDiff.cs) 保留多文件解析、逐段匹配、失败原因和换行符处理。本地批处理直接使用这两个入口。
- [CodexPatchTranslator](CodexPatchTranslator.cs) 把更新文件指令转成统一差异格式，由解析器按补丁头选择。
- [TextReplacement](TextReplacement.cs) 生成候选、校验换行边界，按源坐标倒序替换。CSS 归一化按扩展名选择。
- [SimpleLineDiff](SimpleLineDiff.cs) 渲染预览，显示截断不影响待写入内容。

## 调用边界

- [本地工具](../PuddingRuntime/Tools/BuiltIns/Files/FilePatchTool.cs) 使用[共享参数](../PuddingTools.Contracts/FilePatchArgs.cs)，保留操作排序、路径检查、严格 UTF-8、审计、预览和提交。
- [节点控制面](../PuddingNode.Control/RemoteNode.cs) 通过现有读写端口操作工作区，预览只读取。
- [远程工具路由](../PuddingTools.Routing/RemoteToolRouter.cs) 校验参数后通过节点端口提交补丁文本和预览选项。
