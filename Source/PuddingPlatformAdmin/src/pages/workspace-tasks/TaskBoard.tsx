import React from 'react';
import type { TaskPipelineRunRecord } from '@/services/platform/pipelineTypes';
import type { catalogSummary } from '@/components/tasks/TaskCatalogControls';
import { boardTones, progress } from '@/components/tasks/taskProgress';
import { useTaskBoardStyles } from './styles';
import { TaskColumn } from './TaskColumn';
import type { TaskActions } from './TaskCard';
import type { TaskBoardBucket, TaskDto } from './types';

export interface TaskBoardProps {
  items: TaskDto[];
  latest: Map<string, TaskPipelineRunRecord>;
  summary: ReturnType<typeof catalogSummary>;
  actions: TaskActions;
  onShowList: (bucket?: TaskBoardBucket) => void;
  agentNameMap?: Record<string, string>;
}

export const TaskBoard: React.FC<TaskBoardProps> = ({
  items, latest, summary, actions, onShowList, agentNameMap,
}) => {
  const { styles } = useTaskBoardStyles();
  const rows = items.map(task => ({ task, info: progress(task, latest.get(task.taskId)) }));

  return (
    <div className={styles.board} data-testid="task-board">
      {boardTones.map(tone => (
        <TaskColumn
          key={tone}
          tone={tone}
          rows={rows.filter(row => row.info.tone === tone)}
          total={summary.boardCount(tone)}
          actions={actions}
          onShowList={onShowList}
          agentNameMap={agentNameMap}
        />
      ))}
    </div>
  );
};

export default TaskBoard;
