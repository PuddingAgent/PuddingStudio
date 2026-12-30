import { useViewportMode } from '@/hooks/useViewportMode';
import { MobileTaskCards } from './MobileTaskCards';
import { AddSubtask } from './Subtasks';
import { useFoldPreference, useTaskFamilies } from './useTaskFamilies';
import { DependencyStatus, ParentDagLink, TaskDagContext } from './TaskDagContext';
import { BatchPolicyDialog } from './BatchPolicyDialog';
import { readOnlyHint } from '@/components/tasks/stageShared';
import { canDispatchTask } from '@/components/tasks/feedbackQueues';
import { BulkMenu, TaskBulk, type TaskOperations } from './TaskBulk';
import { dragType } from './TaskNavigator';
import {
  labelColors,
  readiness,
  TASK_SORT_OPTIONS,
  taskTree,
  type TaskRow,
} from './workbench';
import type { TaskSortMode, useTaskSortPreference } from '@/components/tasks/taskSort';
import { DefectBadges, formatTaskDisplayKey, TaskNodeBadge } from '@/components/tasks/taskDisplay';
import {
  resolvePredecessorPills,
  SubtaskPredecessorPills,
  SubtaskProgressCell,
} from './taskDisplay';
import { useTaskBoardStyles } from './styles';
import { DeleteOutlined, ExportOutlined, MoreOutlined, SortAscendingOutlined, SortDescendingOutlined } from '@ant-design/icons';
import { Alert, App, Button, Checkbox, Dropdown, Select, Space, Tag, Tooltip, Typography } from 'antd';
import type { MenuProps } from 'antd';
import type { ColumnsType } from 'antd/es/table';
import React, { useEffect, useMemo, useRef, useState } from 'react';
import dayjs from 'dayjs';
import { PuddingDataTable, PuddingStatusBadge } from '@/components';
import type { PuddingStatusTone } from '@/components';
import {
  TASK_PRIORITY_LABELS,
  TASK_STATUS_LABELS,
  TASK_STATUS_WIRES,
  type TaskDto,
  type TaskStatusWire,
} from './types';

import type { TaskPipelineRunRecord } from '@/services/platform/pipelineTypes';
import { progress } from '@/components/tasks/taskProgress';
import { canApplyCommand } from '@/services/platform/taskCommands';
import { endedTask } from '@/components/tasks/taskProgress';
import { taskStatusOption } from '@/services/platform/taskStatus';
import { executor } from '@/services/platform/taskExecution';
import {
  compareTaskDates,
  useTaskTableView,
} from './TaskTableViewSettings';

const { Text } = Typography;

export const TASK_TABLE_NARROW_BREAKPOINT = 1366;

const PRIORITY_COLORS: Record<TaskDto['priority'], string> = {
  p0: 'red',
  p1: 'orange',
  p2: 'blue',
  p3: 'default',
};

function statusTone(status: TaskStatusWire): PuddingStatusTone {
  switch (status) {
    case 'Completed':
      return 'success';
    case 'Failed':
    case 'Blocked':
      return 'danger';
    case 'InProgress':
    case 'Reserved':
    case 'Assigned':
      return 'accent';
    case 'Deferred':
    case 'NeedsReview':
      return 'warning';
    default:
      return 'neutral';
  }
}

function formatUtc(value?: string): string {
  if (!value) return '—';
  const parsed = dayjs(value);
  return parsed.isValid() ? parsed.format('YYYY-MM-DD HH:mm') : '—';
}

// Use actual rendered order after sorting and tree expansion, including context loaded across cursors.
export function navigateRows(host: HTMLElement | null, from: string | undefined, delta: -1 | 1) {
  const rows = Array.from(host?.querySelectorAll<HTMLElement>('tbody tr[data-row-key], article[data-row-key]') ?? [])
    .filter(row => !row.hidden && row.style.display !== 'none' && !row.hasAttribute('data-context-parent'));
  const index = rows.findIndex(row => row.dataset.rowKey === from);
  const row = index < 0 && delta < 0 ? rows.at(-1) : rows[index + delta];
  const button = row?.querySelector<HTMLButtonElement>('[data-task-open]');
  if (button) {
    button.click();
    button.focus({ preventScroll: true });
    row?.scrollIntoView?.({ block: 'nearest' });
  }
}

export interface TaskTableProps {
  sort?: ReturnType<typeof useTaskSortPreference>;
  workspaceId?: string;
  filtered?: boolean;
  source?: TaskDto[];
  selectedId?: string;
  onChanged?: (task: TaskDto) => void;
  readOnly?: boolean;
  onPolicyChanged?: () => void;
  items: TaskDto[];
  workbench?: {
    ops: TaskOperations;
    selectedId?: string;
    selected: React.Key[];
    select: (keys: React.Key[]) => void;
    drag: (tasks: TaskDto[]) => void;
    toolbar: React.ReactNode;
  };
  loading?: boolean;
  detailsOpen?: boolean;
  latest?: Map<string, TaskPipelineRunRecord>;
  emptyText?: React.ReactNode;
  agentNameMap?: Record<string, string>;
  onOpen: (task: TaskDto) => void;
  onOpenTaskById?: (taskId: string) => void;
  onOpenTab?: (task: TaskDto) => void;
  position?: React.MutableRefObject<{ key: string; top: number }>;
  positionKey?: string;
  loadMore?: () => void;
  /** 批量移除（智能删除：无历史 Backlog 硬删，其余归档软删）。 */
  onBatchRemove: (tasks: TaskDto[]) => void;
  /** 批量设置状态（逐任务 PATCH status，失败者单独提示）。 */
  onBatchStatus: (tasks: TaskDto[], status: TaskStatusWire) => void;
}

function RowMoreMenu({
  ops,
  record,
  onOpenTab,
  onArchive,
  onDelete,
  className,
}: {
  ops: TaskOperations;
  record: TaskDto;
  onOpenTab?: (task: TaskDto) => void;
  onArchive: (task: TaskDto) => void;
  onDelete: (task: TaskDto) => void;
  className?: string;
}) {
  const [open, setOpen] = useState(false);
  const { data, apply } = ops;
  const trigger = (
    <button
      type="button"
      className={className}
      aria-label={'更多操作 ' + record.title}
      title="更多操作"
      disabled={ops.busy}
      onClick={(e) => {
        e.stopPropagation();
        if (!open) setOpen(true);
      }}
    >
      <MoreOutlined />
    </button>
  );
  if (!open) return trigger;

  const moduleItems: MenuProps['items'] = [
    { key: 'module-clear', label: '未归类', onClick: () => apply([record], { clearModule: true }) },
    ...data.modules.map((m) => ({
      key: 'module-' + m.moduleId,
      label: m.name,
      onClick: () => apply([record], { moduleId: m.moduleId }),
    })),
  ];
  const milestoneItems: MenuProps['items'] = [
    { key: 'milestone-clear', label: '未排期', onClick: () => apply([record], { clearMilestone: true }) },
    ...data.milestones.map((m) => ({
      key: 'milestone-' + m.milestoneId,
      label: m.title,
      onClick: () => apply([record], { milestoneId: m.milestoneId }),
    })),
  ];
  const labelItems: MenuProps['items'] = data.labels.length
    ? data.labels.flatMap((t) => {
        const tag = (
          <Tag key={t.labelId} color={labelColors[t.colorToken]}>
            {t.name}
          </Tag>
        );
        return [
          { key: `label-add-${t.labelId}`, label: <>添加 {tag}</>, onClick: () => apply([record], { labelId: t.labelId, remove: false }) },
          { key: `label-rm-${t.labelId}`, label: <>移除 {tag}</>, onClick: () => apply([record], { labelId: t.labelId, remove: true }) },
        ];
      })
    : [{ key: 'label-empty', disabled: true, label: '先在左侧新建标签' }];

  const items: MenuProps['items'] = [
    ...(onOpenTab ? [{ key: 'open-tab', label: '在新标签页打开', onClick: () => onOpenTab(record) }] : []),
    { key: 'module', label: '修改模块', children: moduleItems },
    { key: 'milestone', label: '修改排期', children: milestoneItems },
    { key: 'labels', label: '管理标签', children: labelItems },
    ...(endedTask(record.status)
      ? [
          { type: 'divider' as const },
          {
            key: 'archive',
            label: '归档',
            disabled: ops.busy || !canApplyCommand(record.status, 'Archive'),
            onClick: () => onArchive(record),
          },
          {
            key: 'delete',
            label: '删除',
            danger: true,
            disabled: ops.busy,
            onClick: () => onDelete(record),
          },
        ]
      : []),
  ];

  return (
    <Dropdown
      open={open}
      onOpenChange={setOpen}
      trigger={['click']}
      disabled={ops.busy}
      menu={{ items, style: { maxHeight: '55vh', overflowY: 'auto' } }}
    >
      {trigger}
    </Dropdown>
  );
}

/** 紧凑列表视图（antd Table）+ 勾选批量操作（移除/设置状态）。 */
export const TaskTable: React.FC<TaskTableProps> = ({
  items, filtered = false, source, selectedId, onChanged, sort,
  workspaceId, readOnly, onPolicyChanged,
  workbench,
  loading,
  detailsOpen,
  latest,
  emptyText = '暂无任务',
  agentNameMap,
  onOpen, onOpenTaskById, onOpenTab, position, positionKey, loadMore,
  onBatchRemove,
  onBatchStatus,
}) => {
  const mobile = useViewportMode() === 'mobile';
  const { modal } = App.useApp();
  const { styles } = useTaskBoardStyles();
  const [narrowViewport, setNarrowViewport] = useState(
    () => window.innerWidth < TASK_TABLE_NARROW_BREAKPOINT,
  );
  useEffect(() => {
    const onResize = () =>
      setNarrowViewport(window.innerWidth < TASK_TABLE_NARROW_BREAKPOINT);
    window.addEventListener('resize', onResize);
    return () => window.removeEventListener('resize', onResize);
  }, []);
  const [keys, setKeys] = useState<React.Key[]>([]);
  const selectedRowKeys = workbench?.selected ?? keys;
  const setSelectedRowKeys = workbench?.select ?? setKeys;
  const ops = workbench?.ops;
  const data = ops?.data;
  const dag = React.useContext(TaskDagContext);
  const workspace = workspaceId ?? items[0]?.workspaceId ?? '';
  const localSort = useState<TaskSortMode>('number_desc');
  const [sortMode, setSortMode] = sort ?? localSort;
  const treeOrder = sort ? 'catalog' : sortMode;
  const family = useTaskFamilies(workspace, items, filtered, source);
  const isContextParent = (task: TaskDto) =>
    filtered && !task.parentTaskId && !family.hits.has(task.taskId);
  const [hitsOnly, setHitsOnly] = useState(false);
  // 卡片没有分组表头，筛选时直接平铺命中项，避免父卡混入多选。
  const flat = filtered && (mobile || hitsOnly);
  const tree = useMemo<TaskRow[]>(
    () => flat ? items : taskTree(family.visible, data?.dependencies ?? new Map(), treeOrder),
    [flat, items, family.visible, data?.dependencies, treeOrder],
  );
  const allTasksById = useMemo(() => {
    const map = new Map<string, TaskDto>();
    for (const t of source ?? []) map.set(t.taskId, t);
    for (const t of items) map.set(t.taskId, t);
    for (const t of family.all) map.set(t.taskId, t);
    return map;
  }, [source, items, family.all]);
  const [expanded, saveExpanded] = useFoldPreference(workspace, workbench ? 'list' : 'table');
  const parents = tree.filter(t => t.children?.length);
  const auto = filtered ? parents.filter(t => t.children?.some(c => family.hits.has(c.taskId))).map(t => t.taskId) : [];
  // Search is a temporary view. Explicit toggles are honored without overwriting the normal view.
  const [override, setOverride] = useState<{ key?: string; ids: string[] }>();
  const expandedKeys = new Set(filtered && override && override.key === positionKey ? override.ids : [...expanded, ...auto]);
  const allOpen = parents.every(t => expandedKeys.has(t.taskId));
  function updateExpanded(ids: string[]) {
    if (filtered) setOverride({ key: positionKey, ids });
    else saveExpanded(ids);
  }
  function toggle(id: string, open: boolean) {
    if (open) expandedKeys.add(id);
    else expandedKeys.delete(id);
    updateExpanded([...expandedKeys]);
  }
  function childTools(record: TaskRow) {
    if (record.parentTaskId) return null;
    return (
      <>
        {!readOnly && onChanged && (
          <AddSubtask
            parent={record}
            onChanged={(child) => {
              toggle(record.taskId, true);
              onChanged(child);
            }}
          />
        )}
      </>
    );
  }
  const [batchStatus, setBatchStatus] = useState<TaskStatusWire | undefined>(
    undefined,
  );
  // 表格自身的滚动宿主：表头 sticky 以它为滚动容器（而非模态 body）。
  // 祖先高度全部未解析时，本容器仍有 minHeight 240 与 overflow:auto ⇒ 内容不会消失。
  const scrollHostRef = useRef<HTMLDivElement>(null);
  const [batchTasks, setBatchTasks] = useState<TaskDto[]>();
  // Cursor pagination appends rows. Operate only on loaded, expanded rows, retaining other selections.
  const visibleRows = tree.flatMap(row =>
    expandedKeys.has(row.taskId) && row.children ? [row, ...row.children] : [row],
  );
  const pageKeys = visibleRows.filter(row => !filtered || family.hits.has(row.taskId)).map(row => row.taskId);
  const selectedKeys = new Set(selectedRowKeys.map(String));
  const pageCount = pageKeys.filter(id => selectedKeys.has(id)).length;
  const selectPage = (action: 'all' | 'none' | 'invert') => {
    const next = new Set(selectedKeys);
    for (const id of pageKeys) {
      if (action === 'none' || (action === 'invert' && next.has(id))) next.delete(id);
      else next.add(id);
    }
    setSelectedRowKeys([...next]);
  };
  React.useEffect(() => {
    if (workbench) return;
    function arrow(event: KeyboardEvent) {
      if (event.defaultPrevented || event.isComposing || event.altKey || event.ctrlKey || event.metaKey ||
        !['ArrowUp', 'ArrowDown'].includes(event.key)) return;
      const target = event.target;
      const host = scrollHostRef.current;
      if (!host || !(target instanceof HTMLElement) || target.isContentEditable ||
        target.closest('input, textarea, select, [role=combobox], [role=menu], [role=tablist]') ||
        document.querySelector('.ant-dropdown:not(.ant-dropdown-hidden), .ant-popover:not(.ant-popover-hidden)')) return;
      if (target !== document.body && !host.contains(target) &&
        !(detailsOpen && target.closest('[aria-label="任务详情"]'))) return;
      const id = target.closest<HTMLElement>('[data-row-key]')?.dataset.rowKey ?? selectedId;
      event.preventDefault();
      navigateRows(host, id, event.key === 'ArrowUp' ? -1 : 1);
    }
    document.addEventListener('keydown', arrow);
    return () => document.removeEventListener('keydown', arrow);
  }, [workbench, selectedId, detailsOpen]);
  const sentinel = useRef<HTMLDivElement>(null);
  React.useLayoutEffect(() => {
    const host = scrollHostRef.current;
    if (!host || !position || !positionKey) return;
    host.scrollTop = position.current.key === positionKey ? position.current.top : 0;
    return () => { position.current = { key: positionKey, top: host.scrollTop }; };
  }, [position, positionKey]);
  React.useEffect(() => {
    if (!sentinel.current || !loadMore || typeof IntersectionObserver === 'undefined') return;
    const observer = new IntersectionObserver(entries => {
      if (entries.some(entry => entry.isIntersecting)) loadMore();
    }, { root: scrollHostRef.current });
    observer.observe(sentinel.current);
    return () => observer.disconnect();
  }, [loadMore]);
  // The parent keeps this table mounted and keys it by the full catalog query.
  // Restore only that query's position if a background refresh moved the scroll host.
  React.useLayoutEffect(() => {
    const host = scrollHostRef.current;
    if (!detailsOpen || !host) return;
    const top = host.scrollTop;
    return () => { host.scrollTop = top; };
  }, [detailsOpen]);

  // 选中行可能因刷新/翻页而消失，始终基于当前 items 解析。
  const selectedTasks = useMemo(() => {
    const keySet = new Set(selectedRowKeys.map(String));
    return family.all.filter((task) => keySet.has(task.taskId) && !isContextParent(task));
  }, [family.all, family.hits, filtered, selectedRowKeys]);
  const parentIds = new Set(parents.map(t => t.taskId));
  const selectedParents = new Set(selectedTasks.filter(t => t.childCount || parentIds.has(t.taskId)).map(t => t.taskId));
  const childIds = family.all.filter(t => t.parentTaskId && selectedParents.has(t.parentTaskId)).map(t => t.taskId);

  const confirmRemove = (row?: TaskDto) => {
    const tasks = row ? [row] : selectedTasks;
    if (!tasks.length) return;
    modal.confirm({
      title: row ? `删除任务「${row.title}」？` : `移除所选 ${selectedTasks.length} 个任务？`,
      content:
        '无历史 Backlog 任务将永久删除；其余任务将归档（软删除，保留审计历史）。',
      okText: row ? '确认删除' : '移除',
      okType: 'danger',
      cancelText: '取消',
      onOk: () => {
        if (!row) setSelectedRowKeys([]);
        return onBatchRemove(tasks);
      },
    });
  };

  const applyBatchStatus = () => {
    if (!batchStatus || selectedTasks.length === 0) return;
    onBatchStatus(selectedTasks, batchStatus);
    setSelectedRowKeys([]);
    setBatchStatus(undefined);
  };

  const columns: ColumnsType<TaskDto> = [
    {
      title: '编号',
      key: 'displayKey',
      width: 88,
      sorter: true,
      sortOrder:
        sortMode === 'number_desc'
          ? 'descend'
          : sortMode === 'number_asc'
            ? 'ascend'
            : null,
      render: (_, record) => (
        <span
          data-task-display-key
          style={{
            fontFamily: "'Cascadia Code', 'Fira Code', 'JetBrains Mono', monospace",
            fontSize: 12,
            fontWeight: record.parentTaskId ? 500 : 600,
            color: record.parentTaskId
              ? 'var(--pudding-chat-text-muted)'
              : 'var(--pudding-chat-text)',
            whiteSpace: 'nowrap',
          }}
        >
          {formatTaskDisplayKey(record, dag?.nodes.get(record.taskId))}
        </span>
      ),
    },
    {
      title: '类型与标题',
      dataIndex: 'title',
      key: 'title',
      minWidth: 260,
      render: (title: string, record: TaskRow) => {
        if (isContextParent(record)) {
          return (
            <span style={{ display: 'inline-flex', alignItems: 'center', maxWidth: '100%', color: 'var(--pudding-chat-text-muted)' }}>
              <Tag style={{ flexShrink: 0 }}>仅作层级展示</Tag>
              <span title={title} style={{ overflow: 'hidden', whiteSpace: 'nowrap', textOverflow: 'ellipsis' }}>
                {title}
              </span>
            </span>
          );
        }
        const predPills = record.parentTaskId
          ? resolvePredecessorPills(
              record,
              dag?.nodes.get(record.taskId),
              dag?.nodes,
              data?.dependencies.get(record.taskId),
              allTasksById,
            )
          : [];
        if (workbench && ops && data) {
          const moduleName = data.modules.find((m) => m.moduleId === record.moduleId)?.name;
          const milestoneTitle = data.milestones.find((m) => m.milestoneId === record.milestoneId)?.title;
          const taskLabels = data.labelsByTask.get(record.taskId) ?? [];
          const visibleLabels = taskLabels.slice(0, 2);
          const extraLabelCount = taskLabels.length - visibleLabels.length;
          const isEnded = endedTask(record.status);
          const hasSummary =
            predPills.length > 0 ||
            !!moduleName ||
            !!milestoneTitle ||
            visibleLabels.length > 0;
          const hasInlineActions =
            (!record.parentTaskId && !readOnly && !!onChanged) ||
            !!onOpenTab ||
            isEnded ||
            !record.parentTaskId;

          return (
            <div className={styles.tableTitleCell} data-testid="task-title-cell">
              <div className={styles.tableTitleRow}>
                <span style={{ flexShrink: 0, display: 'inline-flex', alignItems: 'center', marginTop: 1 }}>
                  <TaskNodeBadge nodeId={record.nodeOverride} />
                  <DefectBadges
                    workItemKind={record.workItemKind}
                    defectSeverity={record.defectSeverity}
                    showKindForNonDefect
                    compact
                  />
                </span>
                <button
                  type="button"
                  data-task-open
                  className={styles.tableTitleBtn}
                  title={title}
                  onClick={() => onOpen(record)}
                >
                  {title}
                </button>
                {record.autoDispatchEnabled && (
                  <Tag color="purple" style={{ marginInlineEnd: 0, fontSize: 11, lineHeight: '16px', flexShrink: 0 }}>
                    自动
                  </Tag>
                )}
              </div>
              {(hasSummary || hasInlineActions) && (
                <div className={styles.tableMetaRow} data-testid="task-meta-row">
                  <div className={styles.tableMetaSummary}>
                    {predPills.length > 0 && (
                      <SubtaskPredecessorPills
                        pills={predPills}
                        onOpenTask={onOpen}
                        onOpenTaskById={onOpenTaskById}
                      />
                    )}
                    {moduleName && (
                      <span className={styles.tableMetaChip} title={'模块：' + moduleName}>
                        {moduleName}
                      </span>
                    )}
                    {milestoneTitle && (
                      <span className={styles.tableMetaChip} title={'排期：' + milestoneTitle}>
                        {moduleName ? '· ' + milestoneTitle : milestoneTitle}
                      </span>
                    )}
                    {visibleLabels.map((t) => (
                      <Tag
                        key={t.labelId}
                        color={labelColors[t.colorToken]}
                        style={{ marginInlineEnd: 0, fontSize: 11, lineHeight: '16px', paddingInline: 5 }}
                      >
                        {t.name}
                      </Tag>
                    ))}
                    {extraLabelCount > 0 && (
                      <span className={styles.tableMetaChip}>+{extraLabelCount}</span>
                    )}
                  </div>
                  <div className={styles.tableRowActions}>
                    {childTools(record)}
                    <ParentDagLink task={record} />
                    {onOpenTab && (
                      <button
                        type="button"
                        data-row-hover-action
                        className={styles.rowIconBtn}
                        aria-label={`在标签页打开 ${title}`}
                        title="在新标签页打开"
                        onClick={() => onOpenTab(record)}
                      >
                        <ExportOutlined />
                      </button>
                    )}
                    {isEnded && (
                      <>
                        <button
                          type="button"
                          className={styles.cellButton}
                          aria-label={'归档 ' + title}
                          disabled={ops.busy || !canApplyCommand(record.status, 'Archive')}
                          onClick={() => ops.apply([record], { archive: true })}
                        >
                          归档
                        </button>
                        <button
                          type="button"
                          className={styles.cellButton}
                          aria-label={'删除 ' + title}
                          disabled={ops.busy}
                          onClick={() => confirmRemove(record)}
                        >
                          删除
                        </button>
                      </>
                    )}
                    <RowMoreMenu
                      ops={ops}
                      record={record}
                      onOpenTab={onOpenTab}
                      onArchive={(t) => ops.apply([t], { archive: true })}
                      onDelete={(t) => confirmRemove(t)}
                      className={styles.rowIconBtn}
                    />
                  </div>
                </div>
              )}
            </div>
          );
        }

        const hasSubRow =
          predPills.length > 0 ||
          (!record.parentTaskId && !readOnly && !!onChanged) ||
          !record.parentTaskId;
        return (
          <div className={styles.tableTitleCell} data-testid="task-title-cell">
            <div className={styles.tableTitleRow}>
              <span style={{ flexShrink: 0, display: 'inline-flex', alignItems: 'center', marginTop: 1 }}>
                <TaskNodeBadge nodeId={record.nodeOverride} />
                <DefectBadges
                  workItemKind={record.workItemKind}
                  defectSeverity={record.defectSeverity}
                  showKindForNonDefect={record.workItemKind !== 'task'}
                  compact
                />
              </span>
              <Tooltip title={title} mouseEnterDelay={0.4}>
                <button
                  type="button"
                  data-task-open
                  className={styles.tableTitleBtn}
                  onClick={() => onOpen(record)}
                >
                  {title}
                </button>
              </Tooltip>
              {record.autoDispatchEnabled && (
                <Tag color="purple" style={{ marginInlineEnd: 0, fontSize: 11, lineHeight: '16px', flexShrink: 0 }}>
                  自动
                </Tag>
              )}
            </div>
            {hasSubRow && (
              <div className={styles.tableMetaRow} data-testid="task-meta-row">
                <div className={styles.tableMetaSummary}>
                  {predPills.length > 0 && (
                    <SubtaskPredecessorPills
                      pills={predPills}
                      onOpenTask={onOpen}
                      onOpenTaskById={onOpenTaskById}
                    />
                  )}
                </div>
                <div className={styles.tableRowActions}>
                  {childTools(record)}
                  <ParentDagLink task={record} />
                </div>
              </div>
            )}
          </div>
        );
      },
    },
    {
      title: '子任务进度',
      key: 'subtaskProgress',
      width: 104,
      render: (_, record: TaskRow) => (
        <SubtaskProgressCell task={record} childrenTasks={record.children} />
      ),
    },
    {
      title: '波次',
      key: 'wave',
      width: 72,
      render: (_, task) => {
        const node = dag?.nodes.get(task.taskId);
        return node ? <Tag color="blue">W{node.waveIndex}</Tag> : '—';
      },
    },
    {
      title: '依赖状态',
      key: 'dependencies',
      width: 120,
      render: (_, task) => <DependencyStatus task={task} />,
    },
    {
      title: '并行组',
      key: 'parallelGroup',
      width: 116,
      ellipsis: true,
      render: (_, task) => dag?.nodes.get(task.taskId)?.parallelGroup || task.parallelGroup || '—',
    },
    {
      title: '优先级',
      dataIndex: 'priority',
      key: 'priority',
      sorter: true,
      sortOrder: sortMode === 'priority_asc' ? 'ascend' : null,
      width: 70,
      render: (priority: TaskDto['priority'], task) => ops ? (
        <BulkMenu ops={ops} tasks={[task]} field="priority">
          <button type="button" className={styles.cellButton} aria-label={'修改优先级 ' + task.title}>
            <Tag color={PRIORITY_COLORS[priority]}>{TASK_PRIORITY_LABELS[priority]}</Tag>
          </button>
        </BulkMenu>
      ) : (
        <Tag color={PRIORITY_COLORS[priority]}>
          {TASK_PRIORITY_LABELS[priority]}
        </Tag>
      ),
    },
    {
      title: '原始状态',
      dataIndex: 'status',
      key: 'status',
      width: 145,
      render: (status: TaskStatusWire) => (
        <PuddingStatusBadge tone={statusTone(status)}>
          {TASK_STATUS_LABELS[status]}
        </PuddingStatusBadge>
      ),
    },
    {
      title: '进展 / 结果',
      key: 'boardColumn',
      width: 138,
      ellipsis: true,
      render: (_, task) => {
        const state = !dag && readiness(task, data?.dependencies.get(task.taskId));
        if (state) return <Tooltip title={state.ids.map(id => allTasksById.get(id)?.title ?? '关联任务').join('、')}>
          <Tag color={state.color}>{state.name}{state.ids.length > 0 && ' · ' + state.ids.length}</Tag>
        </Tooltip>;
        const info = progress(task, latest?.get(task.taskId));
        const text = info.node ? `${info.node} · ${info.label}` : info.label;
        return <span title={text}>{text}</span>;
      },
    },
    {
      title: '执行者',
      key: 'agent',
      width: 128,
      ellipsis: true,
      render: (_, task) => {
        const owner = executor(task, (id) => agentNameMap?.[id] || id);
        if (ops && canDispatchTask(task) && task.status === 'Ready') return <BulkMenu ops={ops} tasks={[task]} field="agent">
          <button type="button" className={styles.cellButton} aria-label={'指派 ' + task.title}>{owner.label}</button>
        </BulkMenu>;
        return (
          <Tooltip title={owner.label}>
            <span>{owner.label}</span>
          </Tooltip>
        );
      },
    },
    {
      title: '创建时间',
      dataIndex: 'createdAtUtc',
      key: 'createdAt',
      sorter: true,
      sortOrder: sortMode === 'created_desc' ? 'descend' : null,
      width: 132,
      render: (createdAt: string) => formatUtc(createdAt),
    },
    {
      title: '截止',
      dataIndex: 'dueAtUtc',
      key: 'due',
      sorter: (a, b) => compareTaskDates(a.dueAtUtc, b.dueAtUtc),
      width: 132,
      render: (due?: string) => formatUtc(due),
    },
    {
      title: '更新时间',
      dataIndex: 'updatedAtUtc',
      key: 'updatedAt',
      sorter: true,
      sortOrder: sortMode === 'updated_desc' ? 'descend' : null,
      width: 132,
      render: (updatedAt: string) => formatUtc(updatedAt),
    },
  ];
  const { visibleColumns, settings } = useTaskTableView(columns);
  const effectiveColumns = useMemo(() => {
    if (workbench && detailsOpen) {
      return visibleColumns.filter((c) =>
        ['displayKey', 'title', 'priority', 'boardColumn'].includes(String(c.key)),
      );
    }
    if (narrowViewport) {
      return visibleColumns.filter((c) => String(c.key) !== 'createdAt');
    }
    return visibleColumns;
  }, [workbench, detailsOpen, narrowViewport, visibleColumns]);
  // 标题横跨其后的所有可见列，不渲染父任务的优先级、状态或行内操作。
  const groupedColumns: ColumnsType<TaskDto> = effectiveColumns.map((column, index) => ({
    ...column,
    onCell: task => {
      if (!isContextParent(task)) return {};
      if (column.key === 'displayKey') return { style: { background: 'inherit' } };
      return column.key === 'title'
        ? { colSpan: effectiveColumns.length - index, style: { background: 'inherit' } }
        : { colSpan: 0 };
    },
  }));

  const handleTableSortChange = (
    _: unknown,
    __: unknown,
    sorter: { columnKey?: React.Key; order?: 'ascend' | 'descend' | null } | Array<{ columnKey?: React.Key; order?: 'ascend' | 'descend' | null }>,
  ) => {
    const active = Array.isArray(sorter) ? sorter[0] : sorter;
    if (!active?.columnKey) return;
    const key = String(active.columnKey);
    if (key === 'displayKey') {
      setSortMode(sortMode === 'number_desc' ? 'number_asc' : 'number_desc');
    } else if (key === 'createdAt') {
      setSortMode(sortMode === 'created_desc' ? 'number_desc' : 'created_desc');
    } else if (key === 'updatedAt') {
      setSortMode(sortMode === 'updated_desc' ? 'number_desc' : 'updated_desc');
    } else if (key === 'priority') {
      setSortMode(sortMode === 'priority_asc' ? 'number_desc' : 'priority_asc');
    }
  };

  return (
    <div
      style={{
        display: 'flex',
        flexDirection: 'column',
        height: '100%',
        minHeight: 0,
      }}
    >
      <div className={styles.tableTools}>
        {workbench?.toolbar}
        {!mobile && family.visible.some(isContextParent) && (
          <Button size="small" aria-pressed={hitsOnly} onClick={() => setHitsOnly(!hitsOnly)}>
            {hitsOnly ? '显示父任务' : '仅看命中项'}
          </Button>
        )}
        {!!parents.length && <Button size="small" onClick={() => updateExpanded(allOpen ? [] : parents.map(t => t.taskId))}>
          {allOpen ? '全部折叠' : '全部展开'}
        </Button>}
        {family.failed && <Alert type="warning" message="关联任务未加载完整。"
          action={<Button size="small" onClick={family.reload}>重试</Button>} />}
        {readOnly ? <Text type="secondary">{readOnlyHint}</Text> : <>
          <Button size="small" disabled={loading || ops?.busy} onClick={() => selectPage('all')}>全选当前页</Button>
          <Button size="small" disabled={loading || ops?.busy} onClick={() => selectPage('invert')}>反选</Button>
        </>}
        <div style={{ marginLeft: 'auto', display: 'inline-flex', alignItems: 'center', gap: 6 }}>
          {!mobile && <Tooltip title={sortMode === 'number_asc' ? '当前编号正序，点击切换为编号倒序（最新在前）' : '点击切换为编号正序'}>
            <Button
              size="small"
              aria-label="切换编号正倒序"
              icon={sortMode === 'number_asc' ? <SortAscendingOutlined /> : <SortDescendingOutlined />}
              onClick={() => setSortMode(sortMode === 'number_asc' ? 'number_desc' : 'number_asc')}
            >
              {sortMode === 'number_asc' ? '编号正序' : '编号倒序'}
            </Button>
          </Tooltip>}
          <Select<TaskSortMode>
            size={mobile ? 'middle' : 'small'}
            aria-label="排序方式"
            style={{ width: mobile ? 164 : 126 }}
            value={sortMode}
            onChange={(value) => setSortMode(value)}
            options={TASK_SORT_OPTIONS}
          />
          {!mobile && settings}
        </div>
      </div>
      {batchTasks && !readOnly && <BatchPolicyDialog workspace={workspaceId ?? batchTasks[0].workspaceId}
        tasks={batchTasks} close={() => setBatchTasks(undefined)} done={ids => {
          const updated = new Set(ids);
          setSelectedRowKeys(selectedRowKeys.filter(id => !updated.has(String(id))));
          setBatchTasks(undefined);
          onPolicyChanged?.();
        }} />}
      {!readOnly && selectedTasks.length > 0 && (
        <Space
          className={styles.batchBar}
          size={6}
          style={{
            order: 2,
            width: '100%',
            justifyContent: 'flex-end',
            flex: '0 0 auto',
          }}
          wrap
        >
          <Text type="secondary">已选 {selectedTasks.length} 项</Text>
          {!!selectedParents.size && <>
            <Text>其中 {selectedParents.size} 项含子任务</Text>
            <Button size="small" loading={family.pending} disabled={family.failed || ops?.busy}
              onClick={() => setSelectedRowKeys([...new Set([...selectedRowKeys, ...childIds])])}>
              同时选中其全部子任务
            </Button>
          </>}
          <Tooltip title="可同时调整优先级、开启或暂停自主推进">
            <Button type="primary" size="small" disabled={ops?.busy} onClick={() => setBatchTasks(selectedTasks)}>
              批量设置调度策略模板
            </Button>
          </Tooltip>
          {ops && <TaskBulk ops={ops} tasks={selectedTasks} />}
          <Button size="small" onClick={() => setSelectedRowKeys([])}>清空选择</Button>
          <Select<TaskStatusWire>
            size="small"
            allowClear
            placeholder="批量设置状态"
            style={{ width: 160 }}
            value={batchStatus}
            onChange={(value?: TaskStatusWire) => setBatchStatus(value)}
            options={TASK_STATUS_WIRES.map(value => ({ value, label: taskStatusOption(value) }))}
          />
          <Button
            type="primary"
            disabled={!batchStatus || ops?.busy}
            onClick={applyBatchStatus}
            size="small"
            data-testid="batch-status-apply"
          >
            应用状态
          </Button>
          <Button
            danger
            icon={<DeleteOutlined />}
            onClick={() => confirmRemove()}
            disabled={ops?.busy}
            size="small"
            data-testid="batch-remove"
          >
            移除所选
          </Button>
        </Space>
      )}
      <div
        ref={scrollHostRef}
        data-testid="tasks-table-scroll-host"
        style={{ flex: '1 1 auto', minHeight: mobile ? 0 : 240, overflow: 'auto' }}
      >
        {mobile ? (
          <MobileTaskCards rows={visibleRows} expanded={expandedKeys} onToggle={toggle}
            loading={loading} emptyText={emptyText} agentNameMap={agentNameMap} onOpen={onOpen}
            selected={selectedKeys} onSelect={readOnly || ops?.busy ? undefined : setSelectedRowKeys} />
        ) : <PuddingDataTable<TaskDto>
          rowKey="taskId"
          columns={filtered && !flat ? groupedColumns : effectiveColumns}
          dataSource={tree}
          onChange={handleTableSortChange}
          style={{ minWidth: workbench && detailsOpen ? 640 : narrowViewport ? 760 : 920 }}
          className={styles.hierarchy}
          expandable={{ indentSize: 16, expandedRowKeys: [...expandedKeys],
            onExpand: (open, t) => toggle(t.taskId, open),
            expandIcon: ({ expandable, expanded, record, onExpand }) => expandable ?
              <button type="button" className="ant-table-row-expand-icon" aria-expanded={expanded}
                aria-label={(expanded ? '折叠' : '展开') + record.title + '的子任务'}
                onClick={e => onExpand(record, e)}>{expanded ? '▾' : '▸'}</button> : null,
          }}
          onRow={task => isContextParent(task) ? {
            'data-context-parent': true,
            style: { background: 'var(--pudding-chat-surface-muted, var(--pudding-chat-bg))' },
          } : ({
            className: filtered && task.parentTaskId && family.hits.has(task.taskId) ? 'subtask-hit' : '',
            ...(workbench && {
              'aria-current': task.taskId === workbench.selectedId,
              draggable: !ops?.busy,
              onDragStart: event => {
                event.dataTransfer.setData(dragType, task.taskId);
                event.dataTransfer.effectAllowed = 'move';
                workbench.drag(selectedTasks.some(t => t.taskId === task.taskId) ? selectedTasks : [task]);
              },
              onDragEnd: () => workbench.drag([]),
            }),
          })}
          loading={loading}
          emptyText={emptyText}
          pagination={false}
          rowSelection={{
            selectedRowKeys, preserveSelectedRowKeys: true,
            columnTitle: <Checkbox aria-label="选择当前页任务"
              disabled={readOnly || loading || ops?.busy || !pageKeys.length}
              checked={pageCount > 0 && pageCount === pageKeys.length}
              indeterminate={pageCount > 0 && pageCount < pageKeys.length}
              onChange={event => selectPage(event.target.checked ? 'all' : 'none')} />,
            getCheckboxProps: task => ({ disabled: readOnly || ops?.busy || isContextParent(task) }),
            renderCell: (_, task, _index, checkbox) => isContextParent(task) ? null : checkbox,
            onChange: (keys) => setSelectedRowKeys(keys),
          }}
          sticky={{
            getContainer: () => scrollHostRef.current ?? window,
          }}
        />}
        {loadMore && <div ref={sentinel} style={{ height: 1 }} />}
      </div>
    </div>
  );
};

export default TaskTable;
