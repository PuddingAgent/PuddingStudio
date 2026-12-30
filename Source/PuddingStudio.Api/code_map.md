# PuddingStudio.Api 代码地图

> [Source](../code_map.md) · Studio API、渠道端点、浏览器桥与实时桌面会话

- [模块入口](StudioApiModule.cs) 注册 MVC 应用部件和请求级服务。应用服务在 [Platform](../PuddingPlatform/Services/code_map.md) 内访问数据库。
- [装配扩展](Modules/) 绑定渠道接入、消息提交检查和实时桌面会话。
- [节点管理](Controllers/DistributedNodesController.cs) 在列表与推送中复核工作区权限。写入操作保留管理员授权与审计。
- [子代理池](Controllers/SubAgentPoolAdminController.cs) 由应用服务读取持久状态，休眠和销毁经过池实例。
- [渠道入口](Connectors/) 连接飞书、钉钉与 Slack。通用传输见 [Connectors](../Pudding.Connectors/code_map.md)。
- [浏览器桥](BrowserBridge/code_map.md) 和 [实时桌面](RealtimeDesktop/code_map.md) 承载桌面传输和会话。
- [常驻技能](Controllers/ResidentSkillsController.cs) 通过 [文件服务端口](Services/IResidentSkillFiles.cs) 获取星标投影。
