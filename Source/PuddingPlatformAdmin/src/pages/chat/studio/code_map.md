# Chat 任务与工作流

| 入口 | 职责 |
| --- | --- |
| [StudioContext.tsx](StudioContext.tsx) · [useTaskCatalog.ts](useTaskCatalog.ts) | 会话和工作区范围、运行选择、任务筛选、已加载页和详情返回位置 |
| [共享目录](../../../components/tasks/useTaskCatalog.ts) · [分页校验](../../../components/tasks/taskListPagination.ts) | 看板和列表从同一服务端查询读取四列与当前、已结束、全部计数，按游标续页。搜索不遍历后续页 |
| [StudioWorkspace.tsx](StudioWorkspace.tsx) · [useStudioTabs.ts](useStudioTabs.ts) · [tabModel.ts](tabModel.ts) | 单行标签、会话路由、关闭恢复和可见项选择 |
| [TaskInbox.tsx](TaskInbox.tsx) · [useTaskInbox.ts](../../../components/tasks/useTaskInbox.ts) | 待我确认独立读取个人收件箱，[选择题卡](../../../components/tasks/ConfirmationCard.tsx)携带原请求版本，详情保持只读跳转 |
| [TaskTable.tsx](TaskTable.tsx) · [taskProgress.ts](../../../components/tasks/taskProgress.ts) | 任务看板、列表分页/触底加载、跨视图检索，以及已结束任务行内与批量勾选归档/删除（删除二次确认）。任务结案由任务状态决定，当前分区与执行者使用后端 executionView，统计未查全显示同步中 |
| [TaskRoom.tsx](TaskRoom.tsx) · [TaskRoomHeader.tsx](TaskRoomHeader.tsx) | 单卡状态、决策入口和五个页签。整卡执行者与状态独立于选中的运行。[结案操作](../../../components/TaskConclusionActions.tsx)分别处理验收、讨论结束、关闭与停止 |
| [TaskDelivery.tsx](TaskDelivery.tsx) · [discussionApi.ts](discussionApi.ts) | 概述与交付物共享[交付验收单](../../../components/tasks/DeliveryReceipt.tsx)，按签署引用预览测试与变更。候选与附件不影响验收 |
| [TaskDiscussion.tsx](TaskDiscussion.tsx) · [TaskRecords.tsx](TaskRecords.tsx) | [讨论和附件](../../../components/tasks/TaskThread.tsx)与工作区任务页共用，普通留言不派单。执行记录展示协作绑定，活动可按任务、指派、工作流与验收筛选 |
| [TaskMarkdownEditor.tsx](TaskMarkdownEditor.tsx) · [taskMarkdown.ts](taskMarkdown.ts) | 任务说明、验收和讨论的 Markdown 编写与预览，只有讨论中选定的行内提及可以邀请回答 |
| [NodeConversation.tsx](NodeConversation.tsx) | 选中运行及节点的对话与交接记录 |
| [StudioHeader.tsx](StudioHeader.tsx) · [WorkflowPending.tsx](WorkflowPending.tsx) | 任务切换、子代理、详情和工作空间操作。隐藏底部提醒后仍可从任务详情找回待办 |
| [StudioTasks.tsx](StudioTasks.tsx) | 创建任务、模板预览、启动、审阅、回复和二次确认终止本次工作流 |
| [FlowCard.tsx](FlowCard.tsx) · [WorkflowDock.tsx](WorkflowDock.tsx) | 按创建时间插入聊天的进度卡、独立于可见行的运行订阅和底部待办，详情复用右侧审阅面板 |
| [flowLayout.ts](flowLayout.ts) · [runState.ts](runState.ts) | 节点分层、并行分支合流和乱序快照合并 |
| [studio.less](studio.less) · [workspace.less](workspace.less) · [discussion.less](discussion.less) | 工作台布局、窄屏适配、深色主题和减少动效 |

工作流与任务沿用 [工作流接口](../../../services/platform/pipelineApi.ts)。对话内只展示当前会话的运行。侧栏打开任务详情不切换当前会话，查看节点不触发确认。
