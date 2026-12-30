import { TASK_EXECUTION_WINDOW_LABELS, TASK_PRIORITY_NAMES, TASK_STATUS_LABELS } from '@/services/platform/taskStatus';
import dayjs from 'dayjs';

import type { FieldValue, TaskEventDetail } from '@/contracts/tasks';
export type { TaskEventDetail } from '@/contracts/tasks';

export const eventNames: Record<string, string> = {
  'task.created': '创建任务',
  'task.updated': '修改了任务',
  'task.ready': '转为待办',
  'task.deferred': '推迟执行',
  'task.reserved': '等待接手',
  'task.assigned': '已指派',
  'task.accepted': '已认领',
  'task.progressed': '更新了进度',
  'task.blocked': '遇到阻塞',
  'task.assignment_rejected': '拒绝认领',
  'task.completed': '完成任务',
  'task.failed': '任务失败',
  'task.reopened': '重新打开任务',
  'task.closed': '关闭任务',
  'task.cancelled': '取消任务',
  'task.archived': '归档任务',
  'task.dispatch.requested': '请求派发',
  'task.dispatch.deferred': '暂缓派发',
  'task.evaluated': '已评估任务',
};

const fields: Record<string, string> = {
  title: '标题',
  priority: '优先级',
  status: '状态',
  preferredAgentId: '首选智能体',
  dueAtUtc: '截止时间',
  description: '任务描述',
  acceptanceCriteria: '验收标准',
  autoDispatchEnabled: '自动派发',
  moduleId: '所属模块',
  milestoneId: '里程碑',
  parentTaskId: '上级任务',
  notBeforeUtc: '最早开始时间',
  executionWindow: '执行时段',
};

const systemActors: Record<string, string> = {
  'task-budget': '预算提醒',
  'task-gate': '自动验收',
  'task-dispatcher': '自动派发',
  'completion-settlement': '系统',
};

export function eventActor(event: TaskEventDetail, name: (id: string) => string, fallback?: string | null) {
  if (event.actorId) {
    const id = event.actorId;
    return event.actorName || (Object.hasOwn(systemActors, id) ? systemActors[id] : name(id));
  }
  const legacy = event.agentId || fallback;
  return legacy ? name(legacy) : '历史记录（未记录操作人）';
}

function displayValue(field: string, value: FieldValue, name: (id: string) => string): string {
  if (value == null || value === '') return '';
  if (typeof value === 'boolean') return value ? '开启' : '关闭';
  if (typeof value === 'number') return value + ' 字';
  if (typeof value !== 'string') return '';
  switch (field) {
    case 'priority': {
      const key = value.toLowerCase();
      return Object.hasOwn(TASK_PRIORITY_NAMES, key)
        ? TASK_PRIORITY_NAMES[key as keyof typeof TASK_PRIORITY_NAMES]
        : value;
    }
    case 'status':
      return TASK_STATUS_LABELS[value as keyof typeof TASK_STATUS_LABELS] || value;
    case 'executionWindow':
      return TASK_EXECUTION_WINDOW_LABELS[value as keyof typeof TASK_EXECUTION_WINDOW_LABELS] || value;
    case 'preferredAgentId':
      return name(value);
    case 'dueAtUtc':
    case 'notBeforeUtc': {
      const date = dayjs(value);
      return date.isValid() ? date.format('YYYY-MM-DD HH:mm') : value;
    }
    default:
      return value;
  }
}

export function eventChanges(event: TaskEventDetail, name: (id: string) => string): string {
  if (!Array.isArray(event.changes)) return '';
  return event.changes.map((change) => {
    if (change?.field === 'budgetWarning' && typeof change.after === 'string') return change.after;
    if (!change || !Object.hasOwn(fields, change.field)) return '';
    const label = fields[change.field];
    const before = displayValue(change.field, change.before, name);
    const after = displayValue(change.field, change.after, name);
    if (!before && !after) return '';
    if (!after) return '清除了' + label + '（原为「' + before + '」）';
    if (!before) return '将' + label + '设置为「' + after + '」';
    if (before === after) return '修改了' + label + '（' + after + '）';
    return '将' + label + '从「' + before + '」修改为「' + after + '」';
  }).filter(Boolean).join('，');
}
