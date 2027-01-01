import { formatTaskDisplayKey } from '@/components/tasks/taskNumber';
import { TASK_STATUS_LABELS as taskStatusNames } from '@/services/platform/taskStatus';
import { useViewportMode } from '@/hooks/useViewportMode';
import { ResponsiveModal as Modal } from '@/components/ResponsiveOverlay';
import { DispatchSettings } from './DispatchSettings';
import type { Studio } from '../chat/studio/StudioContext';
import { openRequest, TaskInbox } from '../chat/studio/TaskInbox';
import { type TaskEntry, taskFilters } from '@/utils/taskNavigation';
import { errorContent } from '@/components/RecoveryMessage';
import {
  ApiOutlined,
  ArrowLeftOutlined,
  BugOutlined,
  ControlOutlined,
  PlusOutlined,
  ReloadOutlined,
} from '@ant-design/icons';
import FeedbackList from '@/components/feedback/FeedbackList';
import { needsTriage } from '@/components/tasks/feedbackQueues';
import { canDevelop, workspaceRoleFor } from '@/contracts/workspaceRole';
import { WorkspaceAccessGuard } from '@/components/WorkspaceAccessGuard';
import { isReadOnlyWorkspaceAccess } from '@/utils/workspaceNavigation';
import {
  Alert,
  App,
  Button,
  Dropdown,
  Select,
  Space,
  Spin,
  Tag,
  Tooltip,
} from 'antd';
import React, { useCallback, useMemo, useState } from 'react';
import { getTask, type WorkspaceWithPermDto } from '@/services/platform/api';
import type { TaskPipelineRunRecord } from '@/services/platform/pipelineTypes';
import { TaskNumbersContext } from '@/components/tasks/useTaskNumbers';
import { AgentTaskSidebar } from './AgentTaskSidebar';
import { TaskInboxSummary } from './TaskInboxSummary';
import { type InboxReview, useTaskInbox } from '@/components/tasks/useTaskInbox';
import { useTaskDag } from '@/components/tasks/useTaskDag';
import { TaskDagContext } from './TaskDagContext';
import { preferredTaskView, rememberTaskView, useTaskCatalog } from '@/components/tasks/useTaskCatalog';
import { useTaskOverview } from '@/components/tasks/useTaskOverview';
import { groups, latestTaskRuns } from '@/components/tasks/taskProgress';
import { catalogSummary, clearTaskFilters, hasFilters } from '@/components/tasks/TaskCatalogControls';
import { SchedulerDrawer } from './SchedulerDrawer';
import { useTaskBoardStyles } from './styles';
import { TaskBoard } from './TaskBoard';
import { AssignmentModal, MarkFailedModal } from './TaskCommandDialogs';
import { TaskSectionTabs, type TopSection } from './TaskSectionTabs';
import { useWorkbenchDefects } from './useWorkbenchDefects';
import { TaskViewToolbar, type WorkbenchView } from './TaskViewToolbar';
import { useTaskBatchActions } from './useTaskBatchActions';
import { useTaskCommands } from './useTaskCommands';
import { useTaskSync } from './useTaskSync';
import { useTaskWorkspace } from './useTaskWorkspace';
import { TaskDetailsDrawer } from './TaskDetailsDrawer';
import type { TaskEditorSeed } from '@/components/tasks/TaskEditorWorkspace';
import { TaskEditorDrawer } from './TaskEditorDrawer';
import { TaskPipelineView } from './TaskPipelineView';
import { TaskList } from './TaskList';
import { DefectWorkbenchView } from './DefectWorkbenchView';
import { QuickBugModal } from './QuickBugModal';
import { kindNames, type ListFilter } from './workbench';
import { WorkflowEventsHubView } from './WorkflowEventsHubView';
import { WorkflowLaunchDrawer } from './WorkflowLaunchDrawer';
import { WorkspaceSchedulesView } from './WorkspaceSchedulesView';
import { WorkflowStudioView } from '@/components/pipeline/WorkflowStudioView';
import type { TaskBoardBucket, TaskDto } from './types';

const QuickSettingsModal = React.lazy(() => import('@/components/QuickSettings/QuickSettingsModal'));
const TaskDagView = React.lazy(() => process.env.NODE_ENV === 'test'
  ? Promise.resolve(require('./TaskDagView') as typeof import('./TaskDagView'))
  : import('./TaskDagView'));
const emptyTasks: TaskDto[] = [];

export { AssignmentModal, TaskEditorDrawer };
export { TaskChecklist, TaskConversion } from './TaskReviewTools';
export { TaskConflictDetails } from './TaskConflicts';
export { StudioSubtasks } from './Subtasks';

export interface WorkspaceTasksPanelProps {
  /** Reuse the tab's search, loaded pages and request targets across detail navigation. */
  studio?: Studio;
  initialEntry?: TaskEntry;
  workspaceId: string;
  /** 嵌入在 TaskBoardModal 内时去掉多余外框，由外层 Modal 承载统一高度。 */
  embedded?: boolean;
  /** 独立全屏页面模式（/workflows），启用单层整合顶栏与返回对话入口。 */
  standalone?: boolean;
  /** 只读权限模式（可由 WorkspaceAccessGuard 透传，缺省按 workspace.currentUserAccessLevel 推导）。 */
  readOnly?: boolean;
  workspaces?: WorkspaceWithPermDto[];
  onWorkspaceChange?: (workspaceId: string) => void;
  onBackToChat?: () => void;
}

/** 任务与 Workflow 统一工作台主体（可复用组件，支持独立全屏页与嵌入模式）。 */
export function WorkspaceTasksPanel(props: WorkspaceTasksPanelProps) {
  return <WorkspaceTaskViews key={JSON.stringify([props.workspaceId, props.initialEntry])} {...props} />;
}

function WorkspaceTaskViews({
  studio,
  workspaceId,
  initialEntry,
  embedded = false,
  standalone = false,
  readOnly,
  workspaces = [],
  onWorkspaceChange,
  onBackToChat,
}: WorkspaceTasksPanelProps) {
  const mobile = useViewportMode() === 'mobile';
  const { message } = App.useApp();
  const { styles, cx } = useTaskBoardStyles();

  const [topSection, setTopSection] = useState<TopSection>(
    initialEntry === 'studio'
      ? 'studio'
      : initialEntry === 'schedules'
        ? 'schedules'
        : 'runs',
  );
  const [pipeline, setPipeline] = useState(false);
  const [list, setList] = useState<ListFilter>({});
  const browsing = topSection === 'runs' && !pipeline;
  const initialFilters = initialEntry === 'pending' || initialEntry === 'running'
    ? taskFilters[initialEntry] : undefined;
  const initialView = initialEntry === 'board' ? '任务看板' : initialFilters ? '列表' : preferredTaskView(workspaceId);
  const local = useTaskCatalog(workspaceId, !studio && topSection !== 'defects' && topSection !== 'triage', initialView, browsing, initialFilters);
  const state = studio ?? local;
  const { catalog, filters, setFilters, taskView, setTaskView, setScope, reloadTasks } = state;
  const { page } = catalog;
  const [runs, setRuns] = useState<TaskPipelineRunRecord[]>([]);
  const [revision, setRevision] = useState(0);
  const localError = useTaskOverview(workspaceId, browsing && !studio, revision, setRuns);
  const overviewError = studio?.overviewError ?? localError;
  const taskRuns = studio?.snapshots ?? runs;
  const latest = useMemo(() => latestTaskRuns(taskRuns), [taskRuns]);
  const requests = useTaskInbox(workspaceId);
  const summary = catalogSummary(catalog, overviewError);
  const { complete, boardCount } = summary;
  const retry = () => {
    requests.retry();
    studio?.refresh();
    reloadTasks();
    setRevision(n => n + 1);
  };
  const showList = (boardBucket?: TaskBoardBucket) => {
    setList({});
    if (boardBucket) setFilters({ ...filters, boardBucket });
    else clearTaskFilters(state);
    setTaskView('列表');
    setScope('active');
  };
  const [studioGraphId, setStudioGraphId] = useState<string | null>(null);
  const [focusRunId, setFocusRunId] = useState<string | null>(null);
  const [launchOpen, setLaunchOpen] = useState(false);
  const [parent, setParent] = useState<string>();
  const { workspace, agents, accessDenied, loadingWorkspace, agentNameMap } = useTaskWorkspace(workspaceId);
  const sync = useTaskSync(workspaceId, state);
  const {
    selectedTask, setSelectedTask, dagRevision, throttleRevision,
    refreshList, refreshDag, handleSaved, handleDeleted,
  } = sync;
  const dagEnabled = (browsing || requests.rows.length > 0) && !loadingWorkspace && !accessDenied;
  const dag = useTaskDag(workspaceId, dagEnabled, dagRevision + revision);
  // Only enrich identity. A newer catalog version must never replace an inbox review's version.
  const inboxRows = useMemo(() => {
    if (!requests.rows.length) return requests.rows;
    const visible = new Map(page?.items.map(item => [item.taskId, item]));
    return requests.rows.map(row => {
      const item = visible.get(row.taskId);
      const node = dag.nodes.get(row.taskId);
      return {
        displayKey: item?.displayKey ?? node?.displayKey,
        taskNumber: item?.taskNumber ?? node?.taskNumber,
        subtaskNumber: item?.subtaskNumber ?? node?.subtaskNumber,
        ...row,
      };
    });
  }, [requests.rows, page, dag.nodes]);
  const inbox = { ...requests, rows: inboxRows };
  const openDetails = useCallback((task: TaskDto, review?: InboxReview) => {
    if (!studio) return setSelectedTask(task, review);
    if (review) return openRequest(studio, task, review);
    studio.open('details', task);
  }, [studio, setSelectedTask]);
  const catalogVisible = browsing && taskView !== 'DAG 流程图';
  const switchView = (view: WorkbenchView, parentId?: string) => {
    setPipeline(false);
    if ((view === '列表' || view === '表格') && taskView === '任务看板') setScope('active');
    if (view === '任务看板' && filters.boardBucket) setFilters({ ...filters, boardBucket: undefined });
    if (view === 'DAG 流程图') setParent(parentId);
    rememberTaskView(workspaceId, view);
    setTaskView(view);
  };

  const [pipelineFocusTask, setPipelineFocusTask] = useState<TaskDto | null>(
    null,
  );
  const [editorOpen, setEditorOpen] = useState(false);
  const [seed, setSeed] = useState<TaskEditorSeed>();
  const [editingTask, setEditingTask] = useState<TaskDto | null>(null);
  const [policiesOpen, setPoliciesOpen] = useState(false);
  const [schedulerOpen, setSchedulerOpen] = useState(false);
  const [quickSettingsOpen, setQuickSettingsOpen] = useState(false);
  // Close the detail Modal before opening the editor Drawer and restore it on save/cancel.
  const returnToDetailsRef = React.useRef<{ task: TaskDto; review?: typeof sync.review } | null>(null);
  const onEdit = useCallback((task: TaskDto) => {
    if (studio) return studio.openTaskEditor(task);
    setSeed(undefined);
    if (selectedTask?.taskId === task.taskId) {
      returnToDetailsRef.current = { task: selectedTask, review: sync.review };
      setSelectedTask(null);
    } else if (selectedTask) {
      returnToDetailsRef.current = null;
      setSelectedTask(null);
    } else {
      returnToDetailsRef.current = null;
    }
    setEditingTask(task);
    setEditorOpen(true);
  }, [studio, selectedTask, setSelectedTask, sync.review]);
  const closeEditor = useCallback(() => {
    setEditorOpen(false);
    const restore = returnToDetailsRef.current;
    returnToDetailsRef.current = null;
    if (restore) {
      const latestTask =
        page?.items.find(
          (item) => item.taskId === restore.task.taskId && item.version >= restore.task.version,
        ) ?? restore.task;
      setSelectedTask(latestTask, restore.review);
    }
  }, [page?.items, setSelectedTask]);
  const { actions, assignment, markFailed } = useTaskCommands(workspaceId, {
    ...sync,
    setSelectedTask: (task, review) => task ? openDetails(task, review) : setSelectedTask(null),
  }, onEdit);
  const { handleBatchRemove, handleBatchStatus } = useTaskBatchActions(workspaceId, sync, reloadTasks);

  const role = workspaceRoleFor(workspace ?? {});
  const isReadOnly = !!readOnly || !!studio?.readOnly || (workspace?.currentUserRole
    ? !canDevelop(role) : isReadOnlyWorkspaceAccess(workspace?.currentUserAccessLevel));
  const {
    workspaceModules, openDefectCount, quickBugOpen, quickBugSeverity, openQuickBug, closeQuickBug,
    defectItems, defectsFailed, retryDefects, triageCount,
  } = useWorkbenchDefects(workspaceId, state, topSection, isReadOnly);

  const taskNumbers = useMemo(() => {
    const tasks = new Map((defectItems ?? page?.items)?.map(item => [item.taskId, item]));
    if (pipelineFocusTask?.workspaceId === workspaceId) tasks.set(pipelineFocusTask.taskId, pipelineFocusTask);
    return { workspace: workspaceId, tasks, nodes: dagEnabled ? dag.nodes : undefined };
  }, [workspaceId, defectItems, page?.items, pipelineFocusTask, dagEnabled, dag.nodes]);

  const handleJumpToTask = useCallback(
    async (taskId: string) => {
      try {
        const task = await getTask(workspaceId, taskId);
        openDetails(task);
      } catch (error) {
        message.error(errorContent(error, '加载任务详情失败'));
      }
    },
    [workspaceId, message, openDetails],
  );

  if (loadingWorkspace) {
    return (
      <div
        className={cx(styles.panel, !embedded && styles.panelEmbedded)}
        style={{ alignItems: 'center', justifyContent: 'center', minHeight: 360 }}
      >
        <Spin size="large" />
      </div>
    );
  }

  if (accessDenied) {
    return (
      <WorkspaceAccessGuard
        requestedWorkspaceId={workspaceId}
        workspaces={workspaces.filter((w) => w.workspaceId !== workspaceId)}
        workspacesLoading={false}
        onSelectWorkspace={(ws) => {
          onWorkspaceChange?.(ws.workspaceId);
        }}
      >
        {null}
      </WorkspaceAccessGuard>
    );
  }

  const createFrom = (input: TaskEditorSeed) => {
    if (isReadOnly) return;
    if (studio) return studio.openTaskEditor(null, input);
    returnToDetailsRef.current = null;
    setSeed(input);
    setEditingTask(null);
    setEditorOpen(true);
  };

  const openNewTask = (kind?: TaskDto['workItemKind']) => {
    const fromList = browsing && taskView === '列表' ? list : {};
    createFrom({ defaults: { workItemKind: kind ?? fromList.kind ?? 'task',
      moduleId: fromList.moduleId ?? undefined, milestoneId: fromList.milestoneId ?? undefined } });
  };

  const renderDetails = (navigate?: (delta: -1 | 1) => void) => !studio && selectedTask && (
      <TaskDetailsDrawer
        readOnly={isReadOnly}
        agents={agents}
        navigate={navigate}
        onRelated={openDetails}
        open
        workspaceId={workspaceId}
        task={selectedTask}
        review={sync.review}
        onRefreshReview={() => {
          sync.clearReview();
          inbox.retry();
          refreshList();
        }}
        onClose={() => setSelectedTask(null)}
        onEdit={onEdit}
        onOpenPipeline={(task) => {
          setSelectedTask(null);
          setPipelineFocusTask(task);
          setTopSection('runs');
          setPipeline(true);
        }}
        onRunNow={actions.onRunNow}
        onDeleted={handleDeleted}
        onChanged={handleSaved}
      />
  );

  return (
    <div
      data-testid="tasks-panel-column"
      className={cx(
        styles.panel,
        !embedded && !standalone && styles.panelEmbedded,
      )}
      style={standalone ? { height: '100%' } : undefined}
    >
      <TaskNumbersContext.Provider value={taskNumbers}>
      {/* ── 单层整合顶栏：返回对话 + 工作区 + 主工作区切换 + 全局动作 ────── */}
      <div className={styles.header}>
        <div className={styles.headerLeft}>
          {onBackToChat && (
            <Button
              size="small"
              icon={<ArrowLeftOutlined />}
              onClick={onBackToChat}
              aria-label="返回对话"
              data-testid="workflows-back-to-chat"
            >
              {!mobile && '返回对话'}
            </Button>
          )}
          {standalone && workspaces.length > 0 && onWorkspaceChange ? (
            <Select
              size="small"
              value={workspaceId}
              aria-label="选择工作区"
              style={mobile ? undefined : { minWidth: 140 }}
              onChange={onWorkspaceChange}
              options={workspaces.map((w) => ({
                value: w.workspaceId,
                label: w.name || w.workspaceId,
              }))}
            />
          ) : (
            <>
              <span className={styles.headerTitle}>
                {workspace?.name ?? workspaceId}
              </span>
              <span className={styles.workspacePill}>{workspaceId}</span>
            </>
          )}
          <TaskSectionTabs
            topSection={topSection}
            standalone={standalone}
            openDefectCount={openDefectCount}
            triageCount={!isReadOnly && canDevelop(role) ? triageCount : undefined}
            onChange={setTopSection}
          />
          {isReadOnly && (
            <Tag color="blue" data-testid="tasks-readonly-tag">
              只读
            </Tag>
          )}
          <span className={styles.summaryStrip}>
            <TaskInboxSummary customContent={studio && <TaskInbox studio={studio} inbox={inbox} />} workspaceId={workspaceId} inbox={inbox} onOpen={openDetails}
              onShowBoard={() => {
                clearTaskFilters(state);
                setTopSection('runs');
                setPipeline(false);
                setTaskView('任务看板');
              }} />
            <span className={styles.summaryItem}>
              <span className={styles.summaryDot} style={{ background: 'var(--pudding-status-running)' }} />
              {groups.running} {boardCount('running') ?? '同步中'}
            </span>
          </span>
        </div>

        <Space className={styles.headerActions} size={mobile ? 4 : 8} wrap>
          {!mobile && <Button size="small" onClick={() => setPoliciesOpen(true)}>调度与验收</Button>}
          <AgentTaskSidebar workspace={workspaceId} names={agentNameMap} onOpen={openDetails} />
          <Dropdown trigger={['click']} menu={{ items: [
            ...(mobile ? [
              { key: 'policies', label: '调度与验收', onClick: () => setPoliciesOpen(true) },
              { key: 'bug', label: '快速提 Bug', disabled: isReadOnly, onClick: () => openQuickBug() },
              { key: 'settings', label: 'MCP 共享', disabled: isReadOnly, onClick: () => setQuickSettingsOpen(true) },
            ] : []),
            { key: 'launch', label: '发起工作流', disabled: isReadOnly, onClick: () => setLaunchOpen(true) },
            { key: 'studio', label: '工作流编排器', onClick: () => setTopSection('studio') },
            { key: 'events', label: '事件与触发器', onClick: () => setTopSection('events') },
            { key: 'schedules', label: '定时计划', onClick: () => setTopSection('schedules') },
            { key: 'scheduler', label: '调度中心', disabled: isReadOnly, onClick: () => setSchedulerOpen(true) },
          ] }}>
            <Button size="small" icon={<ControlOutlined />}>{mobile ? '更多' : '工作流与自动化'}</Button>
          </Dropdown>
          {!mobile && <Tooltip title={isReadOnly ? '当前账号只能查看此工作区的任务' : undefined}>
            <Button
              size="small"
              icon={<ApiOutlined />}
              disabled={isReadOnly}
              onClick={() => setQuickSettingsOpen(true)}
            >
              MCP 共享
            </Button>
          </Tooltip>}
          <Button size="small" icon={<ReloadOutlined />} aria-label="刷新" onClick={retry}>
            {!mobile && '刷新'}
          </Button>
          {!mobile && <Tooltip title={isReadOnly ? '当前账号只能查看此工作区的任务' : '快速提交一条缺陷记录'}>
            <Button
              size="small"
              danger
              icon={<BugOutlined />}
              disabled={isReadOnly}
              data-testid="quick-bug-trigger"
              onClick={() => openQuickBug()}
            >
              + 快速提 Bug
            </Button>
          </Tooltip>}
          <Tooltip title={isReadOnly ? '当前账号只能查看此工作区的任务' : undefined}>
            <Dropdown
              trigger={['click']}
              disabled={isReadOnly}
              menu={{
                items: (Object.keys(kindNames) as TaskDto['workItemKind'][]).map(kind => ({
                  key: kind, label: '新建' + kindNames[kind], onClick: () => openNewTask(kind),
                })),
              }}
            >
              <Button size="small" type="primary" icon={<PlusOutlined />} disabled={isReadOnly}>
                新建 ▾
              </Button>
            </Dropdown>
          </Tooltip>
        </Space>
      </div>

      {/* ── 二级子视图与筛选条（仅「运行与任务流」展示，编排器/事件页 100% 留给大画布） ── */}
      {topSection === 'runs' && (
        <TaskViewToolbar
          state={state}
          agents={agents}
          summary={summary}
          pipeline={pipeline}
          catalogVisible={catalogVisible}
          switchView={switchView}
          onShowPipeline={() => setPipeline(true)}
        />
      )}
      {catalogVisible && (state.failed || overviewError || (page && !complete)) && (
        <Alert type="warning"
          message={state.failed ? '任务未能完整加载' : '部分任务的执行进度暂时不可用'}
          action={<Button onClick={retry}>重试</Button>} />
      )}

      {defectsFailed && <Alert type="warning" message="未能加载完整的缺陷与分诊记录，数量可能未更新。"
        action={<Button size="small" onClick={retryDefects}>重试</Button>} />}
      {catalogVisible && dag.failed && <Alert type="warning" message="波次与依赖状态未能加载。"
        action={<Button size="small" onClick={dag.refresh}>重试</Button>} />}
      <TaskDagContext.Provider value={{
        nodes: dag.nodes, failed: dag.failed, refresh: dag.refresh, edit: isReadOnly ? undefined : actions.onEdit,
        focus: task => switchView('DAG 流程图', task.taskId),
      }}>
      {/* ── 内容槽：纯 flex 撑满剩余高度，避免外层+列内双滚动条 ─────────── */}
      <div data-testid="tasks-content-slot" className={styles.contentSlot}>
        {topSection === 'triage' ? (
          !defectItems ? (defectsFailed ? null : <Spin />) : (
            <div style={{ overflow: 'auto', flex: 1, minWidth: 0, paddingInline: 12 }}>
              <FeedbackList workspaceId={workspaceId} workspaceRole={role} mode="triage"
                tasks={defectItems.filter(needsTriage)} onRefresh={reloadTasks} />
            </div>
          )
        ) : topSection === 'defects' ? (
          !defectItems ? (defectsFailed ? null : <Spin />) : <DefectWorkbenchView
            items={defectItems}
            readOnly={isReadOnly}
            agentNameMap={agentNameMap}
            modules={workspaceModules}
            latest={latest}
            onOpenTask={openDetails}
            onOpenTaskById={handleJumpToTask}
            onQuickBug={openQuickBug}
          />
        ) : topSection === 'studio' ? (
          <WorkflowStudioView
            workspaceId={workspaceId}
            agents={agents}
            initialGraphId={studioGraphId}
          />
        ) : topSection === 'events' ? (
          <WorkflowEventsHubView
            workspaceId={workspaceId}
            onJumpToRun={(rid) => {
              setFocusRunId(rid);
              setTopSection('runs');
              setPipeline(true);
            }}
          />
        ) : topSection === 'schedules' ? (
          <WorkspaceSchedulesView
            workspaceId={workspaceId}
            agents={agents}
            readOnly={isReadOnly}
            onJumpToTask={handleJumpToTask}
            onJumpToWorkflowRun={(rid) => {
              setFocusRunId(rid);
              setTopSection('runs');
              setPipeline(true);
            }}
          />
        ) : !pipeline && taskView === 'DAG 流程图' ? (
          <React.Suspense fallback={<Spin />}>
            <TaskDagView workspace={workspaceId} overview={dag} revision={dagRevision + revision}
              parent={parent} onParent={setParent} names={agentNameMap} tasks={page?.items} readOnly={isReadOnly}
              onOpen={handleJumpToTask} onCreate={isReadOnly ? undefined : () => openNewTask()}
              onRefresh={refreshDag} />
          </React.Suspense>
        ) : !pipeline && taskView === '任务看板' ? (
          <TaskBoard
            workspace={workspaceId}
            filtered={hasFilters(state)}
            onChanged={handleSaved}
            items={page?.items ?? emptyTasks}
            latest={latest}
            summary={summary}
            actions={{ ...actions, readOnly: isReadOnly, onOpen: openDetails }}
            onShowList={showList}
            agentNameMap={agentNameMap}
          />
        ) : !pipeline ? (
          <TaskList
            onChanged={handleSaved}
            readOnly={isReadOnly}
            key={catalog.key}
            workspace={workspaceId}
            agents={agents}
            state={state}
            revision={revision}
            list={list}
            onFilter={setList}
            selectedId={selectedTask?.taskId}
            review={renderDetails}
            onCloseReview={() => setSelectedTask(null)}
            onCreate={isReadOnly ? undefined : () => openNewTask()}
            onRefresh={refreshList}
            detailsOpen={selectedTask !== null}
            items={page?.items ?? emptyTasks}
            latest={latest}
            loading={state.busy}
            emptyText={!complete ? '同步中' : (
              <Button type="link" onClick={hasFilters(state) ? () => clearTaskFilters(state)
                : state.scope === 'ended' ? () => showList() : isReadOnly ? retry : () => openNewTask()}>
                {hasFilters(state) ? '没有匹配项，清除筛选' : state.scope === 'ended'
                  ? '暂无已结束任务，查看未结束任务' : isReadOnly ? '暂无任务，刷新列表' : '还没有任务，创建第一条'}
              </Button>
            )}
            agentNameMap={agentNameMap}
            onOpen={openDetails}
            onOpenTaskById={handleJumpToTask}
            onOpenTab={studio && openDetails}
            position={studio?.catalog.position}
            onBatchRemove={handleBatchRemove}
            onBatchStatus={handleBatchStatus}
          />
        ) : (
          <TaskPipelineView
            workspaceId={workspaceId}
            focusTaskId={pipelineFocusTask?.taskId ?? null}
            focusTaskTitle={pipelineFocusTask?.title ?? null}
            initialRunId={focusRunId}
            onClearFocusTask={() => setPipelineFocusTask(null)}
            onEditTemplateInStudio={(gid) => {
              setStudioGraphId(gid);
              setTopSection('studio');
            }}
          />
        )}
      </div>

      <WorkflowLaunchDrawer
        open={launchOpen}
        workspaceId={workspaceId}
        agents={agents}
        onClose={() => setLaunchOpen(false)}
        onOpenStudio={() => setTopSection('studio')}
        onLaunched={({ task, run }) => {
          handleSaved(task);
          if (run) {
            setPipelineFocusTask(task);
            setFocusRunId(run.runId);
            setTopSection('runs');
            setPipeline(true);
          }
        }}
      />

      <TaskEditorDrawer
        open={editorOpen && !isReadOnly}
        workspaceId={workspaceId}
        task={editingTask}
        taskRefs={Array.from(taskNumbers.tasks.values(), item => ({
          number: formatTaskDisplayKey(item), title: item.title, status: taskStatusNames[item.status],
        })).filter(ref => ref.number)}
        {...seed}
        agents={agents}
        onClose={closeEditor}
        onSaved={saved => {
          handleSaved(saved);
          const restore = returnToDetailsRef.current;
          returnToDetailsRef.current = null;
          if (!editingTask) {
            openDetails(saved);
          } else if (restore?.task.taskId === saved.taskId) {
            openDetails(saved, restore.review);
          }
        }}
      />

      <QuickBugModal
        open={quickBugOpen && !isReadOnly}
        workspaceId={workspaceId}
        agents={agents}
        modules={workspaceModules}
        parentCandidates={(topSection === 'defects' ? defectItems : page?.items) ?? emptyTasks}
        defaultSeverity={quickBugSeverity}
        onClose={closeQuickBug}
        onExpand={createFrom}
        onCreated={(saved) => {
          handleSaved(saved);
          openDetails(saved);
        }}
      />

      {policiesOpen && <DispatchSettings key={workspaceId} workspace={workspaceId}
        agents={agents} readOnly={isReadOnly} revision={throttleRevision}
        onClose={() => setPoliciesOpen(false)} />}
      <SchedulerDrawer
        open={schedulerOpen}
        workspaceId={workspaceId}
        onClose={() => setSchedulerOpen(false)}
        onReconciled={retry}
      />

      {quickSettingsOpen && (
        <React.Suspense fallback={null}>
          <QuickSettingsModal
            open={quickSettingsOpen}
            onClose={() => setQuickSettingsOpen(false)}
            workspaceId={workspaceId}
            workspaceName={workspace?.name}
            initialSection="mcp"
          />
        </React.Suspense>
      )}

      {!(browsing && taskView === '列表') && renderDetails()}
      </TaskDagContext.Provider>

      <AssignmentModal workspaceId={workspaceId} agents={agents} {...assignment} />
      <MarkFailedModal {...markFailed} />
      </TaskNumbersContext.Provider>
    </div>
  );
}

/** 任务看板模态窗口：宽屏友好比例、单层高度链（消除内外双滚动条），关闭即卸载并重新加载数据。 */
export function TaskBoardModal({
  open,
  workspaceId,
  onClose,
}: {
  open: boolean;
  workspaceId: string;
  onClose: () => void;
}) {
  return (
    <Modal
      title="任务看板"
      open={open}
      onCancel={onClose}
      footer={null}
      centered
      width="min(94vw, 1520px)"
      destroyOnClose
      styles={{
        body: {
          height: 'calc(88dvh - 64px)',
          overflow: 'hidden',
          display: 'flex',
          flexDirection: 'column',
          paddingTop: 8,
        },
      }}
    >
      <WorkspaceTasksPanel workspaceId={workspaceId} embedded />
    </Modal>
  );
}

export default WorkspaceTasksPanel;