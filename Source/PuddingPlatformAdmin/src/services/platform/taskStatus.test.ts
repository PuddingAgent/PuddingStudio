import {
  assignmentStatusLabel,
  NODE_STATUS_LABELS,
  RUN_STATUS_LABELS,
  TASK_STATUS_LABELS,
  taskStatusOption,
} from './taskStatus';

it('任务、派单、节点与运行记录共用状态文案', () => {
  expect(assignmentStatusLabel('InProgress')).toBe(TASK_STATUS_LABELS.InProgress);
  expect(NODE_STATUS_LABELS.running).toBe(TASK_STATUS_LABELS.InProgress);
  expect(RUN_STATUS_LABELS.active).toBe(TASK_STATUS_LABELS.InProgress);
  for (const key of ['completed', 'failed', 'cancelled', 'paused', 'awaitingHumanInput'])
    expect(NODE_STATUS_LABELS[key]).toBe(RUN_STATUS_LABELS[key]);
  expect(assignmentStatusLabel('Rejected')).toBe('未接手');
  expect(assignmentStatusLabel('unknown')).toBe('已记录');
  expect(assignmentStatusLabel('constructor')).toBe('已记录');
  expect(TASK_STATUS_LABELS.Backlog).toBe(TASK_STATUS_LABELS.Ready);
  expect(taskStatusOption('Backlog')).not.toBe(taskStatusOption('Ready'));
});
