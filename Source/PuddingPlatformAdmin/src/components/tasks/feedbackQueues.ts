import type { TaskDto } from '@/contracts/tasks';

export function isFeedback(task: TaskDto) {
  return task.workItemKind === 'issue' ||
    (task.workItemKind === 'defect' && !!task.reporterUserId);
}

export function needsTriage(task: TaskDto) {
  return task.triageState === 'pending_triage' || task.triageState === 'need_info';
}

export function needsReview(task: TaskDto) {
  return task.status === 'NeedsReview' &&
    (task.workItemKind === 'defect' || task.workItemKind === 'requirement') &&
    (!task.triageState || task.triageState === 'accepted');
}

export function canDispatchTask(task: TaskDto) {
  return task.workItemKind !== 'issue' && (!task.triageState || task.triageState === 'accepted');
}
