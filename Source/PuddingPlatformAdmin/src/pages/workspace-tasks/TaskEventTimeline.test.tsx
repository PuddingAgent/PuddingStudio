import { fireEvent, render, screen } from '@testing-library/react';
import React from 'react';
import { TaskEventTimeline } from './TaskEventTimeline';

it('时间线优先显示操作人和字段变更，兼容原有事件', async () => {
  const event = { taskId: 't', workspaceId: 'ws', createdAtUtc: '2026-12-27T00:00:00Z' };
  render(<TaskEventTimeline events={[
    { ...event, eventType: 'task.updated', sequence: 2, actorId: 'admin', agentId: 'target',
      changes: [
        { field: 'title', before: '旧标题', after: '新标题' },
        { field: 'autoDispatchEnabled', before: true, after: false },
        { field: 'unrecognized', before: 'raw', after: 'raw' },
      ],
    },
    { ...event, eventType: 'task.created', sequence: 1 },
  ]} />);
  fireEvent.click(screen.getByText('事件时间线（2）'));
  expect(await screen.findByText('admin')).toBeTruthy();
  expect(screen.queryByText(/target|unrecognized|raw/)).toBeNull();
  expect(screen.getByText(/将标题从「旧标题」修改为「新标题」/)).toBeTruthy();
  expect(screen.getByText(/将自动派发从「开启」修改为「关闭」/)).toBeTruthy();
  expect(screen.getByText('历史记录（未记录操作人）')).toBeTruthy();
});
