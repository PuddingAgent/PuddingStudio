# Chat 任务与工作流

| 入口 | 职责 |
| --- | --- |
| [项目上下文](ProjectContextDrawer.tsx) · [工作区设置](WorkspaceSettingsPopover.tsx) | 维护项目摘要、目标、命令、红线及生效文档，按工作区权限保存 |
| [协作剧本](StudioTasks.tsx) · [交接卡](NodeConversation.tsx) | 选择内置流程、预览分工，核查节点交付和下一步 |
| [StudioContext.tsx](StudioContext.tsx) · [useStudioState.ts](useStudioState.ts) · [useTaskCatalog.ts](useTaskCatalog.ts) | 会话和工作区范围、运行选择、任务筛选、已加载页和详情返回位置 |
| [共享目录](../../../components/tasks/useTaskCatalog.ts) · [分页校验](../../../components/tasks/taskListPagination.ts) | 看板和列表从同一服务端查询读取四列与当前、已结束、全部计数，按游标续页。搜索不遍历后续页 |
| [StudioWorkspace.tsx](StudioWorkspace.tsx) · [useStudioTabs.ts](useStudioTabs.ts) · [tabModel.ts](tabModel.ts) | 单行标签、会话路由与关闭恢复。任务编辑按单复用，新建草稿可并存，批量关闭逐一确认。另有 `git-diff`（单预览标签复用/固定）与 `github-item` 详情标签页 |
| [useStudioPanels.ts](useStudioPanels.ts) · [useNarrow.ts](useNarrow.ts) | 智能体栏与文件抽屉共用[分隔条](../components/SidePanelResizer.tsx)。停靠时为对话保留至少 360px，窄屏及浮层隐藏手柄，窗口缩放不覆盖偏好 |
| [FileDrawer.tsx](FileDrawer.tsx) · [ResourceView.tsx](ResourceView.tsx) · [StudioContextManager.tsx](StudioContextManager.tsx) | 按目录加载和筛选，单击并排预览、双击打开资源标签。[快速查找](../../../components/GlobalSearch/SearchPanel.tsx)与文件树共用副栏，仅文件可升为资源标签。引用按对话隔离，建单只预填草稿 |
| [文件抽屉](FileDrawer.tsx) · [任务详情](TaskRoomHeader.tsx) | 文件和 [Git 控制台](../../../components/git/GitConsolePanel.tsx)在同一抽屉内切换（窄栏纯列表导航，点击在中央开 Diff/GitHub 标签页，≥680px 或全屏自动切换 Master-Detail 双栏）。任务直达锁定交付并展示关联 GitHub Issue/PR |
| [TaskInbox.tsx](TaskInbox.tsx) · [useTaskInbox.ts](../../../components/tasks/useTaskInbox.ts) | [选择题卡](../../../components/tasks/ConfirmationCard.tsx)携带原请求版本，阶段待审直达交付物。概述和交付物共用[六阶段项目室](../../../components/tasks/TaskStageRoom.tsx)，仅在对应待审阶段核对版本后允许决定 |
| [三栏工作台](../../workspace-tasks/index.tsx) · [taskProgress.ts](../../../components/tasks/taskProgress.ts) | 任务管理标签按需挂载嵌入工作台，列表支持连续审单、触底加载与独立标签页。Studio 保留搜索、目录分页、滚动位置和确认请求目标 |
| [TaskOwnerPanel.tsx](TaskOwnerPanel.tsx) · [TaskOwnerChat.tsx](TaskOwnerChat.tsx) · [会话适配](../client/taskChatClient.ts) | 直启回执指定会话，重开时核实指派或已回收的负责人，按任务作用域打开，禁止回退主会话。终态回合不再显示生成中 |
| [任务详情](TaskRoom.tsx) · [操作入口](TaskRoomHeader.tsx) | [工作台](StudioWorkspace.tsx)按需加载[任务看板](../../workspace-tasks/index.tsx)，编辑打开[创作台](EditTask.tsx)。详情不回引看板入口，整卡状态独立于选中的运行 |
| [负责人资料](TaskOwnerCard.tsx) · [结案操作](../../../components/TaskConclusionActions.tsx) | 负责人资料按需加载。验收、讨论结束、关闭与停止分开处理 |
| [任务工作节点](TaskWorkNode.tsx) | Studio 与[任务详情抽屉](../../workspace-tasks/TaskDetailsDrawer.tsx)共用。管理员可指定远程节点，清除时提交空值以恢复跟随智能体 |
| [TaskDelivery.tsx](TaskDelivery.tsx) · [discussionApi.ts](discussionApi.ts) | 概述与交付物共享[交付验收单](../../../components/tasks/DeliveryReceipt.tsx)，按签署引用预览测试与变更。候选与附件不影响验收 |
| [讨论](TaskDiscussion.tsx) · [图文编辑器](../../../components/markdown/PuddingMarkdownEditor.tsx) | 行内和展开共用插图队列。[讨论和附件](../../../components/tasks/TaskThread.tsx)与任务页共用。留言不派单，只有选定的行内提及可以邀请回答 |
| [执行记录](TaskRecords.tsx) · [作者资料](../../../components/tasks/TaskAuthor.tsx) | 协作绑定和活动筛选。[复制](../../../components/tasks/CopyIdentifier.tsx)默认取业务编号，技术信息可复制完整 ID |
| [TaskMarkdownEditor.tsx](TaskMarkdownEditor.tsx) · [taskMarkdown.ts](taskMarkdown.ts) | 工作流启动说明的 Markdown 编写与预览，讨论共用提及解析 |
| [NodeConversation.tsx](NodeConversation.tsx) | 选中运行及节点的对话与交接记录 |
| [StudioHeader.tsx](StudioHeader.tsx) · [WorkflowPending.tsx](WorkflowPending.tsx) | 任务切换、子代理和详情。侧栏下拉切换工作区，[设置弹层](WorkspaceSettingsPopover.tsx)直达当前工作区设置并提供外观、语言与账号操作。隐藏底部提醒后仍可从任务详情找回待办 |
| [StudioTasks.tsx](StudioTasks.tsx) | 新建默认选需求。可编辑主对话的[用户消息](../components/UserMessageBubble.tsx)通过[草稿入口](../components/MessageTaskContext.ts)打开同一个[任务编辑标签](EditTask.tsx)，确认前不提交。工作流独立预览、启动、审阅、回复和终止 |
| [FlowCard.tsx](FlowCard.tsx) · [WorkflowDock.tsx](WorkflowDock.tsx) | 按创建时间插入聊天的进度卡、独立于可见行的运行订阅和底部待办，详情复用右侧审阅面板 |
| [flowLayout.ts](flowLayout.ts) · [runState.ts](runState.ts) | 节点分层、并行分支合流和乱序快照合并 |
| [studio.less](studio.less) · [workspace.less](workspace.less) · [discussion.less](discussion.less) | 工作台布局、窄屏适配、深色主题和减少动效 |

工作流与任务沿用 [工作流接口](../../../services/platform/pipelineApi.ts)。对话内只展示当前会话的运行。侧栏打开任务详情不切换当前会话，查看节点不触发确认。
