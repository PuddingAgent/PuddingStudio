import { Alert, Button, Segmented } from 'antd';
import { useFoldPreference, useTaskFamilies } from './useTaskFamilies';
import { taskTree, type TaskRow } from './workbench';
import React from 'react';
import type { TaskPipelineRunRecord } from '@/services/platform/pipelineTypes';
import type { catalogSummary } from '@/components/tasks/TaskCatalogControls';
import { boardTones, progress } from '@/components/tasks/taskProgress';
import { useTaskBoardStyles } from './styles';
import { TaskColumn } from './TaskColumn';
import type { TaskActions } from './TaskCard';
import type { TaskBoardBucket, TaskDto } from './types';

export interface TaskBoardProps {
  workspace?: string;
  filtered?: boolean;
  onChanged?: (task: TaskDto) => void;
  items: TaskDto[];
  latest: Map<string, TaskPipelineRunRecord>;
  summary: ReturnType<typeof catalogSummary>;
  actions: TaskActions;
  onShowList: (bucket?: TaskBoardBucket) => void;
  agentNameMap?: Record<string, string>;
}

export const TaskBoard: React.FC<TaskBoardProps> = ({
  workspace, filtered = false, onChanged, items, latest, summary, actions, onShowList, agentNameMap,
}) => {
  const { styles } = useTaskBoardStyles();
  const id = workspace ?? items[0]?.workspaceId ?? '';
  const [preference, save] = useFoldPreference(id, 'board');
  const flat = preference.includes('flat');
  const [expanded, expand] = React.useState<string[]>([]);
  const family = useTaskFamilies(flat ? '' : id, items, filtered);
  const grouped: TaskRow[] = flat ? items : taskTree(family.visible, new Map());
  const nested = !flat && items.some(t => t.parentTaskId);
  const rows = grouped.map(task => {
    const info = progress(task, latest.get(task.taskId));
    const children = task.children;
    // An active child may still belong to a closed parent outside the active catalog.
    const active = info.tone === 'done' && children?.find(t => family.hits.has(t.taskId));
    return { task, children, info: active ? { ...info, tone: progress(active).tone } : info };
  });

  return (
    <>
      <div style={{ marginBottom: 8 }}>
        <Segmented size="small" aria-label="子任务显示方式" value={flat ? 'flat' : 'group'}
          options={[{ label: '按任务折叠子任务', value: 'group' }, { label: '平铺全部', value: 'flat' }]}
          onChange={v => save(v === 'flat' ? ['flat'] : [])} />
      </div>
      {family.failed && !flat && <Alert type="warning" message="关联任务未加载完整。"
        action={<Button onClick={family.reload}>重试</Button>} />}
      <div className={styles.board} data-testid="task-board">
        {boardTones.map(tone => {
          const column = rows.filter(row => row.info.tone === tone);
          return (
            <TaskColumn
              key={tone}
              tone={tone}
              rows={column}
              total={summary.boardCount(tone)}
              grouped={nested}
              expanded={expanded}
              toggle={id => expand(prev => prev.includes(id) ? prev.filter(k => k !== id) : [...prev, id])}
              onChanged={onChanged}
              actions={actions}
              onShowList={onShowList}
              agentNameMap={agentNameMap}
            />
          );
        })}
      </div>
    </>
  );
};

export default TaskBoard;
