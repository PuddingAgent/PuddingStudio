import { act, renderHook, waitFor } from '@testing-library/react';
import { App } from 'antd';
import * as React from 'react';
import {
  compactSession,
  createSession,
  ensureMainSession,
  executeConversationSystemCommand,
  getAgentMessageQueue,
  getConversationBootstrap,
  getSessionSubAgents,
  listSessionMessages,
  listSessions,
  listWorkspaceAgents,
  listWorkspaces,
  submitConversationTurn,
  subscribeSessionEvents,
} from '@/services/platform/api';
import { enqueueCommand, flushOutbox } from '../outbox/commandOutbox';
import { useChatState } from './useChatState';

jest.mock('@/utils/debug', () => ({
  installPerfDiagnostics: jest.fn(),
  markPerf: jest.fn(),
  measurePerf: jest.fn(),
  recordPerfEvent: jest.fn(),
  recordPerfStep: jest.fn(),
  writeDebugSessionState: jest.fn(),
  writeDebugTrace: jest.fn(),
}));

jest.mock('@/services/platform/api', () => ({
  archiveSession: jest.fn(),
  compactSession: jest.fn(),
  createSession: jest.fn(),
  createChatSteeringMessage: jest.fn(),
  createWorkspace: jest.fn(),
  createWorkspaceAgent: jest.fn(),
  deleteSession: jest.fn(),
  ensureMainSession: jest.fn(),
  executeConversationSystemCommand: jest.fn(),
  getAgentMessageQueue: jest.fn(),
  getConversationBootstrap: jest.fn(),
  getSessionSubAgents: jest.fn(),
  listSessions: jest.fn(),
  listSessionMessages: jest.fn(),
  listTeams: jest.fn(),
  listWorkspaceAgents: jest.fn(),
  listWorkspaces: jest.fn(),
  renameSession: jest.fn(),
  submitConversationTurn: jest.fn(),
  subscribeSessionEvents: jest.fn(),
  subscribeWorkspaceNotifications: jest.fn(),
}));

jest.mock('../outbox/commandOutbox', () => ({
  dequeueCommand: jest.fn().mockResolvedValue(undefined),
  enqueueCommand: jest.fn().mockResolvedValue(undefined),
  flushOutbox: jest.fn().mockResolvedValue({ sent: 0, failed: 0 }),
  markSending: jest.fn().mockResolvedValue(undefined),
}));

type Deferred<T> = {
  promise: Promise<T>;
  resolve: (value: T) => void;
};

const deferred = <T,>(): Deferred<T> => {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((r) => {
    resolve = r;
  });
  return { promise, resolve };
};

const workspace = {
  id: 1,
  workspaceId: 'default',
  slug: 'default',
  teamId: 'team-1',
  teamName: '默认团队',
  name: '默认工作空间',
  isEnabled: true,
  isFrozen: false,
  memberCount: 1,
  teamAccessPolicy: 'Write',
  companyAccessPolicy: 'None',
  createdAt: '2026-06-06T00:00:00Z',
};

const agents = [
  {
    agentId: 'agent-a',
    name: 'Agent A',
    displayName: 'Agent A',
    sourceTemplateId: 'global:a',
    isEnabled: true,
    isFrozen: false,
    createdAt: '2026-06-06T00:00:00Z',
    updatedAt: '2026-06-06T00:00:00Z',
  },
  {
    agentId: 'agent-b',
    name: 'Agent B',
    displayName: 'Agent B',
    sourceTemplateId: 'global:b',
    isEnabled: true,
    isFrozen: false,
    createdAt: '2026-06-06T00:00:00Z',
    updatedAt: '2026-06-06T00:00:00Z',
  },
];

const sessions = [
  {
    sessionId: 'session-a',
    workspaceId: 'default',
    agentTemplateId: 'global:a',
    channelId: 'admin-chat',
    ownerUserId: 'admin',
    sessionType: 'ServiceSession',
    sessionRole: 'Main',
    status: 'Idle',
    principalKind: 'agent',
    principalId: 'agent-a',
    title: 'Agent A',
    createdAt: '2026-06-06T00:00:00Z',
    lastActiveAt: '2026-06-06T00:00:00Z',
  },
  {
    sessionId: 'session-b',
    workspaceId: 'default',
    agentTemplateId: 'global:b',
    channelId: 'admin-chat',
    ownerUserId: 'admin',
    sessionType: 'ServiceSession',
    sessionRole: 'Main',
    status: 'Idle',
    principalKind: 'agent',
    principalId: 'agent-b',
    title: 'Agent B',
    createdAt: '2026-06-06T00:00:00Z',
    lastActiveAt: '2026-06-06T00:00:01Z',
  },
];

const messagePage = (prefix: string) => ({
  items: [
    { id: 1, role: 'user' as const, content: `${prefix} user`, createdAt: 1 },
    {
      id: 2,
      role: 'agent' as const,
      content: `${prefix} answer`,
      createdAt: 2,
    },
  ],
  hasMore: false,
  oldestCreatedAt: null,
});

const wrapper = ({ children }: any) => <App>{children}</App>;

describe('useChatState session selection races', () => {
  beforeEach(() => {
    localStorage.clear();
    jest.clearAllMocks();
    (submitConversationTurn as jest.Mock).mockReset();
    (getConversationBootstrap as jest.Mock).mockResolvedValue({
    turns: [],
    snapshotCursor: 0,
  });
  (getSessionSubAgents as jest.Mock).mockResolvedValue([]);
  (listWorkspaces as jest.Mock).mockResolvedValue([workspace]);
    (listWorkspaceAgents as jest.Mock).mockResolvedValue(agents);
    (listSessions as jest.Mock).mockResolvedValue(sessions);
    (ensureMainSession as jest.Mock).mockResolvedValue(sessions[0]);
    (executeConversationSystemCommand as jest.Mock).mockResolvedValue({
      conversationId: 'session-a',
      clientMessageId: 'client-message',
      responseMessageId: 'system-response',
      command: '/yolo',
      message: 'Runtime mode is now Yolo (memory-only, lost on restart).',
      runtimeMode: 'Yolo',
    });
    (getAgentMessageQueue as jest.Mock).mockResolvedValue({
      workspaceId: 'default',
      agentId: 'agent-a',
      items: [],
    });
    (subscribeSessionEvents as jest.Mock).mockImplementation(() => undefined);
    globalThis.fetch = jest.fn().mockResolvedValue({
      ok: true,
      json: async () => ({ events: [], hasMore: false, totalEventCount: 0 }),
    }) as jest.Mock;
  });

  it.each(['session-a', undefined])('只读用户只打开已有主会话 %s，不发起创建', async (mainSessionId) => {
    (listWorkspaces as jest.Mock).mockResolvedValue([{ ...workspace, currentUserAccessLevel: 'ReadOnly' }]);
    (listWorkspaceAgents as jest.Mock).mockResolvedValue([{ ...agents[0], mainSessionId }]);
    const { result } = renderHook(
      () => useChatState('?workspaceId=default', { ownerUserId: 'alice', agentProjectionOwnsMainSession: true }),
      { wrapper },
    );
    await waitFor(() => expect(result.current.agentId).toBe('agent-a'));
    expect(result.current.isReadOnlyWorkspace).toBe(true);
    expect(result.current.selectedSessionId).toBe(mainSessionId ?? null);
    await act(async () => { await result.current.resetConversation(); });
    await act(async () => { await result.current.sendMessage('只读请求'); });
    expect(flushOutbox).not.toHaveBeenCalled();
    expect(enqueueCommand).not.toHaveBeenCalled();
    expect(submitConversationTurn).not.toHaveBeenCalled();
    expect(createSession).not.toHaveBeenCalled();
    expect(ensureMainSession).not.toHaveBeenCalled();
  });

  it('仅在确认可写后恢复当前账号的命令，退出页面时终止重放', async () => {
    const { result, unmount } = renderHook(
      () => useChatState('?workspaceId=default', { ownerUserId: 'alice', agentProjectionOwnsMainSession: true }),
      { wrapper },
    );
    await waitFor(() => expect(result.current.selectedSessionId).toBe('session-a'));
    expect(flushOutbox).toHaveBeenCalledTimes(1);
    const scope = (flushOutbox as jest.Mock).mock.calls[0][0];
    expect(scope).toMatchObject({ ownerUserId: 'alice', workspaceId: 'default' });
    (submitConversationTurn as jest.Mock).mockResolvedValueOnce({
      success: true, status: 'accepted', messageId: 'outgoing', conversationId: 'session-a',
      turnIds: ['turn-a'], eventCursor: 1,
    });
    await act(async () => { await result.current.sendMessage('在线消息'); });
    expect(enqueueCommand).toHaveBeenCalledWith(expect.objectContaining({
      ownerUserId: 'alice', workspaceId: 'default',
    }));
    unmount();
    expect(scope.signal.aborted).toBe(true);
  });

  it('routes direct-link events to the matching main conversation once its snapshot arrives', async () => {
    (listSessionMessages as jest.Mock).mockResolvedValue(messagePage('history'));
    const receive = jest.fn();
    const main = {
      workspaceId: 'default', agentId: 'agent-a', mainSessionId: 'session-a',
      ownerUserId: 'admin', messages: [], eventCursor: 4, updatedAt: sessions[0].lastActiveAt,
    };
    const { result, rerender } = renderHook(
      ({ view }: { view: typeof main | null }) =>
        useChatState('?workspaceId=default&agentId=agent-a&sessionId=session-a', {
          agentProjectionOwnsMainSession: true,
          projectedConversation: view,
          onProjectionOwnedMainEvent: view ? receive : undefined,
        }),
      { wrapper, initialProps: { view: null as typeof main | null } },
    );
    await waitFor(() => expect(result.current.selectedSessionId).toBe('session-a'));
    await waitFor(() => expect(subscribeSessionEvents).toHaveBeenCalled());
    const emit = (sequence: number) => act(() => {
      const calls = (subscribeSessionEvents as jest.Mock).mock.calls;
      calls[calls.length - 1][1]({
        type: 'turn.accepted', eventId: 'accepted-' + sequence, conversationId: 'session-a',
        userMessageId: 'cli-dm-reply-' + sequence, turnId: 't' + sequence, sequence, sequenceNum: sequence,
      });
    });
    rerender({ view: { ...main, mainSessionId: 'different-session' } });
    emit(5);
    rerender({ view: { ...main, agentId: 'agent-b' } });
    emit(6);
    rerender({ view: { ...main, workspaceId: 'different-workspace' } });
    emit(7);
    expect(receive).not.toHaveBeenCalled();
    rerender({ view: main });
    emit(8);
    rerender({ view: { ...main, mainSessionId: 'different-session' } });
    emit(9);
    expect(receive).toHaveBeenCalledTimes(1);
    expect(receive).toHaveBeenCalledWith(expect.objectContaining({ userMessageId: 'cli-dm-reply-8' }));
  });

  it('lets the agent projection own initial main-session loading while keeping the canonical event channel', async () => {
    (listSessionMessages as jest.Mock).mockResolvedValue(
      messagePage('legacy-history'),
    );

    const { result } = renderHook(
      () =>
        useChatState('?workspaceId=default', {
          agentProjectionOwnsMainSession: true,
        }),
      { wrapper },
    );

    await waitFor(() =>
      expect(result.current.selectedSessionId).toBe('session-a'),
    );

    // 主消息仍由 Agent 投影承担：这里不得回退到历史消息加载。
    expect(listSessionMessages).not.toHaveBeenCalled();
    expect(result.current.turns).toEqual([]);
    // 但 canonical 事件流必须订阅：主消息在投影层按会话域过滤，子代理事实
    // 只有这一条通道（诊断 2026-10-06：此处不开流会让运行坞只剩 0 占位）。
    expect(subscribeSessionEvents).toHaveBeenCalledWith(
      'session-a',
      expect.any(Function),
      expect.any(AbortSignal),
      expect.objectContaining({ afterSequence: expect.any(Number) }),
    );
  });

  it.each([0, 1800000])(
    'subscribes and sends from an already applied agent projection cursor %s',
    async (cursor) => {
      (submitConversationTurn as jest.Mock).mockResolvedValueOnce({
        success: true,
        status: 'accepted',
        messageId: 'projected-message',
        conversationId: 'session-a',
        turnIds: ['projected-turn'],
        eventCursor: cursor,
      });
      const { result } = renderHook(
        () =>
          useChatState('?workspaceId=default&agentId=agent-a', {
            agentProjectionOwnsMainSession: true,
            resolveProjectionCursor: (sessionId) =>
              sessionId === 'session-a' ? cursor : null,
          }),
        { wrapper },
      );

      await waitFor(() =>
        expect(result.current.selectedSessionId).toBe('session-a'),
      );
      await act(async () => {
        await result.current.sendMessage('已有投影时仍可发送');
      });

      expect(subscribeSessionEvents).toHaveBeenCalledWith(
        'session-a',
        expect.any(Function),
        expect.any(AbortSignal),
        expect.objectContaining({ afterSequence: cursor }),
      );
      expect(submitConversationTurn).toHaveBeenCalledTimes(1);
      expect(
        (subscribeSessionEvents as jest.Mock).mock.invocationCallOrder[0],
      ).toBeLessThan(
        (submitConversationTurn as jest.Mock).mock.invocationCallOrder[0],
      );
      expect(getConversationBootstrap).not.toHaveBeenCalled();
    },
  );

  it.each([-1, Number.NaN, Number.POSITIVE_INFINITY])(
    'fetches an authoritative bootstrap instead of opening from invalid projection cursor %s',
    async (cursor) => {
      (getConversationBootstrap as jest.Mock).mockResolvedValue({
        turns: [],
        snapshotCursor: 77,
      });
      renderHook(
        () =>
          useChatState('?workspaceId=default&agentId=agent-a', {
            agentProjectionOwnsMainSession: true,
            resolveProjectionCursor: () => cursor,
          }),
        { wrapper },
      );
      await waitFor(() =>
        expect(subscribeSessionEvents).toHaveBeenCalledWith(
          'session-a',
          expect.any(Function),
          expect.any(AbortSignal),
          expect.objectContaining({ afterSequence: 77 }),
        ),
      );
      expect(getConversationBootstrap).toHaveBeenCalled();
    },
  );

  it('keeps the latest agent session when an older history request resolves later', async () => {
    const slowA = deferred<ReturnType<typeof messagePage>>();
    const fastB = deferred<ReturnType<typeof messagePage>>();
    (listSessionMessages as jest.Mock).mockImplementation(
      (sessionId: string) => {
        if (sessionId === 'session-a') return slowA.promise;
        if (sessionId === 'session-b') return fastB.promise;
        return Promise.resolve(messagePage(sessionId));
      },
    );

    const { result } = renderHook(() => useChatState('?workspaceId=default'), {
      wrapper,
    });

    await waitFor(() => expect(result.current.agentId).toBe('agent-a'));

    let selectA!: Promise<number | undefined>;
    await act(async () => {
      selectA = result.current.handleSelectSession('session-a', {
        agentId: 'agent-a',
      });
    });

    let selectB!: Promise<number | undefined>;
    await act(async () => {
      selectB = result.current.handleSelectSession('session-b', {
        agentId: 'agent-b',
      });
    });

    await act(async () => {
      fastB.resolve(messagePage('B'));
      await selectB;
    });

    expect(result.current.selectedSessionId).toBe('session-b');
    expect(
      result.current.turns[result.current.turns.length - 1]?.assistant
        .answerMarkdown,
    ).toBe('B answer');

    await act(async () => {
      slowA.resolve(messagePage('A'));
      await selectA;
    });

    expect(result.current.selectedSessionId).toBe('session-b');
    expect(
      result.current.turns[result.current.turns.length - 1]?.assistant
        .answerMarkdown,
    ).toBe('B answer');
  });

  it('keeps history loading visible while the latest session request is still pending', async () => {
    const slowA = deferred<ReturnType<typeof messagePage>>();
    const slowB = deferred<ReturnType<typeof messagePage>>();
    (listSessionMessages as jest.Mock).mockImplementation(
      (sessionId: string) => {
        if (sessionId === 'session-a') return slowA.promise;
        if (sessionId === 'session-b') return slowB.promise;
        return Promise.resolve(messagePage(sessionId));
      },
    );

    const { result } = renderHook(() => useChatState('?workspaceId=default'), {
      wrapper,
    });
    await waitFor(() => expect(result.current.agentId).toBe('agent-a'));

    let selectA!: Promise<number | undefined>;
    await act(async () => {
      selectA = result.current.handleSelectSession('session-a', {
        agentId: 'agent-a',
      });
    });

    let selectB!: Promise<number | undefined>;
    await act(async () => {
      selectB = result.current.handleSelectSession('session-b', {
        agentId: 'agent-b',
      });
    });

    await act(async () => {
      slowA.resolve(messagePage('A'));
      await selectA;
    });

    expect(result.current.selectedSessionId).toBe('session-b');
    expect(result.current.historyLoading).toBe(true);

    await act(async () => {
      slowB.resolve(messagePage('B'));
      await selectB;
    });

    expect(result.current.historyLoading).toBe(false);
    expect(
      result.current.turns[result.current.turns.length - 1]?.assistant
        .answerMarkdown,
    ).toBe('B answer');
  });

  it('does not abort an in-flight agent request when switching to another session', async () => {
    (listSessionMessages as jest.Mock).mockResolvedValue(messagePage('B'));
    const { result } = renderHook(() => useChatState('?workspaceId=default'), {
      wrapper,
    });

    await waitFor(() => expect(result.current.agentId).toBe('agent-a'));

    const abort = jest.fn();
    result.current.abortRef.current = { abort } as any;

    await act(async () => {
      await result.current.handleSelectSession('session-b', {
        agentId: 'agent-b',
      });
    });

    expect(abort).not.toHaveBeenCalled();
    expect(result.current.selectedSessionId).toBe('session-b');
  });

  it('opens the returned instance before the contact list update is rendered', async () => {
    const { result } = renderHook(() => useChatState('?workspaceId=default'), { wrapper });
    await waitFor(() => expect(result.current.agentId).toBe('agent-a'));
    const created = { ...agents[0], agentId: 'new-instance', sourceTemplateId: 'global:planner' };
    (ensureMainSession as jest.Mock).mockResolvedValueOnce({
      ...sessions[0], sessionId: 'new-main', principalId: created.agentId,
    });
    await act(async () => {
      result.current.addCreatedAgent(created);
      await result.current.ensureAgentMainSession('default', created, { selectSession: false });
    });
    expect(ensureMainSession).toHaveBeenCalledWith(expect.objectContaining({
      workspaceId: 'default', principalId: 'new-instance', agentTemplateId: 'global:planner',
    }));
    expect(result.current.selectedSessionId).toBe('new-main');
  });

  it('can ensure an agent main session without loading legacy messages', async () => {
    (listSessionMessages as jest.Mock).mockResolvedValue(
      messagePage('history'),
    );
    const { result } = renderHook(() => useChatState('?workspaceId=default'), {
      wrapper,
    });

    await waitFor(() => expect(result.current.agentId).toBe('agent-a'));

    (ensureMainSession as jest.Mock).mockResolvedValueOnce(sessions[1]);
    (listSessionMessages as jest.Mock).mockClear();

    let ensuredSessionId: string | undefined;
    await act(async () => {
      ensuredSessionId = await result.current.ensureAgentMainSession(
        'default',
        'agent-b',
        {
          selectSession: false,
        },
      );
    });

    expect(ensuredSessionId).toBe('session-b');
    expect(listSessionMessages).not.toHaveBeenCalled();
    expect(result.current.selectedSessionId).toBe('session-b');
    expect(result.current.mainSessionId).toBe('session-b');
  });

  it('subscribes the canonical channel for a projection-owned main session without loading legacy history', async () => {
    (listSessionMessages as jest.Mock).mockResolvedValue(
      messagePage('history'),
    );
    const { result } = renderHook(() => useChatState('?workspaceId=default'), {
      wrapper,
    });

    await waitFor(() => expect(result.current.agentId).toBe('agent-a'));
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 0));
    });
    (ensureMainSession as jest.Mock).mockResolvedValueOnce(sessions[1]);
    (subscribeSessionEvents as jest.Mock).mockClear();
    (listSessionMessages as jest.Mock).mockClear();

    await act(async () => {
      await result.current.ensureAgentMainSession('default', 'agent-b', {
        selectSession: false,
      });
    });

    await new Promise((resolve) => setTimeout(resolve, 0));

    expect(result.current.selectedSessionId).toBe('session-b');
    // 订阅的是这个投影会话本身的事件流（子代理事实的唯一通道）……
    expect(
      (subscribeSessionEvents as jest.Mock).mock.calls.map((call) => call[0]),
    ).toContain('session-b');
    // ……但主消息绝不再回到历史加载路径。
    expect(listSessionMessages).not.toHaveBeenCalled();
  });

  it('does not pull focus back when a background agent send returns after switching away', async () => {
    (listSessionMessages as jest.Mock).mockResolvedValue(
      messagePage('history'),
    );
    const sendResult = deferred<{
      messageId: string;
      conversationId: string;
      turnIds: string[];
      commandIds: string[];
      acceptedSequence: number;
    }>();
    (submitConversationTurn as jest.Mock).mockReturnValue(sendResult.promise);

    const { result } = renderHook(() => useChatState('?workspaceId=default'), {
      wrapper,
    });
    await waitFor(() => expect(result.current.agentId).toBe('agent-a'));

    await act(async () => {
      await result.current.handleSelectSession('session-a', {
        agentId: 'agent-a',
      });
    });

    let sendPromise!: Promise<void>;
    act(() => {
      sendPromise = result.current.sendMessage('hello from A');
    });

    await act(async () => {
      await result.current.handleSelectSession('session-b', {
        agentId: 'agent-b',
      });
    });
    expect(result.current.selectedSessionId).toBe('session-b');
    expect(result.current.loading).toBe(false);

    await act(async () => {
      sendResult.resolve({
        messageId: 'message-a',
        conversationId: 'session-a',
        turnIds: ['turn-a'],
        commandIds: ['command-a'],
        acceptedSequence: 1,
      });
      await sendPromise;
    });

    expect(result.current.selectedSessionId).toBe('session-b');
    expect(
      result.current.turns[result.current.turns.length - 1]?.assistant
        .answerMarkdown,
    ).toBe('history answer');
  });

  it('replaces the optimistic user message id with the server message id after send returns', async () => {
    (listSessionMessages as jest.Mock).mockResolvedValue(
      messagePage('history'),
    );
    const sendResult = deferred<{
      messageId: string;
      conversationId: string;
      turnIds: string[];
      commandIds: string[];
      acceptedSequence: number;
    }>();
    (submitConversationTurn as jest.Mock).mockReturnValue(sendResult.promise);

    const { result } = renderHook(() => useChatState('?workspaceId=default'), {
      wrapper,
    });
    await waitFor(() => expect(result.current.agentId).toBe('agent-a'));

    await act(async () => {
      await result.current.handleSelectSession('session-a', {
        agentId: 'agent-a',
      });
    });

    let sendPromise!: Promise<void>;
    act(() => {
      sendPromise = result.current.sendMessage('current prompt');
    });

    expect(
      result.current.turns[result.current.turns.length - 1]?.userMessage.id,
    ).not.toBe('message-current');

    await act(async () => {
      sendResult.resolve({
        messageId: 'message-current',
        conversationId: 'session-a',
        turnIds: ['turn-current'],
        commandIds: ['command-current'],
        acceptedSequence: 1,
      });
      await sendPromise;
    });

    const optimisticTurn = result.current.turns.find(
      (turn) => turn.userMessage.text === 'current prompt',
    );
    expect(optimisticTurn?.turnId).toBe('turn-current');
    expect(optimisticTurn?.userMessage.id).toBe('message-current');
    expect(optimisticTurn?.userMessage.status).toBe('success');
  });

  it('projects visual metadata into the optimistic user message before acceptance returns', async () => {
    (listSessionMessages as jest.Mock).mockResolvedValue(
      messagePage('history'),
    );
    const sendResult = deferred<{
      messageId: string;
      conversationId: string;
      turnIds: string[];
      commandIds: string[];
      acceptedSequence: number;
    }>();
    (submitConversationTurn as jest.Mock).mockReturnValue(sendResult.promise);

    const { result } = renderHook(() => useChatState('?workspaceId=default'), {
      wrapper,
    });
    await waitFor(() => expect(result.current.agentId).toBe('agent-a'));

    await act(async () => {
      await result.current.handleSelectSession('session-a', {
        agentId: 'agent-a',
      });
    });

    let sendPromise!: Promise<void>;
    act(() => {
      sendPromise = result.current.sendMessage('请分析这张图片。', {
        metadata: {
          inputMode: 'image',
          visionArtifactId: 'vision-artifact-1',
          mimeType: 'image/png',
        },
      });
    });

    const optimisticTurn = result.current.turns.at(-1);
    expect(optimisticTurn?.userMessage.metadata).toEqual({
      inputMode: 'image',
      visionArtifactId: 'vision-artifact-1',
      mimeType: 'image/png',
    });

    await waitFor(() =>
      expect(submitConversationTurn).toHaveBeenCalledTimes(1),
    );
    expect(
      (submitConversationTurn as jest.Mock).mock.calls[0][2].metadata,
    ).toEqual(optimisticTurn?.userMessage.metadata);

    await act(async () => {
      sendResult.resolve({
        messageId: 'message-vision',
        conversationId: 'session-a',
        turnIds: ['turn-vision'],
        commandIds: ['command-vision'],
        acceptedSequence: 1,
      });
      await sendPromise;
    });
  });

  it('does not prepend pinned message context during normal send', async () => {
    (listSessionMessages as jest.Mock).mockResolvedValue(
      messagePage('history'),
    );
    const sendResult = deferred<{
      messageId: string;
      conversationId: string;
      turnIds: string[];
      commandIds: string[];
      acceptedSequence: number;
    }>();
    (submitConversationTurn as jest.Mock).mockReturnValue(sendResult.promise);
    localStorage.setItem(
      'pudding_pinned_message',
      JSON.stringify({
        messageId: 1633,
        turnId: 'turn-1633',
        preview: '好的，已从日志中获取了 turnId=1627 的原始内容。',
        fullText: '完整消息',
        pinnedAt: 1,
      }),
    );

    const { result } = renderHook(() => useChatState('?workspaceId=default'), {
      wrapper,
    });
    await waitFor(() => expect(result.current.agentId).toBe('agent-a'));

    await act(async () => {
      await result.current.handleSelectSession('session-a', {
        agentId: 'agent-a',
      });
    });

    let sendPromise!: Promise<void>;
    act(() => {
      sendPromise = result.current.sendMessage('目前状态怎么样');
    });

    const optimisticTurn = result.current.turns.at(-1);
    expect(optimisticTurn?.userMessage.text).toBe('目前状态怎么样');

    await waitFor(() =>
      expect(submitConversationTurn).toHaveBeenCalledTimes(1),
    );
    const request = (submitConversationTurn as jest.Mock).mock.calls[0][2];
    expect(request.content[0].text).toBe('目前状态怎么样');

    await act(async () => {
      sendResult.resolve({
        messageId: 'message-current',
        conversationId: 'session-a',
        turnIds: ['turn-current'],
        commandIds: ['command-current'],
        acceptedSequence: 1,
      });
      await sendPromise;
    });
  });

  it('recovers an active agent turn from replay when session history is still empty', async () => {
    (listSessionMessages as jest.Mock).mockImplementation(
      (sessionId: string) => {
        if (sessionId === 'session-a') {
          return Promise.resolve({
            items: [],
            hasMore: false,
            oldestCreatedAt: null,
          });
        }
        return Promise.resolve(messagePage(sessionId));
      },
    );
    globalThis.fetch = jest.fn().mockResolvedValue({
      ok: true,
      json: async () => ({
        events: [
          {
            sequenceNum: 1,
            type: 'metadata',
            payload: {
              messageId: 'message-a',
              sessionId: 'session-a',
              source_id: 'agent-a',
              source_name: 'Agent A',
              fanout_index: '0',
            },
          },
          {
            sequenceNum: 2,
            type: 'message.content.appended',
            occurredAt: '2026-08-21T00:00:01Z',
            payload: {
              messageId: 'message-a',
              delta: 'replayed answer',
            },
          },
          {
            sequenceNum: 3,
            type: 'turn.completed',
            occurredAt: '2026-08-21T00:00:02Z',
            payload: {
              messageId: 'message-a',
              sessionId: 'session-a',
              reply: 'replayed answer',
            },
          },
        ],
        hasMore: false,
        totalEventCount: 3,
      }),
    }) as jest.Mock;

    const { result } = renderHook(() => useChatState('?workspaceId=default'), {
      wrapper,
    });
    await waitFor(() => expect(result.current.agentId).toBe('agent-a'));

    await act(async () => {
      await result.current.handleSelectSession('session-a', {
        agentId: 'agent-a',
      });
    });

    expect(result.current.selectedSessionId).toBe('session-a');
    expect(result.current.turns).toHaveLength(1);
    expect(result.current.turns[0].source?.displayName).toBe('Agent A');
    expect(result.current.turns[0].assistant.answerMarkdown).toBe(
      'replayed answer',
    );
    expect(result.current.loading).toBe(false);
  });

  it('preserves the visible compact result when switching to the new compacted session', async () => {
    (listSessionMessages as jest.Mock).mockResolvedValue(messagePage('A'));
    (compactSession as jest.Mock).mockResolvedValue({
      compaction: {
        sessionId: 'session-a',
        summaryMessageId: 'summary-1',
        mode: 'Manual',
        level: 'Full',
        beforeTokens: 120,
        afterTokens: 40,
        compactedMessageCount: 8,
        summaryPreview: 'summary',
      },
      newSessionId: 'session-compact',
      newSessionTitle: '压缩 - Agent A',
    });

    const { result } = renderHook(() => useChatState('?workspaceId=default'), {
      wrapper,
    });
    await waitFor(() =>
      expect(result.current.selectedSessionId).toBe('session-a'),
    );
    (listSessionMessages as jest.Mock).mockClear();

    await act(async () => {
      await result.current.sendMessage('/compact');
    });

    expect(result.current.selectedSessionId).toBe('session-compact');
    // 压缩结果的承载**载体已迁移**（用户反馈 2026-09-19：压缩卡片显示效果乱）：
    // 文案写在 assistant.timelineItems[].message 里（useCompaction.ts:140-167），而 answerMarkdown
    // 被**有意留空**——“运行中不把「正在压缩上下文…」塞进 answerMarkdown：正文区是给用户看的答案，
    // 压缩进度应由状态行/进度项表达”。
    // 手动 /compact 路径的收敛文案为「上下文压缩完成」（useCompaction.ts:585 updateCompactTurn）；
    // 「已整理 N 条历史消息」属**事件驱动路径**（useCompaction.ts:467）；
    // 「上下文已压缩，覆盖 N 条…」属另一条 recovery 路径（chatStateUtils.ts:389，仍为绿）。
    // 实测取证：该场景 answerMarkdown 为空串（DEBUG_TURNS=["A answer",""]）。
    const compactText = result.current.turns
      .flatMap((turn) => [
        turn.assistant?.answerMarkdown ?? '',
        ...((turn.assistant?.timelineItems ?? []) as Array<{ message?: string }>).map(
          (item) => item?.message ?? '',
        ),
      ])
      .join('\n');
    expect(compactText).toContain('上下文压缩完成');
    expect(listSessionMessages).not.toHaveBeenCalledWith(
      'session-compact',
      undefined,
      expect.any(Number),
    );
  });

  it('routes /yolo to the system command endpoint without creating an Agent turn', async () => {
    (listSessionMessages as jest.Mock).mockResolvedValue(messagePage('A'));

    const { result } = renderHook(() => useChatState('?workspaceId=default'), {
      wrapper,
    });
    await waitFor(() =>
      expect(result.current.selectedSessionId).toBe('session-a'),
    );

    await act(async () => {
      await result.current.sendMessage('/yolo');
    });

    expect(executeConversationSystemCommand).toHaveBeenCalledWith(
      'default',
      'session-a',
      expect.objectContaining({
        agentId: 'agent-a',
        commandText: '/yolo',
      }),
    );
    expect(submitConversationTurn).not.toHaveBeenCalled();

    const commandTurn = result.current.turns.at(-1);
    expect(commandTurn?.source?.sourceType).toBe('system_command');
    expect(commandTurn?.assistant.status).toBe('success');
    expect(commandTurn?.assistant.answerMarkdown).toContain(
      'Runtime mode is now Yolo',
    );
  });

  it('routes /status through the shared system command endpoint without creating an Agent turn', async () => {
    (listSessionMessages as jest.Mock).mockResolvedValue(messagePage('A'));
    (executeConversationSystemCommand as jest.Mock).mockResolvedValueOnce({
      conversationId: 'session-a',
      clientMessageId: 'client-status-message',
      responseMessageId: 'system-status-response',
      command: '/status',
      message:
        '**Pudding status**\n- Context: 968.6k remaining / 1000.0k effective',
      runtimeMode: 'Normal',
    });

    const { result } = renderHook(() => useChatState('?workspaceId=default'), {
      wrapper,
    });
    await waitFor(() =>
      expect(result.current.selectedSessionId).toBe('session-a'),
    );

    await act(async () => {
      await result.current.sendMessage('/status');
    });

    expect(executeConversationSystemCommand).toHaveBeenCalledWith(
      'default',
      'session-a',
      expect.objectContaining({
        agentId: 'agent-a',
        commandText: '/status',
      }),
    );
    expect(submitConversationTurn).not.toHaveBeenCalled();

    const commandTurn = result.current.turns.at(-1);
    expect(commandTurn?.source?.sourceType).toBe('system_command');
    expect(commandTurn?.assistant.status).toBe('success');
    expect(commandTurn?.assistant.answerMarkdown).toContain('968.6k remaining');
  });

  it('does not abort current SSE when deleting a non-current session', async () => {
    const deleteSession = require('@/services/platform/api')
      .deleteSession as jest.Mock;
    deleteSession.mockResolvedValue(undefined);

    const { result } = renderHook(() => useChatState('?workspaceId=default'), {
      wrapper,
    });
    await waitFor(() => expect(result.current.agentId).toBe('agent-a'));

    await act(async () => {
      await result.current.handleSelectSession('session-b', {
        agentId: 'agent-b',
      });
    });
    expect(result.current.selectedSessionId).toBe('session-b');

    const abortSpy = jest.spyOn(AbortController.prototype, 'abort');

    try {
      await act(async () => {
        await result.current.handleDeleteSession('session-a');
      });

      expect(result.current.selectedSessionId).toBe('session-b');
      expect(
        result.current.sessions.some((s) => s.sessionId === 'session-a'),
      ).toBe(false);
      expect(abortSpy).not.toHaveBeenCalled();
    } finally {
      abortSpy.mockRestore();
    }
  });

  it('handleSessionNotFound clears selected, main, and sessions for current stream', async () => {
    const deleteSession = require('@/services/platform/api')
      .deleteSession as jest.Mock;
    deleteSession.mockResolvedValue(undefined);

    const { result } = renderHook(() => useChatState('?workspaceId=default'), {
      wrapper,
    });
    await waitFor(() => expect(result.current.agentId).toBe('agent-a'));

    await act(async () => {
      await result.current.handleSelectSession('session-a', {
        agentId: 'agent-a',
      });
    });
    expect(result.current.selectedSessionId).toBe('session-a');

    await act(async () => {
      await result.current.handleDeleteSession('session-a');
    });

    // handleSessionNotFound 清理 selected + main，suppress 阻止自动重建
    expect(result.current.selectedSessionId).toBeNull();
    expect(result.current.mainSessionId).toBeNull();
    expect(
      result.current.sessions.some((s) => s.sessionId === 'session-a'),
    ).toBe(false);
  });

  it('SSE onError with 410 clears session without reconnect', async () => {
    let capturedOnError:
      | ((error: Error, httpStatus?: number) => void)
      | undefined;

    (subscribeSessionEvents as jest.Mock).mockImplementation(
      (
        _sessionId: string,
        _onEvent: unknown,
        _signal: unknown,
        opts: { onError?: (error: Error, httpStatus?: number) => void },
      ) => {
        capturedOnError = opts.onError;
      },
    );

    const { result } = renderHook(() => useChatState('?workspaceId=default'), {
      wrapper,
    });
    await waitFor(() => expect(result.current.agentId).toBe('agent-a'));

    await act(async () => {
      await result.current.handleSelectSession('session-a', {
        agentId: 'agent-a',
      });
    });
    expect(result.current.selectedSessionId).toBe('session-a');

    // Simulate SSE returning 410 (frozen/archived)
    await act(async () => {
      capturedOnError?.(new Error('SSE 410'), 410);
    });

    // Session should be cleaned up (terminal state)
    expect(result.current.selectedSessionId).toBeNull();
    expect(
      result.current.sessions.some((s) => s.sessionId === 'session-a'),
    ).toBe(false);
  });

  it('does not attach message list scroll listeners from useChatState', async () => {
    const { result } = renderHook(() => useChatState('?workspaceId=default'), {
      wrapper,
    });
    await waitFor(() => expect(result.current.agentId).toBe('agent-a'));

    await act(async () => {
      await result.current.handleSelectSession('session-a', {
        agentId: 'agent-a',
      });
    });

    expect(result.current.loadMoreMessages).toBeDefined();
    expect(typeof result.current.loadMoreMessages).toBe('function');
  });

  it('clears compaction cards when switching to another agent main session under projection ownership (selectSession=false)', async () => {
    let capturedOnEvent: ((ev: any) => void) | undefined;
    (subscribeSessionEvents as jest.Mock).mockImplementation(
      (_sessionId: string, onEvent: (ev: any) => void) => {
        capturedOnEvent = onEvent;
      },
    );
    (ensureMainSession as jest.Mock).mockImplementation(
      (req: { agentId?: string; agentTemplateId?: string }) =>
        Promise.resolve({
          sessionId:
            req.agentId === 'agent-b' || req.agentTemplateId === 'global:b'
              ? 'session-b'
              : 'session-a',
          title:
            req.agentId === 'agent-b' || req.agentTemplateId === 'global:b'
              ? 'DSH 助手'
              : '鲸鲸',
        }),
    );

    const { result } = renderHook(
      () =>
        useChatState('?workspaceId=default', {
          agentProjectionOwnsMainSession: true,
        }),
      { wrapper },
    );
    await waitFor(() => expect(result.current.selectedSessionId).toBe('session-a'));

    // 鲸鲸会话收到 1 条 completed + 2 条 skipped 压缩事件 → 折叠为 1 张 completed 卡
    await act(async () => {
      capturedOnEvent?.({
        type: 'context.compaction.skipped',
        eventId: 'ev-skip-1',
        conversationId: 'session-a',
        sessionId: 'session-a',
        compactionId: 'skip-1',
        reason: 'candidate_owner_disposed',
        occurredAt: '2026-12-18T04:18:52.000Z',
      });
      capturedOnEvent?.({
        type: 'context.compaction.completed',
        eventId: 'ev-done-1',
        conversationId: 'session-a',
        sessionId: 'session-a',
        compactionId: 'done-1',
        outcome: 'Applied',
        occurredAt: '2026-12-18T04:43:06.000Z',
      });
    });
    expect(
      result.current.turns.filter((t) => t.turnId.startsWith('compaction:')),
    ).toHaveLength(1);

    // 切换到另一个智能体（agent-b，Agent-first selectSession=false）：不得泄漏 agent-a 的任何整理卡
    await act(async () => {
      result.current.setAgentId('agent-b');
      await result.current.ensureAgentMainSession('default', 'agent-b', {
        selectSession: false,
      });
    });
    expect(result.current.selectedSessionId).toBe('session-b');
    expect(
      result.current.turns.filter((t) => t.turnId.startsWith('compaction:')),
    ).toHaveLength(0);
  });
});
