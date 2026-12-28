import React, { createContext, useContext } from 'react';
import { Button, Tag, Tooltip } from 'antd';
import type { TaskDagNodeDto } from '@/services/taskDagApi';
import type { TaskDto } from './types';

export const TaskDagContext = createContext<{
  nodes: Map<string, TaskDagNodeDto>;
  focus?: (task: TaskDto) => void;
  failed?: boolean;
  refresh?: () => void;
  edit?: (task: TaskDto) => void;
} | null>(null);

export function ParentDagLink({ task }: { task: TaskDto }) {
  const dag = useContext(TaskDagContext);
  if (!dag?.focus || (!dag.nodes.get(task.taskId)?.isContainer && !('children' in task && task.children))) return null;
  return <Button type="link" size="small" onClick={event => {
    event.stopPropagation();
    dag.focus?.(task);
  }}>查看子任务 DAG</Button>;
}

export function DependencyStatus({ task }: { task: TaskDto }) {
  const dag = useContext(TaskDagContext);
  const node = dag?.nodes.get(task.taskId);
  if (!dag || !node) return '—';
  const broken = new Set(node.brokenByTaskIds);
  const waiting = new Set(node.waitingOnTaskIds);
  const tag = broken.size ? <Tag color="red">前置断链</Tag> : waiting.size
    ? <Tag color="gold">等 {waiting.size} 项前置</Tag> : <Tag color="green">依赖就绪</Tag>;
  const ids = new Set([...node.predecessorIds, ...broken, ...waiting]);
  return <Tooltip title={ids.size ? Array.from(ids, id =>
    <div key={id}>{dag.nodes.get(id)?.title ?? '关联任务'} · {broken.has(id) ? '断链' : waiting.has(id) ? '未完成' : '已完成'}</div>
  ) : '没有前置任务'}>
    {dag.edit ? <button type="button" aria-label={'编辑依赖 ' + task.title}
      style={{ background: 'transparent', cursor: 'pointer', border: 0, padding: 0 }}
      onClick={() => dag.edit?.(task)}>{tag}</button> : <span>{tag}</span>}
  </Tooltip>;
}
