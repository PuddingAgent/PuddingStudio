import { render, screen } from '@testing-library/react';
import React from 'react';
import type { TaskDto } from '../../workspace-tasks/types';
import { TaskActivity } from './TaskRecords';
import type { TaskHistory } from './discussionApi';

function activity(events: TaskHistory['events']) {
  render(
    <TaskActivity
      task={{ updatedAtUtc: '2026-12-28T12:00:00Z', updatedBy: '归档者' } as TaskDto}
      history={{ events, assignments: [] }}
      name={(id) => id === 'agent-1' ? '小布' : id}
      select={jest.fn()}
      back={jest.fn()}
    />,
  );
}

const edit = { eventId: 'edit', kind: 'task.updated', createdAtUtc: '2026-12-27T12:00:00Z' };

it('后续归档不影响修改人，指派目标不冒充操作人，显示实际改动和本地时间', () => {
  activity([
    { ...edit, actorId: 'agent-1', agentId: 'target', changes: [
      { field: 'title', before: '核对周会清单', after: '核对周会议程' },
      { field: 'priority', before: 'p3', after: 'p1' },
      { field: 'dueAtUtc', before: null, after: new Date(2026, 11, 30, 18).toISOString() },
    ] },
    { eventId: 'archive', kind: 'task.archived', actorId: '归档者', createdAtUtc: '2026-12-28T12:00:00Z' },
  ]);
  expect(screen.getByText('小布')).toBeTruthy();
  expect(screen.queryByText('target')).toBeNull();
  expect(screen.getByText('归档者')).toBeTruthy();
  expect(screen.getByText(/将标题从「核对周会清单」修改为「核对周会议程」/)).toBeTruthy();
  expect(screen.getByText(/将优先级从「普通」修改为「高」/)).toBeTruthy();
  expect(screen.getByText(/将截止时间设置为「2026-12-30 18:00」/)).toBeTruthy();
});

it('无详情保留动作，旧事件缺失身份不借用后来的更新者', () => {
  activity([edit, { ...edit, eventId: 'create', kind: 'task.created', actorId: 'uid', actorName: '林晓' }]);
  expect(screen.getByText('历史记录（未记录操作人）')).toBeTruthy();
  expect(screen.getByText('修改了任务')).toBeTruthy();
  expect(screen.getByText('林晓')).toBeTruthy();
});
