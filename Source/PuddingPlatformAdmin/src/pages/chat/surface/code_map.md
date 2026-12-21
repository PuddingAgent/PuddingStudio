# 可嵌入对话视图

上级索引为 [Chat](../code_map.md)。[工程引用](../../../../tsconfig.chat.json) 限制依赖方向。视图只通过运行时公开入口访问会话能力，运行时只引用 [纯规则](../rules/index.ts) 和 React。

## 宿主接入

| 入口 | 约定 |
| --- | --- |
| [useChatSessionRuntime.ts](useChatSessionRuntime.ts) | 每个登录身份创建一个 `createChatSessionRuntime(userId, client)`，共享给所有窗口。退出或切换身份时调用旧实例的 `dispose()`，清除订阅、挂起请求和草稿。 |
| [types.ts](types.ts) | `ChatSurfaceBinding` 区分常驻与任务会话。任务必须绑定卡号。常驻智能体参与任务时仍选任务作用域。 |
| [session/liveSession.ts](session/liveSession.ts) | 每个实际会话维护一个游标、订阅、重连定时器和投影。关闭最后一个窗口时释放运行态，只在当前登录实例内保留未发草稿。 |
| [EmbeddedChatSurface.tsx](EmbeddedChatSurface.tsx) | 传入运行时、绑定、窗口名称、展示方式与消息列表。支持 full、modal、drawer 和 embedded。 |
| [SurfaceMessageList.tsx](../components/SurfaceMessageList.tsx) | 以 `ChatTurn` 复用原消息列表、单一视口和交付物预览。表单只回填当前草稿。按需传入绑定会话的压缩重试与全文展开回调。 |
| [AgentAvatarBadge.tsx](../components/AgentAvatarBadge.tsx) | 生命周期与连接状态独立，按自定义头像、角色插画、角色图标回退。 |

## 客户端契约

- 宿主实现 `ChatSessionClient<T>`。用户标识只参与本地合并，服务端从认证主体取所有者。指定会话 ID 的校验与未指定 ID 的解析分别合并。
- 对齐 [作用域接口](../../../../../PuddingChatScope/code_map.md)。客户端将 `ensure-scoped` 的快照映射为 `turns` 和可选的历史分页双字段 `older`，保留 `conversationId` 和 `snapshotCursor`。任务窗口不能回退到主会话。
- 传输适配器按序交付带会话标识和服务端序号的事件。断线时报告 HTTP 状态及业务码，释放函数只关闭本次订阅。重连由运行时负责，客户端不另开流。
- `project` 按传入的消息数组和帧返回新投影。完整保留工具、审批、计划与压缩数据。运行时在投影成功后才推进游标。历史页按时间升序返回。
- `command` 仅在服务器受理后完成，失败时拒绝 Promise。宿主负责图片上传、技能元数据和请求身份映射。只读、未解析或已关闭时，视图拿不到写操作。

## 展示扩展

- 顶栏、提示条、空状态、输入附加区分别由 `header`、`banner`、`empty`、`composerExtra` 提供。宿主可用 `IntentConsole` 插槽替换内置输入器。
- 快捷键匹配由宿主注入 `isSendShortcut`，只处理当前窗口内冒泡的键盘事件。工作流、诊断和全局快捷键仍由宿主装配。
- [双窗容器](EmbeddedChatSurface.test.tsx) 以注入客户端独立挂载常驻和任务窗口。[运行时测试](useChatSessionRuntime.test.tsx) 覆盖并发打开、释放、重取快照和撤权。[列表测试](../components/SurfaceMessageList.test.tsx) 覆盖真实卡片、表单和全文展开的窗口归属。
