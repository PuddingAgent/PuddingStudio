import { renderHook } from '@testing-library/react';
import { watchTasks } from '@/services/platform/taskWatch';
import { attentionCenter } from '@/utils/attentionCenter';
import { useNotificationSound } from './useNotificationSound';
import {
  createInboxObserver,
  watchTaskCompletions,
} from './workspaceAttention';

jest.mock('@/services/platform/taskWatch', () => ({
  watchTasks: jest.fn(async () => {}),
}));
jest.mock('@/utils/attentionCenter', () => ({
  attentionCenter: { notify: jest.fn(), markBaselineKeys: jest.fn() },
}));

beforeEach(() => {
  jest.clearAllMocks();
  sessionStorage.clear();
});

it('首屏历史回复静默，首屏仍在生成的回复成功后只通知一次', () => {
  const turn = (turnId: string, isStreaming: boolean) => ({
    turnId,
    userMessage: {
      id: turnId,
      text: '',
      timestamp: 1,
      status: 'success' as const,
    },
    assistant: {
      id: turnId,
      status: isStreaming ? ('streaming' as const) : ('success' as const),
      timelineItems: [],
      answerMarkdown: isStreaming ? '' : '已完成',
      isStreaming,
      renderMode: 'structured' as const,
    },
  });
  const { rerender } = renderHook(
    (streaming: boolean) =>
      useNotificationSound([turn('old', false), turn('live', streaming)], true),
    { initialProps: true },
  );
  expect(attentionCenter.markBaselineKeys).toHaveBeenCalledWith(['turn:old']);
  expect(attentionCenter.notify).not.toHaveBeenCalled();
  rerender(false);
  rerender(false);
  expect(attentionCenter.notify).toHaveBeenCalledTimes(1);
  expect(attentionCenter.notify).toHaveBeenCalledWith(
    expect.objectContaining({ eventKey: 'turn:live', completion: 'reply' }),
  );
});

it('任务流忽略历史、非完成和离开工作区后的事件，使用稳定的事件编号去重', () => {
  const stop = watchTaskCompletions('ws');
  const stream = jest.mocked(watchTasks).mock.calls[0][0];
  const event = {
    taskId: 'a',
    sequence: 1,
    workspaceId: 'ws',
    eventType: 'task.completed',
    createdAtUtc: new Date(Date.now() + 1000).toISOString(),
  } as const;
  stream.onEvent({ ...event, createdAtUtc: '2020-01-01T00:00:00Z' }, '1');
  stream.onEvent({ ...event, eventType: 'task.updated' }, '2');
  window.dispatchEvent(new Event('pagehide'));
  expect(sessionStorage.getItem('pudding:attentionCursor:ws')).toBe('2');
  stream.onEvent(event, '3');
  stop();
  expect(stream.signal.aborted).toBe(true);
  stream.onEvent(event, '4');
  expect(attentionCenter.notify).toHaveBeenCalledTimes(1);
  expect(attentionCenter.notify).toHaveBeenCalledWith(
    expect.objectContaining({
      priority: 'p2',
      completion: 'task',
      eventKey: 'task:ws:a:3',
    }),
  );
  watchTaskCompletions('ws')();
  expect(jest.mocked(watchTasks).mock.calls[1][0].afterId).toBe('3');
});

it('待办首屏静默，审批、提问和阶段确认仅在新出现时发出需要我提醒', () => {
  const observe = createInboxObserver('ws');
  const inbox: Parameters<typeof observe>[0] = {
    questions: [],
    approvals: [],
    taskConfirmations: [
      { taskId: 'a', confirmationId: 'first', title: '历史' },
    ],
    blockedAlerts: [],
    approvalHotspots: [],
  };
  observe(inbox);
  expect(attentionCenter.markBaselineKeys).toHaveBeenCalledWith([
    'confirm:ws:first',
  ]);
  expect(attentionCenter.notify).not.toHaveBeenCalled();
  inbox.approvals.push({
    approvalId: 'ok',
    toolName: 'read',
    description: '读取',
    sessionId: 's',
  });
  inbox.questions.push({
    questionId: 'q',
    workspaceId: 'ws',
    agentId: 'agent',
    title: '提问',
    questions: [],
    status: 'pending',
    createdAtUtc: '',
  });
  inbox.taskConfirmations.push({
    taskId: 'a',
    confirmationId: 'second',
    title: '新阶段',
  });
  observe(inbox);
  observe(inbox);
  expect(
    jest
      .mocked(attentionCenter.notify)
      .mock.calls.map(([input]) => [input.priority, input.eventKey]),
  ).toEqual([
    ['p0', 'approval:ws:ok'],
    ['p0', 'question:q'],
    ['p0', 'confirm:ws:second'],
  ]);
});
