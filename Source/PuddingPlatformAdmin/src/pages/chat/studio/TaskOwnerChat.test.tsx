import * as React from 'react';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { request } from '@umijs/max';
import { cancelConversationTurn, submitConversationTurn, subscribeSessionEvents } from '@/services/platform/api';
type TaskDto = import('../../workspace-tasks/types').TaskDto;
type Slots = import('../surface/EmbeddedChatSurface').SurfaceSlotProps<import('../types').ChatTurn>;
import TaskOwnerChat from './TaskOwnerChat';

jest.mock('@umijs/max', () => ({
  request: jest.fn(), useModel: () => ({ initialState: { currentUser: { userid: 'user' } } }),
}));
jest.mock('@/services/platform/api', () => ({
  cancelConversationTurn: jest.fn(), submitConversationTurn: jest.fn(), subscribeSessionEvents: jest.fn(),
}));
jest.mock('../components/SurfaceMessageList', () => ({
  SurfaceMessageList: ({ session }: Slots) => (
    <div>{session.turns.map(t => <div key={t.turnId} data-testid={t.turnId} data-streaming={!!t.assistant.isStreaming}>
      <span>{t.userMessage.text}</span><span>{t.assistant.answerMarkdown}</span>
    </div>)}</div>
  ),
}));

const card = {
  workspaceId: 'team/1', taskId: 'a', activeAssignmentId: 'mine',
  ownerChat: { sessionId: 'isolated', agentId: 'crew.owner', assignmentId: 'mine' },
} as TaskDto;
const session = {
  sessionId: 'isolated', conversationId: 'isolated', scope: 'TaskBound', readOnly: false,
  snapshot: { conversationId: 'isolated', snapshotCursor: 2, visibleTurns: [], history: {
    items: [{ role: 'agent', messageId: 'm', turnId: 'old', preview: '已有记录', createdAt: 20 }], hasMore: false,
  } },
};
const ui = (task: TaskDto) => <TaskOwnerChat task={task} workspaceId="team/1" />;
beforeEach(() => {
  jest.clearAllMocks();
  (request as jest.Mock).mockResolvedValue(session);
});

it('只向本单专属会话发消息，过滤外部帧，切单释放订阅', async () => {
  (submitConversationTurn as jest.Mock).mockResolvedValue({
    conversationId: 'isolated', turnIds: ['t'], messageId: 'user-input',
  });
  const view = render(ui(card));
  await screen.findByText('已有记录');
  expect(request).toHaveBeenCalledWith('/api/workspaces/team%2F1/sessions/ensure-scoped', expect.objectContaining({
    data: { taskId: 'a', agentId: 'crew.owner', sessionId: 'isolated', scope: 'task' },
  }));
  const [[id, frame, signal, options]] = (subscribeSessionEvents as jest.Mock).mock.calls;
  expect([id, options.afterSequence]).toEqual(['isolated', 2]);
  fireEvent.change(screen.getByRole('textbox'), { target: { value: '补充用例' } });
  fireEvent.click(screen.getByText('发送'));
  await waitFor(() => expect(submitConversationTurn).toHaveBeenCalledWith('team/1', 'isolated',
    expect.objectContaining({ recipients: { type: 'agent', agentIds: ['crew.owner'] },
      content: [{ type: 'text', text: '补充用例' }] }), expect.anything()));
  await screen.findByText('补充用例');
  act(() => {
    frame({ conversationId: 'main', sequenceNum: 3, type: 'turn.completed', turnId: 't', reply: '无关回复' });
    frame({ conversationId: id, sequenceNum: 3, type: 'message.content.appended', turnId: 't', delta: '在处理' });
  });
  expect(screen.queryByText('无关回复')).toBeNull();
  expect(screen.getByText('在处理')).toBeTruthy();
  act(() => frame({ conversationId: id, sequenceNum: 4, type: 'turn.completed', turnId: 't', reply: '处理完成' }));
  expect(screen.getByText('处理完成')).toBeTruthy();
  view.rerender(ui({ ...card, taskId: 'b', ownerChat: undefined, activeAssignmentId: undefined }));
  expect(signal.aborted).toBe(true);
  expect(screen.queryByRole('textbox')).toBeNull();
});

it('问候收到回执即显示排队，区分上一轮、生成、工具及取消，终态清除操作', async () => {
  (submitConversationTurn as jest.Mock).mockResolvedValue({
    conversationId: 'isolated', turnIds: ['greeting'], messageId: 'hello',
  });
  render(ui({ ...card, executionView: { boardBucket: 'Ready', isComplete: true, activeExecutions: [] } }));
  await screen.findByText('已有记录');
  const [[conversationId, frame]] = (subscribeSessionEvents as jest.Mock).mock.calls;
  let seq = 2;
  const emit = (type: string, turnId = 'greeting') => act(() => {
    frame({ conversationId, sequenceNum: ++seq, type, turnId });
  });
  emit('turn.started', 'previous');
  fireEvent.change(screen.getByRole('textbox'), { target: { value: '你好' } });
  fireEvent.click(screen.getByText('发送'));
  await screen.findByText('你好');
  expect(screen.getByText(/排队中.*上一轮/)).toBeTruthy();
  emit('turn.accepted');
  emit('turn.completed', 'previous');
  expect(screen.getByText(/排队中/)).toBeTruthy();
  emit('turn.started');
  expect(screen.getByText(/生成中/)).toBeTruthy();
  emit('tool.call.requested');
  expect(screen.getByText(/等待工具/)).toBeTruthy();
  emit('tool.call.completed');
  expect(screen.getByText(/生成中/)).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: '停止生成' }));
  await waitFor(() => expect(cancelConversationTurn).toHaveBeenCalledWith('team/1', 'isolated', 'greeting'));
  expect(await screen.findByText(/正在取消/)).toBeTruthy();
  emit('turn.cancelled');
  expect(screen.queryByText(/正在取消|生成中|排队中/)).toBeNull();
});

it('排队时可取消本条，失败后仍可重试，取消确认后移除操作', async () => {
  (submitConversationTurn as jest.Mock).mockResolvedValueOnce({
    conversationId: 'isolated', turnIds: ['pending'], messageId: 'm2',
  });
  (cancelConversationTurn as jest.Mock).mockRejectedValueOnce(new Error('offline'));
  render(ui(card));
  await screen.findByText('已有记录');
  fireEvent.change(screen.getByRole('textbox'), { target: { value: '继续' } });
  fireEvent.click(screen.getByText('发送'));
  fireEvent.click(await screen.findByText('取消排队'));
  expect(await screen.findByRole('alert')).toBeTruthy();
  fireEvent.click(await screen.findByText('取消排队'));
  await waitFor(() => expect(cancelConversationTurn).toHaveBeenCalledTimes(2));
  expect(cancelConversationTurn).toHaveBeenLastCalledWith('team/1', 'isolated', 'pending');
  const [[conversationId, frame]] = (subscribeSessionEvents as jest.Mock).mock.calls;
  act(() => frame({ conversationId, sequenceNum: 3, type: 'turn.cancelled', turnId: 'pending' }));
  expect(screen.queryByText(/正在取消|取消排队/)).toBeNull();
});

it('拒绝以主会话或其他单据会话替代指定会话', async () => {
  (request as jest.Mock).mockResolvedValueOnce({ ...session, scope: 'ResidentMain' })
    .mockResolvedValueOnce({ ...session, sessionId: 'other', conversationId: 'other',
      snapshot: { ...session.snapshot, conversationId: 'other' } });
  render(ui(card));
  fireEvent.click(await screen.findByText('重试'));
  await screen.findByText('重试');
  expect(request).toHaveBeenCalledTimes(2);
  expect(subscribeSessionEvents).not.toHaveBeenCalled();
  expect(screen.queryByRole('textbox')).toBeNull();
});

it('重开仅从本单有效指派恢复，服务端只读时无输入器', async () => {
  (request as jest.Mock).mockResolvedValueOnce({ assignments: [
    { agentId: 'crew.old', attemptId: 'old' }, { agentId: 'crew.current', attemptId: 'mine' },
  ] }).mockResolvedValueOnce({ ...session, readOnly: true });
  render(ui({ ...card, ownerChat: undefined }));
  await screen.findByText('只读会话');
  expect(request).toHaveBeenLastCalledWith('/api/workspaces/team%2F1/sessions/ensure-scoped',
    expect.objectContaining({ data: { taskId: 'a', agentId: 'crew.current', scope: 'task', sessionId: undefined } }));
  expect(screen.queryByRole('textbox')).toBeNull();
  expect(subscribeSessionEvents).not.toHaveBeenCalled();
});

it.each([
  [1, false, false], [2, false, false], [3, false, false], [0, true, false], [0, false, true],
] as const)('打开负责人对话时依据回合终态 %s 和停止状态 %s 决定是否继续输出', async (terminalState, stopped, streaming) => {
  const active = { turnId: 'old', terminalState, activePreview: '中断前文字', process: {} };
  (request as jest.Mock).mockResolvedValueOnce({ ...session, snapshot: {
    ...session.snapshot, activeTurn: active, visibleTurns: [active],
  } });
  render(ui({ ...card, blockerKind: stopped ? 'execution_stopped' : undefined }));
  const row = await screen.findByTestId('old');
  expect(row.dataset.streaming).toBe(String(streaming));
  expect(row.textContent).toContain(terminalState ? '已有记录' : '中断前文字');
});

it('历史已有结束记录时不让过期的活动快照重新开启输出', async () => {
  (request as jest.Mock).mockResolvedValueOnce({ ...session, snapshot: {
    ...session.snapshot,
    activeTurn: { turnId: 'old', terminalState: 0, activePreview: '旧快照', process: {} },
    visibleTurns: [{ turnId: 'old', terminalState: 2, process: {} }],
  } });
  render(ui(card));
  const row = await screen.findByTestId('old');
  expect(row.dataset.streaming).toBe('false');
  expect(row.textContent).toContain('已有记录');
});

it('指派释放后仍可按已核实的负责人打开本单回复，忽略旧的本地回执', async () => {
  render(ui({ ...card, status: 'NeedsReview', activeAssignmentId: undefined,
    executionView: { boardBucket: 'Waiting', isComplete: true, activeExecutions: [],
      ownerReply: { assignmentId: 'latest', agentId: 'crew.latest', startedAtUtc: '', completedAtUtc: '' } },
  }));
  await screen.findByText('已有记录');
  expect(request).toHaveBeenCalledTimes(1);
  expect(request).toHaveBeenCalledWith(expect.stringContaining('ensure-scoped'),
    expect.objectContaining({ data: expect.objectContaining({ taskId: 'a', agentId: 'crew.latest' }) }));
});

it('已回收的负责人只读打开本单会话，不再查找当前指派', async () => {
  (request as jest.Mock).mockResolvedValueOnce({ ...session, readOnly: true });
  render(ui({ ...card, activeAssignmentId: undefined, ownerChat: undefined,
    ownerProfile: { lifecycle: 'TaskBound', agentId: 'crew.archived', isReclaimed: true,
      displayName: '负责人', sourceTemplateId: 'dev', sourceTemplateName: '开发', capabilities: [] },
  }));
  await screen.findByText('只读会话');
  expect(request).toHaveBeenCalledTimes(1);
  expect(request).toHaveBeenCalledWith(expect.stringContaining('ensure-scoped'),
    expect.objectContaining({ data: expect.objectContaining({ taskId: 'a', agentId: 'crew.archived' }) }));
  expect(screen.queryByRole('textbox')).toBeNull();
});
