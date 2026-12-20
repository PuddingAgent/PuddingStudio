import {
  ApartmentOutlined,
  ArrowLeftOutlined,
  ControlOutlined,
  PlusOutlined,
  ReloadOutlined,
  ThunderboltOutlined,
} from '@ant-design/icons';
import {
  App,
  Button,
  Input,
  Modal,
  Radio,
  Segmented,
  Select,
  Space,
  Spin,
  Typography,
} from 'antd';
import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  archiveTask,
  assignTask,
  closeTask,
  cancelTask,
  deleteTask,
  getTask,
  getWorkspace,
  listTasks,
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
import { watchTasks } from './api';
import { SchedulerDrawer } from './SchedulerDrawer';
import { useTaskBoardStyles } from './styles';
import { TaskBoard } from './TaskBoard';
import type { TaskActions } from './TaskCard';
import { TaskDetailsDrawer } from './TaskDetailsDrawer';
import { TaskEditorDrawer } from './TaskEditorDrawer';
import { TaskPipelineView } from './TaskPipelineView';
import { TaskTable } from './TaskTable';
import { WorkflowEventsHubView } from './WorkflowEventsHubView';
import { WorkflowLaunchDrawer } from './WorkflowLaunchDrawer';
import { WorkflowStudioView } from '@/components/pipeline/WorkflowStudioView';
import {
  BOARD_COLUMN_ORDER,
  BOARD_COLUMN_WIRES,
  emptyColumns,
  parseTaskError,
  removeTaskFromColumns,
  TASK_STATUS_LABELS,
  upsertTaskIntoColumns,
  type BoardColumnWire,
  type CommandTaskRequest,
  type TaskColumns,
  type TaskCommandWire,
  type TaskDto,
  type TaskEventWatchEvent,
  type TaskPriorityWire,
  type TaskStatusWire,
  type WindowDecisionWire,
} from './types';

const { Text } = Typography;

const WATCH_CURSOR_PREFIX = 'pudding:taskWatchCursor:';
const MAX_EVENTS_PER_TASK = 200;

type TopSection = 'runs' | 'studio' | 'events';
type ViewMode = 'pipeline' | 'board' | 'table';

interface Filters {
  priority?: TaskPriorityWire;
  agentId?: string;
  search: string;
  onlyBlocked: boolean;
  onlyAutoDispatch: boolean;
}

interface AssignmentState {
  task: TaskDto;
  mode: 'assign' | 'runNow';
}

const PRIORITY_OPTIONS = [
  { value: 'p0', label: 'P0' },
  { value: 'p1', label: 'P1' },
  { value: 'p2', label: 'P2' },
  { value: 'p3', label: 'P3' },
];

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

function isBoardColumn(value: unknown): value is BoardColumnWire {
  return (BOARD_COLUMN_WIRES as readonly unknown[]).includes(value);
}

export interface WorkspaceTasksPanelProps {
  workspaceId: string;
  /** 嵌入在 TaskBoardModal 内时去掉多余外框，由外层 Modal 承载统一高度。 */
  embedded?: boolean;
  /** 独立全屏页面模式（/workflows），启用单层整合顶栏与返回对话入口。 */
  standalone?: boolean;
  workspaces?: WorkspaceWithPermDto[];
  onWorkspaceChange?: (workspaceId: string) => void;
  onBackToChat?: () => void;
}

/** 任务与 Workflow 统一工作台主体（可复用组件，支持独立全屏页与嵌入模式）。 */
export function WorkspaceTasksPanel({
  workspaceId,
  embedded = false,
  standalone = false,
  workspaces = [],
  onWorkspaceChange,
  onBackToChat,
}: WorkspaceTasksPanelProps) {
  const { message, modal } = App.useApp();
  const { styles, cx } = useTaskBoardStyles();

  const [workspace, setWorkspace] = useState<WorkspaceWithPermDto | null>(null);
  const [agents, setAgents] = useState<WorkspaceAgentDto[]>([]);
  const [columns, setColumns] = useState<TaskColumns>(() => {
    const initial = emptyColumns();
    for (const column of BOARD_COLUMN_ORDER) initial[column].loading = true;
    return initial;
  });
  const [topSection, setTopSection] = useState<TopSection>('runs');
  const [viewMode, setViewMode] = useState<ViewMode>('pipeline');
  const [studioGraphId, setStudioGraphId] = useState<string | null>(null);
  const [focusRunId, setFocusRunId] = useState<string | null>(null);
  const [launchOpen, setLaunchOpen] = useState(false);
  const [filters, setFilters] = useState<Filters>({
    search: '',
    onlyBlocked: false,
    onlyAutoDispatch: false,
  });
  const [loadingWorkspace, setLoadingWorkspace] = useState(true);

  const [selectedTask, setSelectedTask] = useState<TaskDto | null>(null);
  const [pipelineFocusTask, setPipelineFocusTask] = useState<TaskDto | null>(
    null,
  );
  const [editorOpen, setEditorOpen] = useState(false);
  const [editingTask, setEditingTask] = useState<TaskDto | null>(null);
  const [assignment, setAssignment] = useState<AssignmentState | null>(null);
  const [markFailed, setMarkFailed] = useState<TaskDto | null>(null);
  const [schedulerOpen, setSchedulerOpen] = useState(false);
  const [eventsByTask, setEventsByTask] = useState<
    Record<string, TaskEventWatchEvent[]>
  >({});

  const inFlightRef = useRef<Set<string>>(new Set());

  // ─── 初始加载：工作区 + Agent ──────────────────────────────────────────
  useEffect(() => {
    let active = true;
    (async () => {
      try {
        const [ws, agentList] = await Promise.all([
          getWorkspace(workspaceId),
          listWorkspaceAgents(workspaceId),
        ]);
        if (!active) return;
        setWorkspace(ws);
        setAgents(agentList);
      } catch {
        if (active) message.error('加载工作区失败');
      } finally {
        if (active) setLoadingWorkspace(false);
      }
    })();
    return () => {
      active = false;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [workspaceId]);

  // ─── Snapshot：5 列并行 GET list ───────────────────────────────────────
  const snapshotRevision = useRef(0);
  const loadSnapshot = useCallback(async (current?: TaskColumns) => {
    const revision = ++snapshotRevision.current;
    if (!current) {
      const fresh = emptyColumns();
      for (const column of BOARD_COLUMN_ORDER) fresh[column].loading = true;
      setColumns(fresh);
    }
    await Promise.all(
      BOARD_COLUMN_ORDER.map(async (column) => {
        try {
          if (current && column === 'Done' && !current.Done.failed) return;
          const page = await listTasks(workspaceId, {
            boardColumn: column,
            priority: filters.priority,
            agentId: filters.agentId,
            limit: Math.max(100, Math.min(500, current?.[column].items.length ?? 0)),
          });
          if (snapshotRevision.current !== revision) return;
          if (current && current[column].items.length > 500) {
            while (page.nextCursor && page.items.length < current[column].items.length) {
              const next = await listTasks(workspaceId, {
                boardColumn: column, priority: filters.priority, agentId: filters.agentId,
                limit: 500, cursor: page.nextCursor,
              });
              if (snapshotRevision.current !== revision) return;
              if (next.nextCursor === page.nextCursor) throw new Error('Duplicate cursor');
              page.items.push(...next.items);
              page.nextCursor = next.nextCursor;
            }
          }
          setSelectedTask((task) => task && (page.items.find((item) =>
            item.taskId === task.taskId && item.version >= task.version) ?? task));
          setColumns((prev) => ({
            ...prev,
            [column]: {
              items: page.items,
              nextCursor: page.nextCursor,
              totalCount: page.totalCount,
              loading: false,
              loadingMore: false,
              hasMore: page.nextCursor !== null,
            },
          }));
        } catch {
          if (snapshotRevision.current !== revision) return;
          setColumns((prev) => ({
            ...prev,
            [column]: { ...prev[column], loading: false, failed: true },
          }));
        }
      }),
    );
  }, [workspaceId, filters.priority, filters.agentId]);

  useEffect(() => {
    if (!workspaceId) return;
    loadSnapshot();
    return () => { snapshotRevision.current++; };
  }, [loadSnapshot, workspaceId]);

  useEffect(() => {
    if (!workspaceId || viewMode === 'pipeline' || topSection !== 'runs') return;
    const timer = window.setInterval(() => {
      if (!document.hidden && !Object.values(columns).some((s) => s.loading || s.loadingMore))
        void loadSnapshot(columns);
    }, 15000);
    return () => window.clearInterval(timer);
  }, [workspaceId, viewMode, topSection, columns, loadSnapshot]);

  // ─── 总数刷新：列头显示服务端真值，故 SSE 事件后需重新取一次 ───────────
  const totalsTimerRef = useRef<number | null>(null);
  const refreshTotals = useCallback(() => {
    if (totalsTimerRef.current !== null) {
      window.clearTimeout(totalsTimerRef.current);
    }
    totalsTimerRef.current = window.setTimeout(async () => {
      totalsTimerRef.current = null;
      await Promise.all(
        BOARD_COLUMN_ORDER.map(async (column) => {
          try {
            const page = await listTasks(workspaceId, {
              boardColumn: column,
              priority: filters.priority,
              agentId: filters.agentId,
              limit: 1,
            });
            setColumns((prev) => ({
              ...prev,
              [column]: { ...prev[column], totalCount: page.totalCount },
            }));
          } catch {
            /* 总数刷新失败不打断看板；下一次事件会再试 */
          }
        }),
      );
    }, 500);
  }, [workspaceId, filters.priority, filters.agentId]);

  useEffect(
    () => () => {
      if (totalsTimerRef.current !== null) {
        window.clearTimeout(totalsTimerRef.current);
      }
    },
    [],
  );

  // ─── Watch：SSE Cursor Watch，断线按 Last-Event-ID 追赶 ───────────────
  const reconcileTask = useCallback(
    async (taskId: string) => {
      if (inFlightRef.current.has(taskId)) return;
      inFlightRef.current.add(taskId);
      try {
        const task = await getTask(workspaceId, taskId);
        setColumns((prev) => {
          if (isBoardColumn(task.boardColumn)) {
            return upsertTaskIntoColumns(prev, task);
          }
          return removeTaskFromColumns(prev, taskId);
        });
        setSelectedTask((current) =>
          current?.taskId === task.taskId ? task : current,
        );
      } catch (error) {
        const parsed = parseTaskError(error);
        if (parsed.httpStatus === 404) {
          setColumns((prev) => removeTaskFromColumns(prev, taskId));
          setSelectedTask((current) =>
            current?.taskId === taskId ? null : current,
          );
        }
      } finally {
        inFlightRef.current.delete(taskId);
      }
    },
    [workspaceId],
  );

  useEffect(() => {
    if (!workspaceId) return;
    const controller = new AbortController();
    const cursorKey = `${WATCH_CURSOR_PREFIX}${workspaceId}`;
    const stored = Number(localStorage.getItem(cursorKey) ?? 0) || 0;

    watchTasks({
      workspaceId,
      afterSequence: stored,
      signal: controller.signal,
      onEvent: (event) => {
        localStorage.setItem(cursorKey, String(event.sequence));
        setEventsByTask((prev) => {
          const list = [
            ...(prev[event.taskId] ?? []),
            event,
          ].sort((a, b) => a.sequence - b.sequence);
          return {
            ...prev,
            [event.taskId]: list.slice(-MAX_EVENTS_PER_TASK),
          };
        });
        reconcileTask(event.taskId);
        refreshTotals();
      },
    }).catch(() => {
      /* HTTP 400/401/403/404/409 不重连，静默停止 */
    });

    return () => controller.abort();
  }, [workspaceId, reconcileTask, refreshTotals]);

  // ─── 加载更多 ─────────────────────────────────────────────────────────
  const loadMore = useCallback(
    async (column: BoardColumnWire) => {
      const slice = columns[column];
      if (!slice.hasMore || slice.loadingMore || !slice.nextCursor) return;
      setColumns((prev) => ({
        ...prev,
        [column]: { ...prev[column], loadingMore: true },
      }));
      try {
        const page = await listTasks(workspaceId, {
          boardColumn: column,
          priority: filters.priority,
          agentId: filters.agentId,
          limit: 100,
          cursor: slice.nextCursor,
        });
        setColumns((prev) => ({
          ...prev,
          [column]: {
            ...prev[column],
            items: [...prev[column].items, ...page.items],
            nextCursor: page.nextCursor,
            totalCount: page.totalCount,
            loadingMore: false,
            hasMore: page.nextCursor !== null,
          },
        }));
      } catch {
        setColumns((prev) => ({
          ...prev,
          [column]: { ...prev[column], loadingMore: false },
        }));
      }
    },
    [columns, workspaceId, filters.priority, filters.agentId],
  );

  // ─── 命令执行（通用） ─────────────────────────────────────────────────
  const executeCommand = useCallback(
    async (task: TaskDto, command: TaskCommandWire, reason?: string) => {
      const body: CommandTaskRequest = {
        expectedVersion: task.version,
        reason,
      };
      const result = await (() => {
        switch (command) {
          case 'Close':
            return closeTask(workspaceId, task.taskId, body);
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

  const applyCommandResult = useCallback((result: TaskDto) => {
    setColumns((prev) => {
      if (isBoardColumn(result.boardColumn)) {
        return upsertTaskIntoColumns(prev, result);
      }
      return removeTaskFromColumns(prev, result.taskId);
    });
    setSelectedTask((current) =>
      current?.taskId === result.taskId ? result : current,
    );
  }, []);

  const handleCommand = useCallback(
    (task: TaskDto, command: TaskCommandWire) => {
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
            applyCommandResult(result);
            message.success(`${label}成功`);
          } catch (error) {
            const parsed = parseTaskError(error);
            if (parsed.body?.code === 'task.version_conflict') {
              message.error('任务已被更新，已刷新最新状态');
              reconcileTask(task.taskId);
            } else {
              message.error(parsed.body?.message ?? `${label}失败`);
            }
          }
        },
      });
    },
    [modal, executeCommand, applyCommandResult, message, reconcileTask],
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
              })
            : await runNowTask(workspaceId, task.taskId, {
                agentId,
                expectedVersion: task.version,
                windowDecision,
              });
        applyCommandResult(result);
        message.success(mode === 'assign' ? '指派成功' : '已提交执行');
        setAssignment(null);
      } catch (error) {
        const parsed = parseTaskError(error);
        if (parsed.body?.code === 'task.version_conflict') {
          message.error('任务已被更新，已刷新最新状态');
          setAssignment(null);
          reconcileTask(task.taskId);
        } else {
          message.error(parsed.body?.message ?? '操作失败');
        }
      }
    },
    [assignment, workspaceId, applyCommandResult, message, reconcileTask],
  );

  // ─── 编辑/详情回调 ────────────────────────────────────────────────────
  const handleSaved = useCallback((task: TaskDto) => {
    setColumns((prev) => {
      if (isBoardColumn(task.boardColumn)) {
        return upsertTaskIntoColumns(prev, task);
      }
      return removeTaskFromColumns(prev, task.taskId);
    });
    setSelectedTask((current) =>
      current?.taskId === task.taskId ? task : current,
    );
  }, []);

  const handleDeleted = useCallback((taskId: string) => {
    setColumns((prev) => removeTaskFromColumns(prev, taskId));
    setSelectedTask((current) => (current?.taskId === taskId ? null : current));
  }, []);

  // ─── 批量操作（列表勾选） ────────────────────────────────────────────
  const handleBatchRemove = useCallback(
    async (tasks: TaskDto[]) => {
      const succeededIds: string[] = [];
      const failedTitles: string[] = [];
      for (const task of tasks) {
        try {
          await deleteTask(workspaceId, task.taskId);
          succeededIds.push(task.taskId);
        } catch {
          failedTitles.push(task.title);
        }
      }

      if (succeededIds.length > 0) {
        const ids = new Set(succeededIds);
        setColumns((prev) => {
          const next: TaskColumns = { ...prev };
          for (const column of BOARD_COLUMN_ORDER) {
            next[column] = {
              ...prev[column],
              items: prev[column].items.filter((t) => !ids.has(t.taskId)),
            };
          }
          return next;
        });
        setSelectedTask((current) =>
          current && ids.has(current.taskId) ? null : current,
        );
      }

      if (failedTitles.length === 0) {
        message.success(`已移除 ${succeededIds.length} 个任务`);
      } else {
        message.warning(
          `${succeededIds.length} 个已移除，${failedTitles.length} 个失败`,
        );
      }
    },
    [workspaceId, message],
  );

  const handleBatchStatus = useCallback(
    async (tasks: TaskDto[], status: TaskStatusWire) => {
      const succeeded: TaskDto[] = [];
      const failedTitles: string[] = [];
      for (const task of tasks) {
        try {
          const updated = await updateTask(workspaceId, task.taskId, {
            expectedVersion: task.version,
            status,
          });
          succeeded.push(updated);
        } catch {
          failedTitles.push(task.title);
        }
      }

      for (const updated of succeeded) {
        handleSaved(updated);
      }

      if (failedTitles.length === 0) {
        message.success(
          `已更新 ${succeeded.length} 个任务状态为 ${TASK_STATUS_LABELS[status]}`,
        );
      } else {
        message.warning(
          `${succeeded.length} 个已更新，${failedTitles.length} 个失败`,
        );
      }
    },
    [workspaceId, handleSaved, message],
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
            message.error(parsed.body?.message ?? '自动调度设置失败');
          }
        }
      },
      onCommand: handleCommand,
    }),
    [handleCommand, handleSaved, message, reconcileTask, workspaceId],
  );

  // ─── 派生：Agent 名称映射 + 搜索/快捷过滤 + 表格数据 ──────────────────
  const agentNameMap = useMemo<Record<string, string>>(() => {
    const map: Record<string, string> = {};
    for (const agent of agents) {
      const label = agent.displayName || agent.name;
      if (label) {
        map[agent.agentId] = label;
      }
    }
    return map;
  }, [agents]);

  const searchLower = filters.search.trim().toLowerCase();
  const hasLocalFilter =
    Boolean(searchLower) || filters.onlyBlocked || filters.onlyAutoDispatch;
  const hasAnyFilter =
    hasLocalFilter || Boolean(filters.priority) || Boolean(filters.agentId);

  const matchesLocalFilters = useCallback(
    (task: TaskDto) => {
      if (filters.onlyBlocked && task.status !== 'Blocked') return false;
      if (filters.onlyAutoDispatch && !task.autoDispatchEnabled) return false;
      if (
        searchLower &&
        !task.title.toLowerCase().includes(searchLower) &&
        !(task.description ?? '').toLowerCase().includes(searchLower)
      ) {
        return false;
      }
      return true;
    },
    [filters.onlyBlocked, filters.onlyAutoDispatch, searchLower],
  );

  const visibleColumns = useMemo<TaskColumns>(() => {
    if (!hasLocalFilter) return columns;
    const result = { ...columns };
    for (const column of BOARD_COLUMN_ORDER) {
      result[column] = {
        ...columns[column],
        items: columns[column].items.filter(matchesLocalFilters),
      };
    }
    return result;
  }, [columns, hasLocalFilter, matchesLocalFilters]);

  const allTasks = useMemo<TaskDto[]>(() => {
    const seen = new Set<string>();
    const merged: TaskDto[] = [];
    for (const column of BOARD_COLUMN_ORDER) {
      for (const task of columns[column].items) {
        if (seen.has(task.taskId)) continue;
        seen.add(task.taskId);
        merged.push(task);
      }
    }
    return merged;
  }, [columns]);

  const tableItems = useMemo(() => {
    if (!hasLocalFilter) return allTasks;
    return allTasks.filter(matchesLocalFilters);
  }, [allTasks, hasLocalFilter, matchesLocalFilters]);

  const syncing = BOARD_COLUMN_ORDER.some((column) => {
    const slice = columns[column];
    return column !== 'Done' && (slice.loading || slice.failed || slice.hasMore ||
      slice.items.length !== slice.totalCount || slice.items.some((task) => !task.executionView?.isComplete));
  });
  const remaining = BOARD_COLUMN_ORDER.filter((column) => columns[column].hasMore);

  const blockedCount = useMemo(
    () => allTasks.filter((task) => task.status === 'Blocked').length,
    [allTasks],
  );

  const totalServerCount = useMemo(
    () =>
      BOARD_COLUMN_ORDER.reduce(
        (sum, column) => sum + columns[column].totalCount,
        0,
      ),
    [columns],
  );

  const agentOptions = useMemo(
    () =>
      agents.map((agent) => ({
        value: agent.agentId,
        label: agent.displayName || agent.name || agent.agentId,
      })),
    [agents],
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

  const selectedEvents = selectedTask
    ? eventsByTask[selectedTask.taskId] ?? []
    : [];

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
          <Segmented
            size="small"
            value={topSection}
            onChange={(value) => setTopSection(value as TopSection)}
            options={[
              {
                label: (
                  <Space size={4}>
                    <ApartmentOutlined />
                    <span>运行与任务流</span>
                  </Space>
                ),
                value: 'runs',
              },
              {
                label: (
                  <Space size={4}>
                    <ControlOutlined />
                    <span>Workflow 编排器</span>
                  </Space>
                ),
                value: 'studio',
              },
              {
                label: (
                  <Space size={4}>
                    <ThunderboltOutlined />
                    <span>事件与 Hook</span>
                  </Space>
                ),
                value: 'events',
              },
            ]}
          />
          <span className={styles.summaryStrip}>
            <span>共 {totalServerCount}</span>
            <span className={styles.summaryItem}>
              <span
                className={styles.summaryDot}
                style={{ background: 'var(--pudding-status-running)' }}
              />
              {syncing ? '同步中' : tableItems.filter((task) => task.executionView?.boardBucket === 'Running').length}
            </span>
            {blockedCount > 0 && (
              <span
                className={styles.summaryItem}
                style={{ color: 'var(--pudding-chat-danger)' }}
              >
                <span
                  className={styles.summaryDot}
                  style={{ background: 'var(--pudding-chat-danger)' }}
                />
                阻塞 {blockedCount}
              </span>
            )}
          </span>
        </div>

        <Space size={8} wrap>
          <Button
            size="small"
            icon={<ControlOutlined />}
            onClick={() => setSchedulerOpen(true)}
          >
            调度中心
          </Button>
          {viewMode !== 'pipeline' && remaining.length > 0 && (
            <Button size="small" loading={remaining.some((c) => columns[c].loadingMore)}
              onClick={() => remaining.forEach((c) => void loadMore(c))}>
              加载更多任务
            </Button>
          )}
          <Button size="small" icon={<ReloadOutlined />} onClick={() => loadSnapshot()}>
            刷新
          </Button>
          <Button
            size="small"
            type="primary"
            icon={<PlusOutlined />}
            onClick={() => setLaunchOpen(true)}
            data-testid="open-workflow-launch-btn"
          >
            发起任务 / Workflow
          </Button>
        </Space>
      </div>

      {/* ── 二级子视图与筛选条（仅「运行与任务流」展示，编排器/事件页 100% 留给大画布） ── */}
      {topSection === 'runs' && (
      <div className={styles.toolbar}>
        <div className={styles.toolbarLeft}>
          <Segmented
            size="small"
            value={viewMode}
            onChange={(value) => setViewMode(value as ViewMode)}
            options={[
              { label: '流水线运行', value: 'pipeline' },
              { label: '任务看板', value: 'board' },
              { label: '任务列表', value: 'table' },
            ]}
          />
          {viewMode !== 'pipeline' && (
            <>
              <Select
                allowClear
                placeholder="优先级"
                style={{ width: 108 }}
                options={PRIORITY_OPTIONS}
                value={filters.priority}
                onChange={(value?: TaskPriorityWire) =>
                  setFilters((prev) => ({ ...prev, priority: value }))
                }
              />
              <Select
                allowClear
                showSearch
                optionFilterProp="label"
                placeholder="Agent"
                style={{ width: 184 }}
                options={agentOptions}
                value={filters.agentId}
                onChange={(value?: string) =>
                  setFilters((prev) => ({ ...prev, agentId: value }))
                }
              />
              <Input.Search
                allowClear
                placeholder="搜索标题/描述"
                style={{ width: 220 }}
                value={filters.search}
                onChange={(e) =>
                  setFilters((prev) => ({ ...prev, search: e.target.value }))
                }
              />
            </>
          )}
        </div>

        {viewMode !== 'pipeline' && (
          <div className={styles.toolbarRight}>
            <button
              type="button"
              className={cx(
                styles.quickFilterBtn,
                filters.onlyAutoDispatch && styles.quickFilterBtnActive,
              )}
              aria-pressed={filters.onlyAutoDispatch}
              onClick={() =>
                setFilters((prev) => ({
                  ...prev,
                  onlyAutoDispatch: !prev.onlyAutoDispatch,
                }))
              }
            >
              自动调度
            </button>
            {blockedCount > 0 && (
              <button
                type="button"
                className={cx(
                  styles.quickFilterBtn,
                  filters.onlyBlocked && styles.quickFilterDangerActive,
                )}
                aria-pressed={filters.onlyBlocked}
                onClick={() =>
                  setFilters((prev) => ({
                    ...prev,
                    onlyBlocked: !prev.onlyBlocked,
                  }))
                }
              >
                仅看阻塞 ({blockedCount})
              </button>
            )}
            {hasAnyFilter && (
              <Button
                type="link"
                size="small"
                onClick={() =>
                  setFilters({
                    search: '',
                    onlyBlocked: false,
                    onlyAutoDispatch: false,
                  })
                }
              >
                清空筛选
              </Button>
            )}
          </div>
        )}
      </div>
      )}

      {/* ── 内容槽：纯 flex 撑满剩余高度，避免外层+列内双滚动条 ─────────── */}
      <div data-testid="tasks-content-slot" className={styles.contentSlot}>
        {topSection === 'studio' ? (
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
              setViewMode('pipeline');
            }}
          />
        ) : viewMode === 'board' ? (
          <TaskBoard
            columns={visibleColumns}
            syncing={syncing}
            actions={actions}
            onLoadMore={loadMore}
            agentNameMap={agentNameMap}
          />
        ) : viewMode === 'table' ? (
          <TaskTable
            items={tableItems}
            agentNameMap={agentNameMap}
            onOpen={setSelectedTask}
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
            setViewMode('pipeline');
          }
        }}
      />

      <TaskEditorDrawer
        open={editorOpen}
        workspaceId={workspaceId}
        task={editingTask}
        agents={agents}
        onClose={() => setEditorOpen(false)}
        onSaved={handleSaved}
      />

      <SchedulerDrawer
        open={schedulerOpen}
        workspaceId={workspaceId}
        onClose={() => setSchedulerOpen(false)}
        onReconciled={() => void loadSnapshot()}
      />

      <TaskDetailsDrawer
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
          setViewMode('pipeline');
        }}
        onRunNow={(task) => setAssignment({ task, mode: 'runNow' })}
        onCommand={handleCommand}
        onDeleted={handleDeleted}
        onChanged={(updated) => {
          handleSaved(updated);
          setSelectedTask(updated);
        }}
      />

      <AssignmentModal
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
              applyCommandResult(result);
              message.success('已标记失败');
              setMarkFailed(null);
            } catch (error) {
              message.error(parseTaskError(error).body?.message ?? '标记失败');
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

function AssignmentModal({
  open,
  mode,
  task,
  agents,
  onCancel,
  onSubmit,
}: {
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
    await onSubmit(agentId, mode === 'runNow' ? windowDecision : undefined);
    setSubmitting(false);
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
      okButtonProps={{ disabled: !agentId }}
    >
      {task && (
        <div style={{ marginBottom: 12 }}>
          <Text strong>{task.title}</Text>
        </div>
      )}
      <Space direction="vertical" style={{ width: '100%' }}>
        <div>
          <Text>目标 Agent（必选）</Text>
          <Select
            showSearch
            optionFilterProp="label"
            placeholder="选择 Agent"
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
