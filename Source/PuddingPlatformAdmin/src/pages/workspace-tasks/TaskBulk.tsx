import { canDispatchTask } from '@/components/tasks/feedbackQueues';
import React from 'react';
import { App, Button, Dropdown, Space, Tag } from 'antd';
import type { MenuProps } from 'antd';
import { archiveTask, assignTask, batchUpdateTasks, type WorkspaceAgentDto } from '@/services/platform/api';
import { canApplyCommand, parseTaskError, TASK_PRIORITY_WIRES, type BatchUpdateTaskItem, type TaskDto } from './types';
import type { Organization } from './useTaskOrganization';
import { labelColors, updateBatches, type FieldChange } from './workbench';

export type BulkAction = FieldChange | { agentId: string } | { archive: true } | { labelId: string; remove: boolean };
export interface TaskOperations {
  data: Organization;
  agents: WorkspaceAgentDto[];
  busy: boolean;
  apply: (tasks: TaskDto[], action: BulkAction) => void;
}

export async function applyAction(workspace: string, tasks: TaskDto[], action: BulkAction, data: Organization) {
  if (!('archive' in action || 'agentId' in action || 'labelId' in action))
    return updateBatches(tasks, action, body => batchUpdateTasks(workspace, body));

  const results: BatchUpdateTaskItem[] = [];
  for (const task of tasks) {
    const { taskId, version: expectedVersion, status } = task;
    try {
      if ('labelId' in action) {
        // PUT replaces the entire set. Always read the latest tags before adding or removing one.
        const ids = new Set((await data.api.taskLabels(taskId)).map(tag => tag.labelId));
        if (action.remove) ids.delete(action.labelId);
        else ids.add(action.labelId);
        await data.api.setLabels(taskId, [...ids]);
      } else if ('agentId' in action && !canDispatchTask(task)) {
        results.push({ taskId, succeeded: false, code: 'task.triage_required' });
        continue;
      } else if ('agentId' in action && canApplyCommand(status, 'Assign')) {
        await assignTask(workspace, taskId, { agentId: action.agentId, expectedVersion });
      } else if ('archive' in action && canApplyCommand(status, 'Archive')) {
        await archiveTask(workspace, taskId, { expectedVersion });
      } else {
        results.push({ taskId, succeeded: false, code: 'task.invalid_transition' });
        continue;
      }
      results.push({ taskId, succeeded: true });
    } catch (error) {
      results.push({ taskId, succeeded: false, code: parseTaskError(error).body?.code });
    }
  }
  return results;
}

export function BulkMenu({ ops, tasks, field, children }: {
  ops: TaskOperations; tasks: TaskDto[];
  field: 'priority' | 'module' | 'milestone' | 'labels' | 'agent';
  children: React.ReactElement;
}) {
  // A large table should mount a menu only for the cell being edited.
  const [open, setOpen] = React.useState(false);
  if (!open) return React.cloneElement(children as React.ReactElement<React.ButtonHTMLAttributes<HTMLButtonElement>>,
    { onClick: () => setOpen(true), disabled: ops.busy, 'aria-haspopup': 'menu',
      ...{ 'data-task-field': field } });
  const { data, agents, apply } = ops;
  const items: MenuProps['items'] = [];
  const add = (label: React.ReactNode, action: BulkAction) =>
    items.push({ key: String(items.length), label, onClick: () => apply(tasks, action) });
  if (field === 'priority') {
    for (const priority of TASK_PRIORITY_WIRES) add(priority.toUpperCase(), { priority });
  } else if (field === 'module') {
    add('未归类', { clearModule: true });
    for (const m of data.modules) add(m.name, { moduleId: m.moduleId });
  } else if (field === 'milestone') {
    add('未排期', { clearMilestone: true });
    for (const m of data.milestones) add(m.title, { milestoneId: m.milestoneId });
  } else if (field === 'agent') {
    for (const a of agents) if (a.isEnabled !== false && !a.isFrozen)
      add(a.displayName || a.name || a.agentId, { agentId: a.agentId });
  } else {
    for (const t of data.labels) {
      const tag = <Tag color={labelColors[t.colorToken]}>{t.name}</Tag>;
      add(<>添加 {tag}</>, { labelId: t.labelId, remove: false });
      add(<>移除 {tag}</>, { labelId: t.labelId, remove: true });
    }
  }
  if (!items.length) items.push({ key: 'empty', disabled: true,
    label: field === 'labels' ? '先在左侧新建标签' : '当前没有可用的智能体' });
  return <Dropdown open={open} onOpenChange={setOpen} trigger={['click']} disabled={ops.busy} menu={{ items, style: { maxHeight: '55vh', overflowY: 'auto' } }}>
    {children}
  </Dropdown>;
}

export function TaskBulk({ ops, tasks }: { ops: TaskOperations; tasks: TaskDto[] }) {
  const { modal } = App.useApp();
  return <Space wrap size={4} data-bulk-actions>
    {(['module', 'milestone', 'priority', 'labels', 'agent'] as const).map((field, i) =>
      field === 'agent' && !tasks.some(canDispatchTask) ? null : <BulkMenu key={field} ops={ops} tasks={tasks} field={field}>
        <Button size="small">{['移入模块', '归入排期', '改优先级', '贴标签', '指派'][i]} ▾</Button>
      </BulkMenu>)}
    <Button size="small" disabled={ops.busy} onClick={() => modal.confirm({
      title: '归档所选 ' + tasks.length + ' 张单据？', content: '仅归档允许归档的单据，其他单据会保留并提示原因。',
      okText: '归档', cancelText: '取消', onOk: () => ops.apply(tasks, { archive: true }),
    })}>归档</Button>
  </Space>;
}

const reasons: Record<string, string> = {
  'task.version_conflict': '单据已被修改，请刷新后重试',
  'task.triage_required': '请先在待分诊中确认立项，再指派对应的缺陷或需求',
  'task.invalid_transition': '当前状态不支持此操作，请先检查单据状态',
  'task.state_conflict': '状态发生变化，请刷新后重试',
  'task.not_found': '找不到单据，请刷新列表',
  'agent.unavailable': '智能体不可用，请重新指派',
};
export function BatchErrors({ results, tasks }: { results: BatchUpdateTaskItem[]; tasks: TaskDto[] }) {
  const titles = new Map(tasks.map(t => [t.taskId, t.title]));
  return <div style={{ maxHeight: 240, overflow: 'auto' }}>
    {results.map(({ taskId, code }) => <div key={taskId}>
      <strong>{titles.get(taskId)}</strong> · {(code && reasons[code]) || '未能确认变更，请刷新后核对'}
      {code && <details><summary>技术详情</summary>{code}</details>}
    </div>)}
  </div>;
}
