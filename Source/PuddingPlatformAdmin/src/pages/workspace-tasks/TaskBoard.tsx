import { Alert, Button, Segmented } from 'antd';
import { useFoldPreference, useTaskFamilies } from './useTaskFamilies';
import { taskTree, type TaskRow } from './workbench';
import React from 'react';
import type { TaskPipelineRunRecord } from '@/services/platform/pipelineTypes';
import type { catalogSummary } from '@/components/tasks/TaskCatalogControls';
import { boardTones, progress } from '@/components/tasks/taskProgress';
import { useTaskBoardStyles } from './styles';
import { TaskColumn, type TaskBoardRow } from './TaskColumn';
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

/**
 * 构造看板渲染行：
 * - 平铺态：每条任务按自身桶位独立渲染。
 * - 筛选态：仅命中子任务时，不渲染未命中的父占位卡，直接把命中子任务放入其真实桶位并附带上级面包屑；
 *   父子同时命中时，命中子任务按真实桶位独立呈现，保证列头计数 === 实际渲染卡片数。
 * - 非筛选折叠态：同桶位子任务折叠在父卡内；跨桶位活跃子任务（或已结束父任务的活跃子任务）按真实桶位独立呈现并附带上级面包屑，避免出现「列数 > 0 却无卡」。
 */
export function buildBoardRows(
  grouped: TaskRow[],
  hits: Set<string>,
  latest: Map<string, TaskPipelineRunRecord>,
  filtered: boolean,
  flat: boolean,
): TaskBoardRow[] {
  if (flat) {
    return grouped.map((task) => ({
      task,
      info: progress(task, latest.get(task.taskId)),
    }));
  }

  const rows: TaskBoardRow[] = [];
  for (const task of grouped) {
    const parentInfo = progress(task, latest.get(task.taskId));
    const children = task.children;

    if (filtered) {
      const parentHit = hits.has(task.taskId);
      const hitChildren = children?.filter((c) => hits.has(c.taskId)) ?? [];

      if (parentHit && parentInfo.tone !== 'done') {
        const contextChildren = hitChildren.length
          ? children?.filter((c) => !hits.has(c.taskId))
          : children;
        rows.push({
          task,
          children: contextChildren?.length ? contextChildren : undefined,
          info: parentInfo,
        });
      }

      for (const child of hitChildren) {
        const childInfo = progress(child, latest.get(child.taskId));
        if (childInfo.tone !== 'done') {
          rows.push({
            task: child,
            info: childInfo,
            parentContext: task,
          });
        }
      }
      continue;
    }

    if (parentInfo.tone === 'done') {
      // 已结束父任务仅作为活跃子任务的上下文补齐，直接把活跃子任务呈现在其真实桶位。
      for (const child of children ?? []) {
        if (!hits.has(child.taskId)) continue;
        const childInfo = progress(child, latest.get(child.taskId));
        if (childInfo.tone !== 'done') {
          rows.push({
            task: child,
            info: childInfo,
            parentContext: task,
          });
        }
      }
      continue;
    }

    rows.push({ task, children, info: parentInfo });

    for (const child of children ?? []) {
      if (!hits.has(child.taskId)) continue;
      const childInfo = progress(child, latest.get(child.taskId));
      if (childInfo.tone !== 'done' && childInfo.tone !== parentInfo.tone) {
        rows.push({
          task: child,
          info: childInfo,
          parentContext: task,
        });
      }
    }
  }
  return rows;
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
  const rows = buildBoardRows(grouped, family.hits, latest, filtered, flat);

  return (
    <>
      <div style={{ marginBottom: 6 }}>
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
              grouped={nested && !filtered}
              expanded={expanded}
              toggle={taskId => expand(prev => prev.includes(taskId) ? prev.filter(k => k !== taskId) : [...prev, taskId])}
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
