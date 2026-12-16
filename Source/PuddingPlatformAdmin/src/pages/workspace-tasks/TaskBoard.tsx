import React from 'react';
import { useTaskBoardStyles } from './styles';
import { TaskColumn } from './TaskColumn';
import type { TaskActions } from './TaskCard';
import {
  BOARD_COLUMN_ORDER,
  type BoardColumnWire,
  type TaskColumns,
} from './types';

export interface TaskBoardProps {
  columns: TaskColumns;
  actions: TaskActions;
  onLoadMore: (column: BoardColumnWire) => void;
  agentNameMap?: Record<string, string>;
}

/** 五列容器（固定顺序 Backlog → Todo → InProgress → Done → Failed）。 */
export const TaskBoard: React.FC<TaskBoardProps> = ({
  columns,
  actions,
  onLoadMore,
  agentNameMap,
}) => {
  const { styles } = useTaskBoardStyles();

  return (
    <div className={styles.board} data-testid="task-board">
      {BOARD_COLUMN_ORDER.map((column) => (
        <TaskColumn
          key={column}
          column={column}
          slice={columns[column]}
          actions={actions}
          onLoadMore={onLoadMore}
          agentNameMap={agentNameMap}
        />
      ))}
    </div>
  );
};

export default TaskBoard;
