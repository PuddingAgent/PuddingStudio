import React from 'react';
import { Progress, Tooltip } from 'antd';
import type { TaskDagNodeDto } from '@/services/taskDagApi';
import { formatTaskDisplayKey } from '@/components/tasks/taskDisplay';
import type { TaskDependencies, TaskDto } from './types';
import { subtaskCounts } from './workbench';

export function SubtaskProgressCell({
  task,
  childrenTasks = [],
}: {
  task: TaskDto;
  childrenTasks?: TaskDto[];
}) {
  if (task.parentTaskId) {
    return <span style={{ color: 'var(--pudding-chat-text-caption)' }}>—</span>;
  }
  const { done, total, percent } = subtaskCounts(task, childrenTasks);
  if (total <= 0) {
    return <span style={{ color: 'var(--pudding-chat-text-caption)' }}>—</span>;
  }
  return (
    <Tooltip title={`已完成 ${done} / 共 ${total} 项子任务`}>
      <div
        data-testid="subtask-progress-cell"
        style={{ display: 'flex', alignItems: 'center', gap: 6, minWidth: 92 }}
      >
        <Progress
          percent={percent}
          size="small"
          showInfo={false}
          strokeColor={done === total ? '#52c41a' : undefined}
          style={{ flex: 1, margin: 0, minWidth: 46 }}
        />
        <span
          style={{
            fontSize: 12,
            fontWeight: 600,
            fontVariantNumeric: 'tabular-nums',
            color: done === total ? 'var(--pudding-status-success, #389e0d)' : 'var(--pudding-chat-text-muted)',
            whiteSpace: 'nowrap',
          }}
        >
          {done}/{total}
        </span>
      </div>
    </Tooltip>
  );
}

export interface PredecessorPillItem {
  taskId: string;
  displayKey: string;
  title: string;
  state: 'done' | 'waiting' | 'broken';
  task?: TaskDto;
}

export function resolvePredecessorPills(
  task: TaskDto,
  dagNode: TaskDagNodeDto | undefined,
  dagNodes: Map<string, TaskDagNodeDto> | undefined,
  depInfo: TaskDependencies | undefined,
  tasksById: Map<string, TaskDto>,
): PredecessorPillItem[] {
  const brokenSet = new Set<string>([
    ...(dagNode?.brokenByTaskIds ?? []),
    ...(depInfo?.evaluation.brokenByTaskIds ?? []),
  ]);
  const waitingSet = new Set<string>([
    ...(dagNode?.waitingOnTaskIds ?? []),
    ...(depInfo?.evaluation.waitingOnTaskIds ?? []),
  ]);
  const allIds = Array.from(
    new Set<string>([
      ...(dagNode?.predecessorIds ?? []),
      ...brokenSet,
      ...waitingSet,
    ]),
  ).filter((id) => id && id !== task.taskId);

  const pills: PredecessorPillItem[] = allIds.map((predId) => {
    const predTask = tasksById.get(predId);
    const predNode = dagNodes?.get(predId);
    const displayKey = formatTaskDisplayKey(predTask, predNode);
    const title = predTask?.title || predNode?.title || '前置任务';
    let state: PredecessorPillItem['state'] = 'done';
    if (brokenSet.has(predId)) {
      state = 'broken';
    } else if (
      waitingSet.has(predId) ||
      (predTask && predTask.status !== 'Completed') ||
      (predNode && predNode.dagState !== 'completed' && predNode.status !== 'Completed')
    ) {
      state = 'waiting';
    }
    return { taskId: predId, displayKey, title, state, task: predTask };
  });

  return pills.sort((a, b) => a.displayKey.localeCompare(b.displayKey, undefined, { numeric: true }));
}

export function SubtaskPredecessorPills({
  pills,
  onOpenTask,
  onOpenTaskById,
}: {
  pills: PredecessorPillItem[];
  onOpenTask: (task: TaskDto) => void;
  onOpenTaskById?: (taskId: string) => void;
}) {
  if (!pills.length) return null;
  return (
    <span
      data-testid="subtask-predecessor-pills"
      style={{ display: 'inline-flex', alignItems: 'center', gap: 4, flexWrap: 'wrap' }}
      onClick={(e) => e.stopPropagation()}
    >
      {pills.map((pill) => {
        const isDone = pill.state === 'done';
        const isBroken = pill.state === 'broken';
        const prefix = isBroken ? '断链' : isDone ? '前置' : '等待';
        const suffix = isBroken ? ' ✕' : isDone ? ' ✓' : '';
        const text = `${prefix} ${pill.displayKey || pill.title}${suffix}`;
        const statusDesc = isBroken ? '前置任务已终止' : isDone ? '已完成' : '等待完成';
        const bg = isBroken ? '#fff1f0' : isDone ? '#f6ffed' : '#fffbe6';
        const color = isBroken ? '#cf1322' : isDone ? '#389e0d' : '#ad6800';
        const border = isBroken ? '#ffa39e' : isDone ? '#b7eb8f' : '#ffe58f';
        const clickable = Boolean(pill.task || onOpenTaskById);
        return (
          <Tooltip key={pill.taskId} title={`${[pill.displayKey, pill.title].filter(Boolean).join(' ')} · ${statusDesc}`}>
            <button
              type="button"
              data-predecessor-pill={pill.taskId}
              disabled={!clickable}
              onClick={() => {
                if (pill.task) onOpenTask(pill.task);
                else onOpenTaskById?.(pill.taskId);
              }}
              style={{
                display: 'inline-flex',
                alignItems: 'center',
                padding: '0 6px',
                height: 20,
                lineHeight: '18px',
                fontSize: 11.5,
                fontWeight: 500,
                borderRadius: 999,
                background: bg,
                color,
                border: `1px solid ${border}`,
                cursor: clickable ? 'pointer' : 'default',
                fontFamily: "'Cascadia Code', 'Fira Code', 'JetBrains Mono', monospace",
                whiteSpace: 'nowrap',
              }}
            >
              {text}
            </button>
          </Tooltip>
        );
      })}
    </span>
  );
}
