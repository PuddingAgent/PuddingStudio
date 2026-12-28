import { Button, Checkbox, Spin, Tag } from 'antd';
import dayjs from 'dayjs';
import React from 'react';
import { formatTaskDisplayKey } from '@/components/tasks/taskDisplay';
import { executionStatus, executor } from '@/services/platform/taskExecution';
import { useTaskBoardStyles } from './styles';
import { TASK_PRIORITY_LABELS, type TaskDto } from './types';
import type { TaskRow } from './workbench';

interface Props {
  rows: TaskRow[];
  loading?: boolean;
  emptyText: React.ReactNode;
  agentNameMap?: Record<string, string>;
  expanded: Set<string>;
  selected: Set<string>;
  onToggle: (id: string, open: boolean) => void;
  onSelect?: (keys: string[]) => void;
  onOpen: (task: TaskDto) => void;
}

export function MobileTaskCards({
  rows, loading, emptyText, agentNameMap, expanded, selected, onToggle, onSelect, onOpen,
}: Props) {
  const { styles } = useTaskBoardStyles();
  if (!rows.length) return loading ? <Spin aria-label="正在加载任务" /> : <div>{emptyText}</div>;
  return (
    <div aria-busy={loading}>
      {rows.map(task => {
        const { taskId, title, priority, updatedAtUtc } = task;
        const owner = executor(task, id => agentNameMap?.[id] || id);
        const open = expanded.has(taskId);
        const updated = dayjs(updatedAtUtc);
        return (
          <article key={taskId} data-row-key={taskId} className={styles.mobileTask}
            style={{ marginInlineStart: task.parentTaskId ? 14 : 0 }}>
            <div>
              {onSelect && (
                <Checkbox aria-label={'选择' + title} disabled={loading} checked={selected.has(taskId)}
                  onChange={event => {
                    const next = new Set(selected);
                    if (event.target.checked) next.add(taskId);
                    else next.delete(taskId);
                    onSelect([...next]);
                  }} />
              )}
              <span>{formatTaskDisplayKey(task)}</span>
              <Tag>{executionStatus(task)}</Tag>
              <Tag color={priority === 'p0' ? 'red' : priority === 'p1' ? 'orange' : 'blue'}>
                {TASK_PRIORITY_LABELS[priority]}
              </Tag>
              {!!task.children?.length && (
                <Button size="small" aria-expanded={open} aria-label={(open ? '折叠' : '展开') + title + '的子任务'}
                  onClick={() => onToggle(taskId, !open)}>
                  {open ? '收起' : '展开'} {task.children.length} 项
                </Button>
              )}
            </div>
            <button type="button" data-task-open onClick={() => onOpen(task)}>
              <strong>{title}</strong>
              <span>详情 ›</span>
            </button>
            <div>
              <span>{owner.label}</span>
              <time dateTime={updatedAtUtc}>
                {updated.isValid() ? updated.format('YYYY-MM-DD HH:mm') : '—'}
              </time>
            </div>
          </article>
        );
      })}
    </div>
  );
}
