import { canDispatchTask } from '@/components/tasks/feedbackQueues';
import { GitButton } from '@/components/git/GitButton';
import { AddSubtask, SubtaskRow } from './Subtasks';
import { subtaskProgress } from './workbench';
import { DefectBadges, formatTaskDisplayKey, TaskNodeBadge } from '@/components/tasks/taskDisplay';
import { ParentDagLink, TaskDagContext } from './TaskDagContext';
import { errorText, taskIssue } from '@/taskPresentation';
import {
  CalendarOutlined,
  ClockCircleOutlined,
  EditOutlined,
  MoreOutlined,
  ThunderboltOutlined,
  UserOutlined,
} from '@ant-design/icons';
import { Button, Dropdown, Progress, Tag, Tooltip } from 'antd';
import type { MenuProps } from 'antd';
import React from 'react';
import dayjs from 'dayjs';
import { PuddingStatusBadge } from '@/components';
import type { PuddingStatusTone } from '@/components';
import type { progress } from '@/components/tasks/taskProgress';
import { executionStatus, executor } from '@/services/platform/taskExecution';
import { useTaskBoardStyles } from './styles';
import { stripMarkdownPreview } from './TaskMarkdown';
import {
  canApplyCommand,
  canEditTask,
  TASK_PRIORITY_LABELS,
  type TaskCommandWire,
  type TaskDto,
  type TaskStatusWire,
} from './types';

export interface TaskActions {
  readOnly?: boolean;
  onOpen: (task: TaskDto) => void;
  onEdit: (task: TaskDto) => void;
  onAssign: (task: TaskDto) => void;
  onRunNow: (task: TaskDto) => void;
  onToggleAutoDispatch: (task: TaskDto) => void;
  onCommand: (task: TaskDto, command: TaskCommandWire) => void;
}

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

function formatDue(dueAtUtc?: string): string | null {
  if (!dueAtUtc) return null;
  const parsed = dayjs(dueAtUtc);
  if (!parsed.isValid()) return null;
  return parsed.format('MM-DD HH:mm');
}

function resolveAgentLabel(
  agentId: string,
  agentNameMap?: Record<string, string>,
): string {
  const mapped = agentNameMap?.[agentId];
  if (mapped) return mapped;
  return agentId;
}

export interface TaskCardProps {
  task: TaskDto;
  info?: ReturnType<typeof progress>;
  subtasks?: TaskDto[];
  expanded?: boolean;
  onToggle?: () => void;
  onChanged?: (task: TaskDto) => void;
  actions: TaskActions;
  agentNameMap?: Record<string, string>;
}

/**
 * 任务卡片。Quiet UI（ST-08A.8）：默认只显示结论 + 原因 + 恢复动作，
 * 技术细节（traceId/绑定 ID/事件时间线）进 Details Drawer。
 */
export const TaskCard: React.FC<TaskCardProps> = ({
  task, subtasks, expanded, onToggle, onChanged,
  info,
  actions,
  agentNameMap,
}) => {
  const { styles, cx } = useTaskBoardStyles();
  const node = React.useContext(TaskDagContext)?.nodes.get(task.taskId);
  const due = formatDue(task.dueAtUtc);
  const notBefore = formatDue(task.notBeforeUtc);
  const showProgress =
    typeof task.progressPercent === 'number' && task.status !== 'Completed';
  const snippet = stripMarkdownPreview(task.description);
  const blockerText =
    task.status === 'Blocked'
      ? errorText(taskIssue(task), '请查看任务详情并处理。')
      : '';
  const failureText =
    task.status === 'Failed'
      ? errorText(taskIssue(task), '执行失败，请查看任务详情。')
      : '';
  const owner = executor(task, (id) => resolveAgentLabel(id, agentNameMap));

  const menuItems: MenuProps['items'] = [
    { key: 'open', label: '查看详情', onClick: () => actions.onOpen(task) },
    {
      key: 'edit',
      label: '编辑',
      icon: <EditOutlined />,
      onClick: () => actions.onEdit(task),
    },
    canDispatchTask(task) && canEditTask(task.status)
      ? {
          key: 'auto-dispatch',
          label: task.autoDispatchEnabled ? '退出自动调度' : '纳入自动调度',
          onClick: () => actions.onToggleAutoDispatch(task),
        }
      : null,
    canDispatchTask(task) && canApplyCommand(task.status, 'Assign')
      ? {
          key: 'assign',
          label: '指派',
          icon: <UserOutlined />,
          onClick: () => actions.onAssign(task),
        }
      : null,
    canDispatchTask(task) && canApplyCommand(task.status, 'RunNow')
      ? {
          key: 'run-now',
          label: '执行',
          icon: <ThunderboltOutlined />,
          onClick: () => actions.onRunNow(task),
        }
      : null,
    canApplyCommand(task.status, 'Reopen')
      ? {
          key: 'reopen',
          label: '重新打开',
          onClick: () => actions.onCommand(task, 'Reopen'),
        }
      : null,
    canApplyCommand(task.status, 'Resume')
      ? {
          key: 'resume',
          label: '恢复',
          onClick: () => actions.onCommand(task, 'Resume'),
        }
      : null,
    canApplyCommand(task.status, 'Requeue')
      ? {
          key: 'requeue',
          label: '重新排队',
          onClick: () => actions.onCommand(task, 'Requeue'),
        }
      : null,
    canApplyCommand(task.status, 'MarkFailed')
      ? {
          key: 'mark-failed',
          label: '标记失败',
          danger: true,
          onClick: () => actions.onCommand(task, 'MarkFailed'),
        }
      : null,
    canApplyCommand(task.status, 'Cancel')
      ? {
          key: 'cancel',
          label: '取消',
          danger: true,
          onClick: () => actions.onCommand(task, 'Cancel'),
        }
      : null,
    canApplyCommand(task.status, 'Archive')
      ? {
          key: 'archive',
          label: '归档',
          danger: true,
          onClick: () => actions.onCommand(task, 'Archive'),
        }
      : null,
  ].filter((item): item is NonNullable<typeof item> => item !== null);

  return (
    <div
      className={cx(
        'task-card',
        styles.card,
        (task.status === 'Blocked' || task.status === 'Failed') &&
          styles.cardBlocked,
      )}
      style={task.workItemKind === 'defect' ? { borderLeft: '3px solid #cf1322' } : undefined}
      onClick={() => actions.onOpen(task)}
    >
      <div className={styles.cardTopRow} style={{ flexWrap: 'wrap' }}>
        <span
          data-task-display-key
          style={{
            fontFamily: "'Cascadia Code', 'Fira Code', 'JetBrains Mono', monospace",
            fontSize: 11.5,
            fontWeight: 600,
            color: 'var(--pudding-chat-text-muted)',
          }}
        >
          {formatTaskDisplayKey(task, node)}
        </span>
        <TaskNodeBadge nodeId={task.nodeOverride} />
        <DefectBadges
          workItemKind={task.workItemKind}
          defectSeverity={task.defectSeverity}
          compact
        />
        <Tag
          color={PRIORITY_COLORS[task.priority]}
          style={{ marginInlineEnd: 0, fontSize: 11, lineHeight: '18px', fontWeight: 600 }}
        >
          {TASK_PRIORITY_LABELS[task.priority]}
        </Tag>
        <PuddingStatusBadge tone={statusTone(task.status)}>
          {info?.label ?? executionStatus(task)}
        </PuddingStatusBadge>
        {task.autoDispatchEnabled && (
          <Tag
            color="purple"
            style={{ marginInlineEnd: 0, fontSize: 11, lineHeight: '18px' }}
          >
            自动
          </Tag>
        )}
        <span style={{ flex: 1 }} />
        <GitButton workspaceId={task.workspaceId} task={task} readOnly={actions.readOnly} agentName={id => resolveAgentLabel(id, agentNameMap)} />
        <Dropdown
          menu={{ items: actions.readOnly ? menuItems.slice(0, 1) : menuItems }}
          trigger={['click']}
          placement="bottomRight"
        >
          <Button
            type="text"
            size="small"
            icon={<MoreOutlined />}
            aria-label="任务操作"
            onClick={(e) => e.stopPropagation()}
          />
        </Dropdown>
      </div>

      <button type="button" className={styles.cardTitle} title={task.title} style={{ width: '100%', textAlign: 'left', padding: 0, border: 0, background: 'none', cursor: 'pointer' }}>
        {task.title}
      </button>

      {info?.node && <div className={styles.cardSnippet}>{info.node}</div>}
      {snippet && (
        <div className={styles.cardSnippet} title={snippet}>
          {snippet}
        </div>
      )}

      {task.status === 'Blocked' && (
        <Tooltip title={`阻塞：${blockerText}`}>
          <div className={styles.cardAlert}>阻塞：{blockerText}</div>
        </Tooltip>
      )}

      {task.status === 'Failed' && (
        <Tooltip title={`失败：${failureText}`}>
          <div className={styles.cardAlert}>失败：{failureText}</div>
        </Tooltip>
      )}

      {showProgress && (
        <div className={styles.cardProgressWrap}>
          <Progress
            percent={Math.max(0, Math.min(100, task.progressPercent ?? 0))}
            size="small"
            strokeWidth={4}
            status={
              task.status === 'Failed' || task.status === 'Blocked'
                ? 'exception'
                : 'active'
            }
          />
        </div>
      )}

      {node && <div style={{ display: 'flex', alignItems: 'center', gap: 5, flexWrap: 'wrap', fontSize: 12 }}>
        <Tag>W{node.waveIndex}</Tag>
        <span>←{node.predecessorIds.length} 前置 · →{node.successorIds.length} 后续</span>
        {!!node.brokenByTaskIds.length && <Tag color="red">前置断链</Tag>}
        <ParentDagLink task={task} />
      </div>}
      <div className={styles.cardFooter}>
        <span className={styles.cardMetaChip} title={owner.label}>
          <UserOutlined />
          <span className={styles.cardMetaText}>{owner.label}</span>
        </span>
        {due && (
          <span className={styles.cardMetaChip} title={`截止：${due}`}>
            <CalendarOutlined /> {due}
          </span>
        )}
        {notBefore && (
          <span className={styles.cardMetaChip} title={`最早可执行：${notBefore}`}>
            <ClockCircleOutlined /> {notBefore}
          </span>
        )}
      </div>
      {!!subtasks?.length && <div style={{ display: 'grid', gap: 4, borderTop: '1px solid var(--pudding-chat-border)', paddingTop: 5 }}
        onClick={e => e.stopPropagation()}>
        <Button type="text" size="small" style={{ textAlign: 'left', justifyContent: 'flex-start' }}
          aria-expanded={!!expanded} onClick={onToggle}>
          <span aria-hidden>{expanded ? '▾' : '▸'}</span><span>子任务 {subtaskProgress(task, subtasks)}</span>
        </Button>
        {expanded && <>
          {subtasks.map(t => <SubtaskRow key={t.taskId} task={t} compact onOpen={actions.onOpen} names={agentNameMap} />)}
          {!actions.readOnly && onChanged && <AddSubtask parent={task} onChanged={onChanged} />}
        </>}
      </div>}
    </div>
  );
};

export default TaskCard;
