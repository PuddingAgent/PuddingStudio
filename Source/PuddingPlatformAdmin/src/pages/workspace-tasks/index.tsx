import { DispatchSettings } from './DispatchSettings';
import type { Studio } from '../chat/studio/StudioContext';
import { TaskInbox } from '../chat/studio/TaskInbox';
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
import { WorkspaceAccessGuard } from '@/components/WorkspaceAccessGuard';
import { isWorkspaceAccessDeniedError } from '@/utils/workspaceAccessEvents';
import { isReadOnlyWorkspaceAccess } from '@/utils/workspaceNavigation';
import {
  Alert,
  App,
  Button,
  Dropdown,
  Input,
  Modal,
  Radio,
  Segmented,
  Select,
  Space,
  Spin,
  Tag,
  Tooltip,
  Typography,
} from 'antd';
import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  archiveTask,
  assignTask,
  batchUpdateTasks,
  cancelTask,
  deleteTask,
  getTask,
  getWorkspace,
  listWorkspaceAgents,
  markFailedTask,
  reopenTask,
  requeueTask,
  resumeTask,
  runNowTask,
  updateTask,
  type WorkspaceAgentDto,
  type WorkspaceWithPermDto,
} from '@/services/platform/api';
import type { TaskPipelineRunRecord } from '@/services/platform/pipelineTypes';
import { AgentTaskSidebar } from './AgentTaskSidebar';
import { useTaskConflicts } from './TaskConflicts';
import { TaskInboxSummary } from './TaskInboxSummary';
import { useTaskInbox } from '@/components/tasks/useTaskInbox';
import { useTaskDag } from '@/components/tasks/useTaskDag';
import { TaskDagContext } from './TaskDagContext';
import { preferredTaskView, rememberTaskView, useTaskCatalog } from '@/components/tasks/useTaskCatalog';
import { useTaskOverview } from '@/components/tasks/useTaskOverview';
import { latestTaskRuns } from '@/components/tasks/taskProgress';
import {
  catalogSummary, clearTaskFilters, hasFilters, TaskFilters, TaskFilterStatus, TaskScopeSwitch, TaskSearchInput,
} from '@/components/tasks/TaskCatalogControls';
import { watchWorkbench } from './api';
import { SchedulerDrawer } from './SchedulerDrawer';
import { useTaskBoardStyles } from './styles';
import { TaskBoard } from './TaskBoard';
import { WorkspaceTaskFilters } from './WorkspaceTaskFilters';
import type { TaskActions } from './TaskCard';
import { TaskDetailsDrawer } from './TaskDetailsDrawer';
import { TaskEditorDrawer } from './TaskEditorDrawer';
import { TaskPipelineView } from './TaskPipelineView';
import { TaskList } from './TaskList';
import { DefectWorkbenchView } from './DefectWorkbenchView';
import { QuickBugModal } from './QuickBugModal';
import { taskOrganization } from '@/services/platform/taskOrganizationApi';
import { kindNames, updateBatches, type ListFilter } from './workbench';
import { WorkflowEventsHubView } from './WorkflowEventsHubView';
import { WorkflowLaunchDrawer } from './WorkflowLaunchDrawer';
import { WorkspaceSchedulesView } from './WorkspaceSchedulesView';
import { WorkflowStudioView } from '@/components/pipeline/WorkflowStudioView';
import {
  isTerminalStatus,
  parseTaskError,
  TASK_STATUS_LABELS,
  type TaskBoardBucket,
  type CommandTaskRequest,
  type TaskCommandWire,
  type TaskDefectSeverityWire,
  type TaskDto,
  type TaskEventWatchEvent,
  type TaskModule,
  type TaskStatusWire,
  type WindowDecisionWire,
} from './types';

const { Text } = Typography;
const QuickSettingsModal = React.lazy(() => import('@/components/QuickSettings/QuickSettingsModal'));

const WATCH_CURSOR_PREFIX = 'pudding:taskWatchId:';
const MAX_EVENTS_PER_TASK = 200;
const TaskDagView = React.lazy(() => process.env.NODE_ENV === 'test'
  ? Promise.resolve(require('./TaskDagView') as typeof import('./TaskDagView'))
  : import('./TaskDagView'));
const emptyTasks: TaskDto[] = [];

type TopSection = 'runs' | 'defects' | 'studio' | 'events' | 'schedules';

interface AssignmentState {
  task: TaskDto;
  mode: 'assign' | 'runNow';
}

const COMMAND_LABELS: Record<TaskCommandWire, string> = {
  Create: '创建',
  Update: '更新',
  Assign: '指派',
  RunNow: '执行',
  Close: '关闭任务',
  Cancel: '取消',
  Archive: '归档',
  Reopen: '重新打开',
  MarkFailed: '标记失败',
  Resume: '恢复',
  Requeue: '重新排队',
};

export { TaskEditorDrawer };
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
  const { message, modal } = App.useApp();
  const { styles, cx } = useTaskBoardStyles();

  const [workspace, setWorkspace] = useState<WorkspaceWithPermDto | null>(null);
  const [agents, setAgents] = useState<WorkspaceAgentDto[]>([]);
  const [accessDenied, setAccessDenied] = useState(false);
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
  const catalogPolling = browsing || topSection === 'defects';
  const initialFilters = initialEntry === 'pending' || initialEntry === 'running'
    ? taskFilters[initialEntry] : undefined;
  const initialView = initialEntry === 'board' ? '任务看板' : initialFilters ? '列表' : preferredTaskView(workspaceId);
  const local = useTaskCatalog(workspaceId, !studio, initialView, catalogPolling, initialFilters);
  const state = studio ?? local;
  const { catalog, filters, setFilters, taskView, setTaskView, setScope, reloadTasks, invalidate } = state;
  const { page, loadingMore } = catalog;
  const [runs, setRuns] = useState<TaskPipelineRunRecord[]>([]);
  const [revision, setRevision] = useState(0);
  const localError = useTaskOverview(workspaceId, browsing && !studio, revision, setRuns);
  const overviewError = studio?.overviewError ?? localError;
  const taskRuns = studio?.snapshots ?? runs;
  const latest = useMemo(() => latestTaskRuns(taskRuns), [taskRuns]);
  const inbox = useTaskInbox(workspaceId);
  const summary = catalogSummary(catalog, overviewError);
  const { complete, count, boardCount } = summary;
  const retry = () => {
    inbox.retry();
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
  const [loadingWorkspace, setLoadingWorkspace] = useState(true);
  const [parent, setParent] = useState<string>();
  const [dagRevision, setDagRevision] = useState(0);
  const dag = useTaskDag(workspaceId, browsing && !loadingWorkspace && !accessDenied, dagRevision + revision);
  const catalogVisible = browsing && taskView !== 'DAG 流程图';
  const switchView = (view: '列表' | '表格' | '任务看板' | 'DAG 流程图', parentId?: string) => {
    setPipeline(false);
    if ((view === '列表' || view === '表格') && taskView === '任务看板') setScope('active');
    if (view === '任务看板' && filters.boardBucket) setFilters({ ...filters, boardBucket: undefined });
    if (view === 'DAG 流程图') setParent(parentId);
    rememberTaskView(workspaceId, view);
    setTaskView(view);
  };

  const [selectedTask, setSelectedTask] = useState<TaskDto | null>(null);
  const [pipelineFocusTask, setPipelineFocusTask] = useState<TaskDto | null>(
    null,
  );
  const [editorOpen, setEditorOpen] = useState(false);
  const [quickBugOpen, setQuickBugOpen] = useState(false);
  const [quickBugSeverity, setQuickBugSeverity] = useState<TaskDefectSeverityWire | undefined>(undefined);
  const [workspaceModules, setWorkspaceModules] = useState<TaskModule[]>([]);
  const [defaults, setDefaults] = useState<Pick<TaskDto, 'workItemKind' | 'moduleId' | 'milestoneId'>>();
  const [editingTask, setEditingTask] = useState<TaskDto | null>(null);
  const [assignment, setAssignment] = useState<AssignmentState | null>(null);
  const [markFailed, setMarkFailed] = useState<TaskDto | null>(null);
  const [policiesOpen, setPoliciesOpen] = useState(false);
  const [throttleRevision, setThrottleRevision] = useState(0);
  const [schedulerOpen, setSchedulerOpen] = useState(false);
  const [quickSettingsOpen, setQuickSettingsOpen] = useState(false);
  const [eventsByTask, setEventsByTask] = useState<
    Record<string, TaskEventWatchEvent[]>
  >({});

  const selectedId = useRef<string | undefined>(undefined);
  useEffect(() => { selectedId.current = selectedTask?.taskId; }, [selectedTask?.taskId]);

  // ─── 初始加载：工作区 + Agent ──────────────────────────────────────────
  useEffect(() => {
    let active = true;
    setAccessDenied(false);
    (async () => {
      try {
        const [ws, agentList] = await Promise.all([
          getWorkspace(workspaceId),
          listWorkspaceAgents(workspaceId),
        ]);
        if (!active) return;
        setWorkspace(ws);
        setAgents(agentList);
      } catch (err: unknown) {
        if (!active) return;
        if (isWorkspaceAccessDeniedError(err)) {
          setWorkspace(null);
          setAgents([]);
          setAccessDenied(true);
          return;
        }
        message.error('加载工作区失败');
      } finally {
        if (active) setLoadingWorkspace(false);
      }
    })();
    return () => {
      active = false;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [workspaceId]);

  // 仅在打开缺陷工作台或快速提 Bug 弹窗时懒加载工作区模块，避免影响默认任务视图请求序
  useEffect(() => {
    if (!workspaceId || (!quickBugOpen && topSection !== 'defects')) return;
    let active = true;
    taskOrganization(workspaceId)
      .modules.list()
      .then((rows) => {
        if (active && Array.isArray(rows)) setWorkspaceModules(rows);
      })
      .catch(() => {
        /* 模块列表可选，失败时保留空选项 */
      });
    return () => {
      active = false;
    };
  }, [workspaceId, quickBugOpen, topSection]);

  const [cachedOpenDefects, setCachedOpenDefects] = useState(0);
  const liveOpenDefectCount = useMemo(
    () =>
      (page?.items ?? emptyTasks).filter(
        (t) => t.workItemKind === 'defect' && !isTerminalStatus(t.status),
      ).length,
    [page?.items],
  );
  useEffect(() => {
    if (!page) return;
    if (!hasFilters(state) && state.scope !== 'ended') {
      setCachedOpenDefects(liveOpenDefectCount);
    }
  }, [page, liveOpenDefectCount, state]);
  const openDefectCount = !hasFilters(state) && state.scope !== 'ended'
    ? liveOpenDefectCount
    : cachedOpenDefects;

  const openDefectWorkbench = () => {
    setPipeline(false);
    if (taskView !== '列表' && taskView !== '表格') {
      setTaskView('列表');
    }
    setScope('all');
    setTopSection('defects');
  };

  const openQuickBug = (severity?: TaskDefectSeverityWire) => {
    if (isReadOnly) return;
    setQuickBugSeverity(severity);
    setQuickBugOpen(true);
  };

  // Only a fresh catalog can determine membership and totals after a write or SSE event.
  useEffect(() => {
    if (!page) return;
    setSelectedTask(current => current && (page.items.find(item =>
      item.taskId === current.taskId && item.version >= current.version) ?? current));
  }, [page]);

  const refreshDetails = useCallback(async (taskId: string) => {
    if (selectedId.current !== taskId) return;
    try {
      const task = await getTask(workspaceId, taskId);
      setSelectedTask(current => current?.taskId === taskId && current.version <= task.version
        ? { ...task, endOutcome: task.endOutcome ?? (current.version === task.version ? current.endOutcome : undefined) }
        : current);
    } catch (error) {
      if (parseTaskError(error).httpStatus === 404)
        setSelectedTask(current => current?.taskId === taskId ? null : current);
    }
  }, [workspaceId]);

  const reconcileTask = useCallback((taskId: string) => {
    reloadTasks();
    void refreshDetails(taskId);
  }, [reloadTasks, refreshDetails]);

  const handleJumpToTask = useCallback(
    async (taskId: string) => {
      try {
        const task = await getTask(workspaceId, taskId);
        if (studio) {
          studio.open('details', task);
        } else {
          setSelectedTask(task);
        }
      } catch (error) {
        message.error(errorContent(error, '加载任务详情失败'));
      }
    },
    [workspaceId, studio, message],
  );

  useEffect(() => {
    if (!workspaceId) return;
    let timer: number | undefined;
    let detailId: string | undefined;
    const controller = new AbortController();
    const cursorKey = `${WATCH_CURSOR_PREFIX}${workspaceId}`;
    const stored = localStorage.getItem(cursorKey) ?? '0';

    watchWorkbench({
      workspaceId,
      afterId: stored,
      signal: controller.signal,
      onCursor: id => localStorage.setItem(cursorKey, id),
      onCountsChanged: () => setThrottleRevision(n => n + 1),
      onEvent: event => {
        if (event.taskId && event.sequence > 0) setEventsByTask((prev) => {
          const list = [
            ...(prev[event.taskId] ?? []),
            event,
          ].sort((a, b) => a.sequence - b.sequence);
          return {
            ...prev,
            [event.taskId]: list.slice(-MAX_EVENTS_PER_TASK),
          };
        });
        if (event.taskId === selectedId.current) detailId = event.taskId;
        if (timer === undefined) timer = window.setTimeout(() => {
          timer = undefined;
          invalidate();
          setDagRevision(n => n + 1);
          if (detailId) void refreshDetails(detailId);
          detailId = undefined;
        }, 500);
      },
    }).catch(() => {
      /* HTTP 400/401/403/404/409 不重连，静默停止 */
    });

    return () => {
      controller.abort();
      window.clearTimeout(timer);
    };
  }, [workspaceId, invalidate, refreshDetails]);

  // ─── 命令执行（通用） ─────────────────────────────────────────────────
  const executeCommand = useCallback(
    async (task: TaskDto, command: TaskCommandWire, reason?: string) => {
      const body: CommandTaskRequest = {
        expectedVersion: task.version,
        reason,
      };
      const result = await (() => {
        switch (command) {
          case 'Cancel':
            return cancelTask(workspaceId, task.taskId, body);
          case 'Archive':
            return archiveTask(workspaceId, task.taskId, body);
          case 'Reopen':
            return reopenTask(workspaceId, task.taskId, body);
          case 'MarkFailed':
            return markFailedTask(workspaceId, task.taskId, body);
          case 'Resume':
            return resumeTask(workspaceId, task.taskId, body);
          case 'Requeue':
            return requeueTask(workspaceId, task.taskId, body);
          default:
            throw new Error(`不支持的命令：${command}`);
        }
      })();
      return result;
    },
    [workspaceId],
  );

  const handleSaved = useCallback((task: TaskDto) => {
    setDagRevision(n => n + 1);
    reloadTasks();
    setSelectedTask(current => current?.taskId === task.taskId && task.version >= current.version ? task : current);
  }, [reloadTasks]);

  const handleCommand = useCallback(
    (task: TaskDto, command: TaskCommandWire) => {
      if (command === 'Close') {
        setSelectedTask(task);
        return;
      }
      if (command === 'MarkFailed') {
        setMarkFailed(task);
        return;
      }
      const label = COMMAND_LABELS[command];
      modal.confirm({
        title: `${label}该任务？`,
        content: `任务「${task.title}」将执行「${label}」操作。`,
        okText: label,
        okType: command === 'Cancel' || command === 'Archive' ? 'danger' : 'primary',
        cancelText: '取消',
        onOk: async () => {
          try {
            const result = await executeCommand(task, command);
            handleSaved(result);
            message.success(`${label}成功`);
          } catch (error) {
            const parsed = parseTaskError(error);
            if (parsed.body?.code === 'task.version_conflict') {
              message.error('任务已被更新，已刷新最新状态');
              reconcileTask(task.taskId);
            } else {
              message.error(errorContent(error, `${label}失败`));
            }
          }
        },
      });
    },
    [modal, executeCommand, handleSaved, message, reconcileTask],
  );

  // ─── 指派 / 执行 ──────────────────────────────────────────────────────
  const handleAssignmentSubmit = useCallback(
    async (agentId: string, windowDecision?: WindowDecisionWire) => {
      if (!assignment) return;
      const { task, mode } = assignment;
      try {
        const result =
          mode === 'assign'
            ? await assignTask(workspaceId, task.taskId, {
                agentId,
                expectedVersion: task.version,
              }, 'inline')
            : await runNowTask(workspaceId, task.taskId, {
                agentId,
                expectedVersion: task.version,
                windowDecision,
              }, 'inline');
        handleSaved(result);
        message.success(mode === 'assign' ? '指派成功' : '已提交执行');
        setAssignment(null);
      } catch (error) {
        const parsed = parseTaskError(error);
        if (parsed.body?.code === 'task.version_conflict') {
          message.error('任务已被更新，已刷新最新状态');
          setAssignment(null);
          reconcileTask(task.taskId);
        } else {
          message.error(errorContent(error, '操作失败'));
        }
      }
    },
    [assignment, workspaceId, handleSaved, message, reconcileTask],
  );

  const handleDeleted = useCallback((taskId: string) => {
    reloadTasks();
    setSelectedTask(current => current?.taskId === taskId ? null : current);
  }, [reloadTasks]);

  // ─── 批量操作（列表勾选） ────────────────────────────────────────────
  const handleBatchRemove = useCallback(
    async (tasks: TaskDto[]) => {
      const succeededIds: string[] = [];
      let archived = 0;
      const failedTitles: string[] = [];
      for (const task of tasks) {
        try {
          if ((await deleteTask(workspaceId, task.taskId)).action === 'archived') archived++;
          succeededIds.push(task.taskId);
        } catch {
          failedTitles.push(task.title);
        }
      }

      if (succeededIds.length > 0) {
        const ids = new Set(succeededIds);
        reloadTasks();
        setSelectedTask((current) =>
          current && ids.has(current.taskId) ? null : current,
        );
      }

      if (archived && !failedTitles.length) {
        message.success(archived + ' 个任务已归档并保留历史，已删除 ' + (succeededIds.length - archived) + ' 个');
      } else if (failedTitles.length === 0) {
        message.success(`已移除 ${succeededIds.length} 个任务`);
      } else {
        message.warning(
          `${succeededIds.length} 个已移除，${failedTitles.length} 个失败`,
        );
      }
    },
    [workspaceId, message, reloadTasks],
  );

  const handleBatchStatus = useCallback(
    async (tasks: TaskDto[], status: TaskStatusWire) => {
      const results = await updateBatches(tasks, { status }, body => batchUpdateTasks(workspaceId, body));
      const succeeded = results.filter(item => item.succeeded).length;
      // A conflict or a lost response also invalidates the versions shown on the board.
      reloadTasks();
      setDagRevision(n => n + 1);
      const current = selectedId.current;
      if (current && results.some(item => item.taskId === current)) void refreshDetails(current);

      if (succeeded === results.length) {
        message.success(`已更新 ${succeeded} 个任务状态为 ${TASK_STATUS_LABELS[status]}`);
      } else {
        const conflicts = results.filter(item => item.code === 'task.version_conflict').length;
        const reason = conflicts ? `其中 ${conflicts} 个已被其他人修改。` : '';
        message.warning({
          content: <>已更新 {succeeded} 个，{results.length - succeeded} 个未确认成功。{reason}请核对最新状态后重试。
            <Button type="link" size="small" onClick={() => reloadTasks()}>刷新列表</Button>
          </>,
          duration: 6,
        });
      }
    },
    [workspaceId, reloadTasks, refreshDetails, message],
  );

  const actions: TaskActions = useMemo(
    () => ({
      onOpen: (task) => setSelectedTask(task),
      onEdit: (task) => {
        setEditingTask(task);
        setEditorOpen(true);
      },
      onAssign: (task) => setAssignment({ task, mode: 'assign' }),
      onRunNow: (task) => setAssignment({ task, mode: 'runNow' }),
      onToggleAutoDispatch: async (task) => {
        try {
          const updated = await updateTask(workspaceId, task.taskId, {
            expectedVersion: task.version,
            autoDispatchEnabled: !task.autoDispatchEnabled,
          });
          handleSaved(updated);
          message.success(
            updated.autoDispatchEnabled ? '已纳入自动调度' : '已退出自动调度',
          );
        } catch (error) {
          const parsed = parseTaskError(error);
          if (parsed.body?.code === 'task.version_conflict') {
            message.error('任务已被更新，已刷新最新状态');
            void reconcileTask(task.taskId);
          } else {
            message.error(errorContent(error, '自动调度设置失败'));
          }
        }
      },
      onCommand: handleCommand,
    }),
    [handleCommand, handleSaved, message, reconcileTask, workspaceId],
  );

  // 和 Studio 一样，未知执行者保留实际 ID。
  const agentNameMap = useMemo<Record<string, string>>(() => {
    const map: Record<string, string> = {};
    for (const agent of agents) {
      map[agent.agentId] = agent.displayName || agent.name || '智能体';
    }
    return map;
  }, [agents]);

  const isReadOnly =
    !!readOnly || !!studio?.readOnly || isReadOnlyWorkspaceAccess(workspace?.currentUserAccessLevel);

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

  const openNewTask = (kind?: TaskDto['workItemKind']) => {
    if (isReadOnly) return;
    const fromList = browsing && taskView === '列表' ? list : {};
    setDefaults({ workItemKind: kind ?? fromList.kind ?? 'task',
      moduleId: fromList.moduleId ?? undefined, milestoneId: fromList.milestoneId ?? undefined });
    setEditingTask(null);
    setEditorOpen(true);
  };

  const selectedEvents = selectedTask
    ? eventsByTask[selectedTask.taskId] ?? []
    : [];

  const renderDetails = (navigate?: (delta: -1 | 1) => void) => (
      <TaskDetailsDrawer
        readOnly={isReadOnly}
        agents={agents}
        navigate={navigate}
        onRelated={setSelectedTask}
        open={selectedTask !== null}
        workspaceId={workspaceId}
        task={selectedTask}
        events={selectedEvents}
        agentNameMap={agentNameMap}
        onClose={() => setSelectedTask(null)}
        onEdit={(task) => {
          setEditingTask(task);
          setEditorOpen(true);
        }}
        onOpenPipeline={(task) => {
          setSelectedTask(null);
          setPipelineFocusTask(task);
          setTopSection('runs');
          setPipeline(true);
        }}
        onRunNow={(task) => setAssignment({ task, mode: 'runNow' })}
        onCommand={handleCommand}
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
      {/* ── 单层整合顶栏：返回对话 + 工作区 + 主工作区切换 + 全局动作 ────── */}
      <div className={styles.header}>
        <div className={styles.headerLeft}>
          {onBackToChat && (
            <Button
              size="small"
              icon={<ArrowLeftOutlined />}
              onClick={onBackToChat}
              data-testid="workflows-back-to-chat"
            >
              返回对话
            </Button>
          )}
          {standalone && workspaces.length > 0 && onWorkspaceChange ? (
            <Select
              size="small"
              value={workspaceId}
              style={{ minWidth: 140 }}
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
          {topSection !== 'runs' && (
            <Button size="small" onClick={() => setTopSection('runs')}>
              返回任务
            </Button>
          )}
          <span className={styles.headerTitle}>
            {
              {
                runs: standalone ? '任务与工作流' : '任务与需求',
                defects: '缺陷管理（Bug）',
                studio: '工作流编排器',
                events: '事件与触发器',
                schedules: '定时计划',
              }[topSection]
            }
          </span>
          <div
            role="tablist"
            aria-label="工作台视图切换"
            className={styles.topTabList}
            data-testid="workflows-top-tabs"
          >
            {(
              [
                { value: 'runs', label: '任务' },
                { value: 'defects', label: '缺陷管理（Bug）' },
                { value: 'studio', label: '工作流' },
                { value: 'events', label: '事件中心' },
                { value: 'schedules', label: '定时计划' },
              ] as const
            ).map((tab) => {
              const isDefect = tab.value === 'defects';
              const active = topSection === tab.value;
              return (
                <button
                  key={tab.value}
                  type="button"
                  role="tab"
                  aria-selected={active}
                  data-testid={`workflows-top-tab-${tab.value}`}
                  className={cx(
                    styles.topTabBtn,
                    isDefect && styles.topTabBtnDefect,
                    active && (isDefect ? styles.topTabBtnDefectActive : styles.topTabBtnActive),
                  )}
                  onClick={() => {
                    if (isDefect) openDefectWorkbench();
                    else setTopSection(tab.value);
                  }}
                >
                  {isDefect && <BugOutlined style={{ color: '#cf1322' }} />}
                  <span>{tab.label}</span>
                  {isDefect && openDefectCount > 0 && (
                    <span
                      data-testid="defect-open-count-badge"
                      className={styles.defectCountDot}
                      aria-label={`未闭环缺陷 ${openDefectCount} 个`}
                    >
                      {openDefectCount}
                    </span>
                  )}
                </button>
              );
            })}
          </div>
          {isReadOnly && (
            <Tag color="blue" data-testid="tasks-readonly-tag">
              只读
            </Tag>
          )}
          <span className={styles.summaryStrip}>
            <TaskInboxSummary customContent={studio && <TaskInbox studio={studio} inbox={inbox} />} workspaceId={workspaceId} inbox={inbox} onOpen={setSelectedTask}
              onShowBoard={() => {
                clearTaskFilters(state);
                setTopSection('runs');
                setPipeline(false);
                setTaskView('任务看板');
              }} />
            <span className={styles.summaryItem}>
              <span className={styles.summaryDot} style={{ background: 'var(--pudding-status-running)' }} />
              进行中 {boardCount('running') ?? '同步中'}
            </span>
          </span>
        </div>

        <Space size={8} wrap>
          <Button size="small" onClick={() => setPoliciesOpen(true)}>调度与验收</Button>
          <AgentTaskSidebar workspace={workspaceId} names={agentNameMap} onOpen={setSelectedTask} />
          <Dropdown trigger={['click']} menu={{ items: [
            { key: 'launch', label: '发起工作流', disabled: isReadOnly, onClick: () => setLaunchOpen(true) },
            { key: 'studio', label: '工作流编排器', onClick: () => setTopSection('studio') },
            { key: 'events', label: '事件与触发器', onClick: () => setTopSection('events') },
            { key: 'schedules', label: '定时计划', onClick: () => setTopSection('schedules') },
            { key: 'scheduler', label: '调度中心', disabled: isReadOnly, onClick: () => setSchedulerOpen(true) },
          ] }}>
            <Button size="small" icon={<ControlOutlined />}>工作流与自动化</Button>
          </Dropdown>
          <Tooltip title={isReadOnly ? '当前账号只能查看此工作区的任务' : undefined}>
            <Button
              size="small"
              icon={<ApiOutlined />}
              disabled={isReadOnly}
              onClick={() => setQuickSettingsOpen(true)}
            >
              MCP 共享
            </Button>
          </Tooltip>
          <Button size="small" icon={<ReloadOutlined />} onClick={retry}>
            刷新
          </Button>
          <Tooltip title={isReadOnly ? '当前账号只能查看此工作区的任务' : '快速提交一条缺陷记录'}>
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
          </Tooltip>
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
        <div className={styles.toolbar}>
          <div className={styles.toolbarRow}>
            <div className={styles.toolbarLeft}>
              <Segmented
                size="small"
                aria-label="任务视图"
                value={pipeline ? '' : taskView}
                onChange={value => {
                  if (value === '列表' || value === '表格' || value === '任务看板' || value === 'DAG 流程图')
                    switchView(value);
                }}
                options={[
                  { label: `列表 ${count('all')}`, value: '列表' },
                  { label: '表格', value: '表格' },
                  { label: `任务看板 ${count('active')}`, value: '任务看板' },
                  { label: 'DAG 流程图', value: 'DAG 流程图' },
                ]}
              />
              <Button size="small" type={pipeline ? 'primary' : 'default'} onClick={() => setPipeline(true)}>流水线运行</Button>
              {catalogVisible && (
                <>
                  <div style={{ width: 260 }}><TaskSearchInput state={state} /></div>
                  <TaskScopeSwitch state={state} summary={summary} />
                </>
              )}
            </div>
            {catalogVisible && (
              <div className={styles.toolbarRight}>
                <TaskFilterStatus state={state} summary={summary} />
                {page?.nextCursor && (
                  <>
                    <span>已加载 {page.items.length} / {count(state.scope)}</span>
                    <Button size="small" loading={loadingMore} onClick={() => void state.loadMoreTasks()}>
                      加载更多
                    </Button>
                  </>
                )}
              </div>
            )}
          </div>
          {catalogVisible && (
            <div className={styles.filterRow}>
              <TaskFilters
                state={state}
                agents={agents}
                summary={summary}
                showScope={false}
                showStatus={false}
                activeSelectClassName={styles.filterSelectActive}
              >
                <WorkspaceTaskFilters state={state} agents={agents} activeSelectClassName={styles.filterSelectActive} />
              </TaskFilters>
              <span className={styles.filterDivider} aria-hidden="true" />
              {(['onlyAutoDispatch', 'onlyBlocked', 'onlyPendingForMe'] as const).map(key => (
                <button key={key} type="button" aria-pressed={!!filters[key]}
                  className={cx(styles.quickFilterBtn, filters[key] && (
                    key === 'onlyBlocked' ? styles.quickFilterDangerActive : styles.quickFilterBtnActive
                  ))}
                  onClick={() => {
                    if (!filters[key] && key !== 'onlyAutoDispatch' && state.scope === 'ended') setScope('active');
                    setFilters({ ...filters, [key]: !filters[key] || undefined });
                  }}>
                  {key === 'onlyBlocked' ? '仅看阻塞' : key === 'onlyPendingForMe' ? '仅看待我确认' : '自动调度'}
                </button>
              ))}
            </div>
          )}
        </div>
      )}
      {catalogVisible && (state.failed || overviewError || (page && !complete)) && (
        <Alert type="warning"
          message={state.failed ? '任务未能完整加载' : '部分任务的执行进度暂时不可用'}
          action={<Button onClick={retry}>重试</Button>} />
      )}

      {catalogVisible && dag.failed && <Alert type="warning" message="波次与依赖状态未能加载。"
        action={<Button size="small" onClick={dag.refresh}>重试</Button>} />}
      <TaskDagContext.Provider value={{
        nodes: dag.nodes, failed: dag.failed, refresh: dag.refresh, edit: isReadOnly ? undefined : actions.onEdit,
        focus: task => switchView('DAG 流程图', task.taskId),
      }}>
      {/* ── 内容槽：纯 flex 撑满剩余高度，避免外层+列内双滚动条 ─────────── */}
      <div data-testid="tasks-content-slot" className={styles.contentSlot}>
        {topSection === 'defects' ? (
          <DefectWorkbenchView
            items={page?.items ?? emptyTasks}
            loading={state.busy}
            hasMore={!!page?.nextCursor}
            loadingMore={loadingMore}
            onLoadAll={state.loadAllTasks}
            readOnly={isReadOnly}
            agentNameMap={agentNameMap}
            modules={workspaceModules}
            latest={latest}
            onOpenTask={studio ? (task => studio.open('details', task)) : setSelectedTask}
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
              onRefresh={() => { setDagRevision(n => n + 1); reloadTasks(); }} />
          </React.Suspense>
        ) : !pipeline && taskView === '任务看板' ? (
          <TaskBoard
            workspace={workspaceId}
            filtered={hasFilters(state)}
            onChanged={handleSaved}
            items={page?.items ?? emptyTasks}
            latest={latest}
            summary={summary}
            actions={{ ...actions, readOnly: isReadOnly, onOpen: studio ? task => studio.open('details', task) : actions.onOpen }}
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
            onRefresh={() => {
              reloadTasks();
              if (selectedId.current) void refreshDetails(selectedId.current);
            }}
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
            onOpen={studio ? (task => studio.open('details', task)) : setSelectedTask}
            onOpenTaskById={handleJumpToTask}
            onOpenTab={studio && (task => studio.open('details', task))}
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
        defaults={defaults}
        agents={agents}
        onClose={() => setEditorOpen(false)}
        onSaved={saved => {
          handleSaved(saved);
          if (!editingTask) setSelectedTask(saved);
        }}
      />

      <QuickBugModal
        open={quickBugOpen && !isReadOnly}
        workspaceId={workspaceId}
        agents={agents}
        modules={workspaceModules}
        parentCandidates={page?.items ?? emptyTasks}
        defaultSeverity={quickBugSeverity}
        onClose={() => setQuickBugOpen(false)}
        onCreated={(saved) => {
          handleSaved(saved);
          setSelectedTask(saved);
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

      <AssignmentModal
        workspaceId={workspaceId}
        open={assignment !== null}
        mode={assignment?.mode ?? 'assign'}
        task={assignment?.task ?? null}
        agents={agents}
        onCancel={() => setAssignment(null)}
        onSubmit={handleAssignmentSubmit}
      />

      <Modal
        title="标记失败"
        open={markFailed !== null}
        onCancel={() => setMarkFailed(null)}
        footer={null}
      >
        <MarkFailedForm
          task={markFailed}
          onCancel={() => setMarkFailed(null)}
          onSubmit={async (reason) => {
            if (!markFailed) return;
            try {
              const result = await executeCommand(
                markFailed,
                'MarkFailed',
                reason,
              );
              handleSaved(result);
              message.success('已标记失败');
              setMarkFailed(null);
            } catch (error) {
              message.error(errorContent(error, '标记失败'));
            }
          }}
        />
      </Modal>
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
          height: 'calc(88vh - 64px)',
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

// ─── 指派/执行对话框（必选 agentId；RunNow 高峰二选一）──────────────────

export function AssignmentModal({
  workspaceId,
  open,
  mode,
  task,
  agents,
  onCancel,
  onSubmit,
}: {
  workspaceId: string;
  open: boolean;
  mode: 'assign' | 'runNow';
  task: TaskDto | null;
  agents: WorkspaceAgentDto[];
  onCancel: () => void;
  onSubmit: (agentId: string, windowDecision?: WindowDecisionWire) => void;
}) {
  const [agentId, setAgentId] = useState<string | undefined>(undefined);
  const [windowDecision, setWindowDecision] = useState<WindowDecisionWire>(
    'deferred_peak_window',
  );
  const [submitting, setSubmitting] = useState(false);
  const conflicts = useTaskConflicts(workspaceId, open ? task?.taskId : null, task?.version);

  useEffect(() => {
    if (open) {
      setAgentId(undefined);
      setWindowDecision('deferred_peak_window');
    }
  }, [open]);

  const enabledAgents = agents.filter(
    (agent) => agent.isEnabled !== false && agent.isFrozen !== true,
  );
  const options = enabledAgents.map((agent) => ({
    value: agent.agentId,
    label: agent.displayName || agent.name || agent.agentId,
  }));

  const submit = async () => {
    if (!agentId) return;
    setSubmitting(true);
    try {
      if (await conflicts.beforeSubmit()) {
        await onSubmit(agentId, mode === 'runNow' ? windowDecision : undefined);
      }
    } finally {
      setSubmitting(false);
    }
  };

  return (
    <Modal
      title={mode === 'assign' ? '指派任务' : '执行任务'}
      open={open}
      onCancel={onCancel}
      onOk={submit}
      okText={mode === 'assign' ? '指派' : '执行'}
      cancelText="取消"
      confirmLoading={submitting}
      okButtonProps={{ disabled: !agentId || !task || conflicts.disabled }}
    >
      {task && (
        <div style={{ marginBottom: 12 }}>
          <Text strong>{task.title}</Text>
        </div>
      )}
      <Space direction="vertical" style={{ width: '100%' }}>
        <div>
          {conflicts.warning(true)}
          <Text>目标智能体（必选）</Text>
          <Select
            showSearch
            optionFilterProp="label"
            placeholder="选择智能体"
            style={{ width: '100%', marginTop: 4 }}
            options={options}
            value={agentId}
            onChange={setAgentId}
          />
        </div>
        {mode === 'runNow' && (
          <>
            <div>
              <Text>高峰窗口策略</Text>
              <Radio.Group
                style={{ display: 'block', marginTop: 4 }}
                value={windowDecision}
                onChange={(e) =>
                  setWindowDecision(e.target.value as WindowDecisionWire)
                }
              >
                <Space direction="vertical">
                  <Radio value="deferred_peak_window">等待空闲时段</Radio>
                  <Radio value="allowed_explicit_override">本次高峰运行</Radio>
                </Space>
              </Radio.Group>
            </div>
            <Text type="secondary" style={{ fontSize: 12 }}>
              提示：当前版本仅记录 windowDecision，峰谷执行判定由 TB-05/TB-07
              接入后生效。
            </Text>
          </>
        )}
      </Space>
    </Modal>
  );
}

function MarkFailedForm({
  task,
  onCancel,
  onSubmit,
}: {
  task: TaskDto | null;
  onCancel: () => void;
  onSubmit: (reason: string) => void;
}) {
  const [reason, setReason] = useState('');

  useEffect(() => {
    setReason('');
  }, [task]);

  return (
    <>
      <div style={{ marginBottom: 8 }}>
        <Text strong>{task?.title}</Text>
      </div>
      <Input.TextArea
        rows={3}
        placeholder="失败原因（必填）"
        value={reason}
        onChange={(e) => setReason(e.target.value)}
      />
      <Space
        style={{ marginTop: 12, justifyContent: 'flex-end', width: '100%' }}
      >
        <Button onClick={onCancel}>取消</Button>
        <Button
          type="primary"
          danger
          disabled={!reason.trim()}
          onClick={() => onSubmit(reason.trim())}
        >
          标记失败
        </Button>
      </Space>
    </>
  );
}
