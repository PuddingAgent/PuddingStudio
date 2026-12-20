# Chat 任务与工作流

| 入口 | 职责 |
| --- | --- |
| [StudioContext.tsx](StudioContext.tsx) · [useTaskCatalog.ts](useTaskCatalog.ts) | 会话和工作区范围、运行选择、任务筛选、已加载页和详情返回位置 |
| [taskListPagination.ts](taskListPagination.ts) | 看板和列表从同一服务端查询读取四列与当前、已结束、全部计数，按游标续页。搜索不遍历后续页 |
| [StudioWorkspace.tsx](StudioWorkspace.tsx) · [useStudioTabs.ts](useStudioTabs.ts) · [tabModel.ts](tabModel.ts) | 单行标签、会话路由、关闭恢复和可见项选择 |
| [TaskInbox.tsx](TaskInbox.tsx) · [useTaskInbox.ts](useTaskInbox.ts) | 待我处理独立读取个人收件箱，直接打开请求节点、本版交付或材料缺口 |
| [TaskTable.tsx](TaskTable.tsx) · [taskProgress.ts](taskProgress.ts) | 任务看板、列表分页/触底加载、跨视图检索，以及已结束任务行内与批量勾选归档/删除（删除二次确认）。任务结案由任务状态决定，当前分区与执行者使用后端 executionView，统计未查全显示同步中 |
| [TaskRoom.tsx](TaskRoom.tsx) · [TaskDiscussion.tsx](TaskDiscussion.tsx) · [discussionApi.ts](discussionApi.ts) | 任务讨论、执行、交付和活动。[结案操作](../../../components/TaskConclusionActions.tsx)分别处理验收、讨论结束、关闭与停止。普通留言不通知智能体，显式邀请只面向所选成员 |
| [TaskMarkdownEditor.tsx](TaskMarkdownEditor.tsx) · [taskMarkdown.ts](taskMarkdown.ts) | 任务说明、验收和讨论的 Markdown 编写与预览，只有讨论中选定的行内提及可以邀请回答 |
| [NodeConversation.tsx](NodeConversation.tsx) | 选中运行及节点的对话与交接记录 |
| [StudioHeader.tsx](StudioHeader.tsx) · [WorkflowPending.tsx](WorkflowPending.tsx) | 任务切换、子代理、详情和工作空间操作。隐藏底部提醒后仍可从任务详情找回待办 |
| [StudioTasks.tsx](StudioTasks.tsx) | 创建任务、模板预览、启动、审阅、回复和二次确认终止本次工作流 |
| [FlowCard.tsx](FlowCard.tsx) · [WorkflowDock.tsx](WorkflowDock.tsx) | 按创建时间插入聊天的进度卡、独立于可见行的运行订阅和底部待办，详情复用右侧审阅面板 |
| [flowLayout.ts](flowLayout.ts) · [runState.ts](runState.ts) | 节点分层、并行分支合流和乱序快照合并 |
| [studio.less](studio.less) · [workspace.less](workspace.less) · [discussion.less](discussion.less) | 工作台布局、窄屏适配、深色主题和减少动效 |

工作流与任务沿用 [工作流接口](../../../services/platform/pipelineApi.ts)。对话内只展示当前会话的运行。侧栏打开任务详情不切换当前会话，查看节点不触发确认。
