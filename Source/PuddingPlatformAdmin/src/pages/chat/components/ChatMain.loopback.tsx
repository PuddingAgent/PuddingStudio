// Invoked only by ScopedChatHttpTests with ChatLoopbackEnvironment.
import * as React from 'react';
import { App } from 'antd';
import {
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from '@testing-library/react';
import { submitConversationTurn } from '@/services/platform/api';
import { ensureScopedSession } from '../client/conversationOpenApi';
import { subscribeScopedFrames } from '../client/surfaceTransport';
import { useChatState } from '../hooks/useChatState';
import { createChatSessionRuntime } from '../surface/useChatSessionRuntime';
import { EmbeddedChatSurface } from '../surface/EmbeddedChatSurface';
import { createChatMainElement } from './chatMainFixture';
import ChatMain from './ChatMain';

declare const chatTestIds: {
  main: string;
  task: string;
  card: string;
  otherCard: string;
};
const agentId = 'scoped-test';
const workspaceId = 'default';
const mockMain = () => ({
  sessionId: chatTestIds.main,
  workspaceId: 'default',
  principalKind: 'agent',
  principalId: 'scoped-test',
  sessionRole: 'Main',
  sessionType: 'ServiceSession',
  title: 'Main',
  status: 'Idle',
  createdAt: '2026-12-21T00:00:00Z',
});

// The resident catalog, list and composer are fixtures. HTTP POSTs and SSE
// subscriptions use the real API functions, socket and ASP.NET pipeline.
jest.mock('../outbox/commandOutbox', () => ({
  flushOutbox: async () => ({ sent: 0, failed: 0 }),
}));
jest.mock('./IntentConsole', () => () => null);
jest.mock('./MessageList', () => () => null);
jest.mock('@/components', () => ({ WorkspaceNavigationHeader: () => null }));
jest.mock('@/components/GlobalSearch', () => ({
  useSearchScope: () => jest.fn(),
}));
jest.mock('../hooks/useInitialIdleReady', () => ({
  useInitialIdleReady: () => false,
}));
jest.mock('@umijs/max', () => ({
  history: { push: jest.fn() },
  request: async (path: string, options: any) => {
    if (!path.endsWith('/ensure-scoped') && !path.endsWith('/turns')) return {};
    const response = await fetch(path, {
      method: options.method,
      signal: options.signal,
      body: JSON.stringify(options.data),
      headers: { ...options.headers, 'Content-Type': 'application/json' },
    });
    if (!response.ok) throw new Error('Unexpected HTTP ' + response.status);
    return response.json();
  },
}));
jest.mock('@/services/platform/api', () => ({
  ...jest.requireActual('@/services/platform/api'),
  listWorkspaces: async () => [
    { workspaceId: 'default', name: 'Default', isEnabled: true },
  ],
  listWorkspaceAgents: async () => [
    { agentId: 'scoped-test', name: 'Agent', isEnabled: true },
  ],
  listSessions: async () => [mockMain()],
  ensureMainSession: async () => mockMain(),
  getSessionSubAgents: async () => [],
  getAgentMessageQueue: async () => ({ items: [] }),
}));

it('opens two independent sockets, submits ten task turns and leaves the main window intact', async () => {
  const resident = await ensureScopedSession(
    { workspaceId, agentId, scope: 'resident', sessionId: chatTestIds.main },
    new AbortController().signal,
  );
  expect(resident.sessionId).toBe(chatTestIds.main);
  const taskFrames: string[] = [];
  const mainFrames: string[] = [];
  const selections: (string | null)[] = [];
  let switchedSession: string | undefined;
  const runtime = createChatSessionRuntime<{ turnId: string }>('admin', {
    async ensureScoped(target, signal) {
      const opened = await ensureScopedSession(target, signal);
      if (target.taskId === chatTestIds.otherCard)
        switchedSession = opened.sessionId;
      expect(opened.snapshot.history.items).toEqual([]);
      return { ...opened, snapshot: { ...opened.snapshot, turns: [] } };
    },
    subscribe: subscribeScopedFrames,
    project(turns, frame) {
      if (frame.target) taskFrames.push(String(frame.target));
      return turns;
    },
    async command(id, command, signal) {
      if (command.kind !== 'send') throw new Error('Unexpected test command');
      const receipt = await submitConversationTurn(
        workspaceId,
        id,
        {
          clientRequestId: crypto.randomUUID(),
          clientMessageId: crypto.randomUUID(),
          recipients: { type: 'agent', agentIds: [agentId] },
          content: [{ type: 'text', text: command.draft.text }],
        },
        signal,
      );
      expect(receipt.conversationId).toBe(chatTestIds.task);
    },
    history: async () => {
      throw new Error('Unexpected pagination');
    },
  });
  const base = createChatMainElement().props;
  function Windows({ taskId }: { taskId?: string }) {
    const chat = useChatState('?workspaceId=default&agentId=scoped-test', {
      agentProjectionOwnsMainSession: true,
      resolveProjectionCursor: (id) =>
        id === resident.sessionId ? resident.snapshot.snapshotCursor : null,
      onProjectionOwnedMainEvent: (event) => {
        const target = (event as Record<string, unknown>).target;
        if (target) mainFrames.push(String(target));
      },
    });
    React.useEffect(() => {
      if (selections.length || chat.selectedSessionId)
        selections.push(chat.selectedSessionId);
    }, [chat.selectedSessionId]);
    return (
      <>
        <output>{chat.selectedSessionId}</output>
        <ChatMain
          {...base}
          agentId={agentId}
          selectedSessionId={chat.selectedSessionId}
          turns={chat.turns}
          inputValue={chat.inputValue}
          onInputChange={chat.setInputValue}
        />
        {taskId && (
          <EmbeddedChatSurface
            variant="modal"
            label="任务"
            runtime={runtime}
            binding={{ workspaceId, agentId, taskId, scope: 'task' }}
            MessageList={() => null}
          />
        )}
      </>
    );
  }
  const ui = (card?: string) => (
    <App>
      <Windows taskId={card} />
    </App>
  );
  const view = render(ui());
  await screen.findByText(chatTestIds.main);
  view.rerender(ui(chatTestIds.card));
  const popup = within(screen.getByRole('region', { name: '任务' }));
  const input = await popup.findByRole('textbox');
  await waitFor(
    () => {
      expect(mainFrames).toEqual([chatTestIds.main]);
      expect(taskFrames).toEqual([chatTestIds.task]);
    },
    { timeout: 10000 },
  );
  for (let i = 1; i <= 10; i++) {
    fireEvent.change(input, { target: { value: 'task turn ' + i } });
    fireEvent.click(popup.getByText('发送'));
    await waitFor(() => expect((input as HTMLTextAreaElement).value).toBe(''));
  }
  view.rerender(ui(chatTestIds.otherCard));
  await waitFor(
    () => {
      expect(switchedSession).toBeTruthy();
      expect(switchedSession).not.toBe(chatTestIds.task);
      expect(taskFrames).toEqual([chatTestIds.task, switchedSession]);
    },
    { timeout: 10000 },
  );
  expect(mainFrames).toEqual([chatTestIds.main]);
  view.rerender(ui());
  expect(screen.getByText(chatTestIds.main)).toBeTruthy();
  expect(selections).toEqual([chatTestIds.main]);
  view.unmount();
  runtime.dispose();
}, 45000);
