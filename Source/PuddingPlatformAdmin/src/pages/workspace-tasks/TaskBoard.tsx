import React from 'react';
import { useTaskBoardStyles } from './styles';
import { bucketLabels } from '@/services/platform/taskExecution';
import { TaskColumn } from './TaskColumn';
import type { TaskActions } from './TaskCard';
import {
  emptyColumns,
  type BoardColumnWire,
  type TaskColumns,
} from './types';

export interface TaskBoardProps {
  columns: TaskColumns;
  syncing: boolean;
  actions: TaskActions;
  onLoadMore: (column: BoardColumnWire) => void;
  agentNameMap?: Record<string, string>;
}

// Keep API paging cursors on the source columns. These slots only control layout and colour.
const slots = {
  Waiting: 'Backlog', Attention: 'Failed', Running: 'InProgress', Ready: 'Todo', Ended: 'Done',
} as const;

export const TaskBoard: React.FC<TaskBoardProps> = ({
  columns,
  syncing,
  actions,
  onLoadMore,
  agentNameMap,
}) => {
  const { styles } = useTaskBoardStyles();
  const projected = emptyColumns();
  const seen = new Set<string>();
  for (const source of Object.values(columns)) {
    for (const task of source.items) {
      if (seen.has(task.taskId)) continue;
      seen.add(task.taskId);
      const bucket = task.executionView?.boardBucket ??
        (task.status === 'Completed' ? 'Ended' : 'Attention');
      const target = projected[slots[bucket]];
      target.items.push(task);
      target.totalCount++;
    }
  }

  return (
    <div className={styles.board} data-testid="task-board">
      {(Object.keys(slots) as (keyof typeof slots)[]).map((bucket) => (
        <TaskColumn
          key={bucket}
          column={slots[bucket]}
          label={bucketLabels[bucket]}
          syncing={bucket === 'Ended' ? columns.Done.loading || columns.Done.failed || columns.Done.hasMore : syncing}
          slice={projected[slots[bucket]]}
          actions={actions}
          onLoadMore={onLoadMore}
          agentNameMap={agentNameMap}
        />
      ))}
    </div>
  );
};

export default TaskBoard;
