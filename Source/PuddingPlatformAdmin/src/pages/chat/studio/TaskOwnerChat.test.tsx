import * as React from 'react';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { request } from '@umijs/max';
import { submitConversationTurn, subscribeSessionEvents } from '@/services/platform/api';
type TaskDto = import('../../workspace-tasks/types').TaskDto;
type Slots = import('../surface/EmbeddedChatSurface').SurfaceSlotProps<import('../types').ChatTurn>;
import TaskOwnerChat from './TaskOwnerChat';

jest.mock('@umijs/max', () => ({
  request: jest.fn(), useModel: () => ({ initialState: { currentUser: { userid: 'user' } } }),
}));
jest.mock('@/services/platform/api', () => ({
  submitConversationTurn: jest.fn(), subscribeSessionEvents: jest.fn(),
}));
jest.mock('../components/SurfaceMessageList', () => ({
  SurfaceMessageList: ({ session }: Slots) => (
    <div>{session.turns.map(t => <div key={t.turnId}>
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
