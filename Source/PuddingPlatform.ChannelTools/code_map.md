# PuddingPlatform.ChannelTools 代码地图

[Source](../code_map.md) · [程序集和引用边界](PuddingPlatform.ChannelTools.csproj) · [平台持久层](../PuddingPlatform.Persistence/code_map.md)

提供渠道工具、回复记录和消息投影。L4 只依赖下层组件，宿主负责跨模块装配。

## 入口

- [发送工作区文件](Services/MessageGateway/Tools/SendFileTool.cs)校验命令归属和素材来源，[飞书投影](Services/MessageGateway/FeishuFileProjection.cs)使用稳定消息标识。
- [Slack 成员查询](Services/MessageGateway/Tools/SlackLookupMemberTool.cs)在当前可信渠道范围内解析成员。
- [钉钉历史](Services/MessageGateway/DingTalkHistory.cs)查询终态与回复，[回复日志](Services/MessageGateway/DingTalkReplyJournal.cs)按企业、会话和消息去重。
