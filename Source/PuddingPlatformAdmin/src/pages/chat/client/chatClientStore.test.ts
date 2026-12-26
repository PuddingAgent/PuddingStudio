import {
  clearPerfEvents,
  getPerfEvents,
  setPerfDiagnosticsEnabled,
} from '@/utils/debug';
import type { AdminChatStreamEvent } from '@/services/platform/api';
import { mergeActiveRunIntoTurns, mergeProjectedMessageIntoTurns } from '../components/MessageList';
import { buildMessageBlocks, type ChatTurn } from '../types';
import { createAgentChatClientStore } from './chatClientStore';
import { createMemoryAgentChatCache } from './localCache';
import type { AgentConversationView } from './types';

describe('agent chat client store', () => {
  it('shows a failed turn with no model text and preserves its diagnostic through message projection', async () => {
    const store = createAgentChatClientStore({
      cache: createMemoryAgentChatCache(),
      api: {
        listStatuses: async () => [],
        getConversation: async () => ({
          workspaceId: 'default', ownerUserId: 'single-user', agentId: 'agent-a',
          mainSessionId: 'session-a', eventCursor: 10, updatedAt: '2026-10-20T00:00:00Z',
          messages: [],
        }),
      },
    });
    await store.selectAgent('default', 'agent-a');
    const diagnostic = { causeTitle: '模型服务连接中断', reportText: 'redacted upload report', retryable: true };
    store.applyLiveEvent('default', 'agent-a', {
      type: 'turn.failed', eventId: 'error-11', sequence: 11, occurredAt: '2026-10-20T00:00:01Z',
      turnId: 'turn-1', runId: 'run-1', messageId: 'assistant-1',
      errorMessage: 'upload failed', diagnostic,
    } as unknown as AdminChatStreamEvent);
    const failed = store.getSnapshot().conversation!.messages[0];
    expect(failed.turnOutcome?.diagnostic).toEqual(diagnostic);
    const turns: ChatTurn[] = [];
    mergeProjectedMessageIntoTurns(turns, failed, 'Pudding');
    expect(buildMessageBlocks(turns).find(block => block.role === 'agent')).toMatchObject({
      status: 'error', executionError: 'upload failed', errorDiagnostic: diagnostic,
    });
  });

  beforeEach(() => {
    clearPerfEvents();
    setPerfDiagnosticsEnabled(true);
  });

  afterEach(() => {
    setPerfDiagnosticsEnabled(false);
  });

  it('keeps a cached conversation visible immediately when switching agents', async () => {
    const cache = createMemoryAgentChatCache();
    await cache.saveConversation({
      workspaceId: 'default',
      ownerUserId: 'single-user',
      agentId: 'agent-b',
      mainSessionId: 'session-b',
      messages: [
        {
          messageId: 'm1',
          role: 'agent',
          sourceId: 'agent-b',
          sourceName: 'Agent B',
          createdAt: '2026-06-07T00:00:00.000Z',
          content: 'cached answer',
          status: 'succeeded',
          processItems: [],
        },
      ],
      eventCursor: 8,
      updatedAt: '2026-06-07T00:00:00.000Z',
    });

    let resolveFresh: (value: AgentConversationView) => void = () => undefined;
    const freshPromise = new Promise<AgentConversationView>((resolve) => {
      resolveFresh = resolve;
    });

    const store = createAgentChatClientStore({
      cache,
      api: {
        listStatuses: async () => [],
        getConversation: async () => freshPromise,
      },
    });

    const refresh = store.selectAgent('default', 'agent-b');
    await Promise.resolve();
    await Promise.resolve();

    expect(store.getSnapshot().conversation?.messages[0]?.content).toBe(
      'cached answer',
    );
    expect(store.getSnapshot().isOpening).toBe(false);
    expect(store.getSnapshot().isRefreshing).toBe(true);

    resolveFresh({
      workspaceId: 'default',
      ownerUserId: 'single-user',
      agentId: 'agent-b',
      mainSessionId: 'session-b',
      messages: [],
      eventCursor: 9,
      updatedAt: '2026-06-07T00:00:01.000Z',
    });
    await refresh;

    expect(store.getSnapshot().isRefreshing).toBe(false);
    expect(store.getSnapshot().conversation?.eventCursor).toBe(9);
  });

  it('uses the configured owner identity for cache reads and writes', async () => {
    const cache = createMemoryAgentChatCache();
    const loadConversation = jest.spyOn(cache, 'loadConversation');
    const saveConversation = jest.spyOn(cache, 'saveConversation');
    const store = createAgentChatClientStore({
      cache,
      ownerUserId: 'admin',
      api: {
        listStatuses: async () => [],
        getConversation: jest.fn(),
        getConversationFromSnapshot: async (_workspaceId, agentId, owner) => ({
          workspaceId: 'default',
          ownerUserId: owner,
          agentId,
          mainSessionId: `session-${agentId}`,
          messages: [],
          eventCursor: 1,
          updatedAt: '2026-06-07T00:00:00.000Z',
        }),
      },
    });

    await store.selectAgent('default', 'agent-a');

    expect(loadConversation).toHaveBeenCalledWith('default', 'agent-a', 'admin');
    expect(saveConversation).toHaveBeenCalledWith(
      expect.objectContaining({ ownerUserId: 'admin' }),
    );
  });

  it('clears opening state before the cache write finishes', async () => {
    let releaseSave: () => void = () => undefined;
    let markSaveStarted: () => void = () => undefined;
    const saveStarted = new Promise<void>((resolve) => {
      markSaveStarted = resolve;
    });
    const cache = createMemoryAgentChatCache();
    const delayedCache = {
      ...cache,
      saveConversation: async (view: Parameters<typeof cache.saveConversation>[0]) => {
        markSaveStarted();
        await new Promise<void>((resolve) => {
          releaseSave = resolve;
        });
        return cache.saveConversation(view);
      },
    };
    const store = createAgentChatClientStore({
      cache: delayedCache,
      ownerUserId: 'admin',
      api: {
        listStatuses: async () => [],
        getConversation: jest.fn(),
        getConversationFromSnapshot: async (_workspaceId, agentId, owner) => ({
          workspaceId: 'default',
          ownerUserId: owner,
          agentId,
          mainSessionId: `session-${agentId}`,
          messages: [],
          eventCursor: 1,
          updatedAt: '2026-06-07T00:00:00.000Z',
        }),
      },
    });

    const selecting = store.selectAgent('default', 'agent-a');
    await saveStarted;

    expect(store.getSnapshot().isOpening).toBe(false);
    expect(store.getSnapshot().conversation?.mainSessionId).toBe(
      'session-agent-a',
    );

    releaseSave();
    await selecting;
  });

  it('marks the selected agent before IndexedDB cache returns', async () => {
    let resolveCached: (value: AgentConversationView | null) => void = () =>
      undefined;
    const cache = createMemoryAgentChatCache();
    const delayedCache = {
      ...cache,
      loadConversation: () =>
        new Promise<AgentConversationView | null>((resolve) => {
          resolveCached = resolve;
        }),
    };
    const store = createAgentChatClientStore({
      cache: delayedCache,
      api: {
        listStatuses: async () => [],
        getConversation: async (_workspaceId, agentId) => ({
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId,
          mainSessionId: `session-${agentId}`,
          messages: [],
          eventCursor: 1,
          updatedAt: '2026-06-07T00:00:00.000Z',
        }),
      },
    });

    const selecting = store.selectAgent('default', 'agent-b');

    expect(store.getSnapshot()).toMatchObject({
      workspaceId: 'default',
      agentId: 'agent-b',
      isOpening: true,
      isRefreshing: true,
    });

    resolveCached(null);
    await selecting;
  });

  it('ignores stale refreshes after switching to another agent', async () => {
    const cache = createMemoryAgentChatCache();
    const store = createAgentChatClientStore({
      cache,
      api: {
        listStatuses: async () => [],
        getConversation: async (_workspaceId, agentId) => ({
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId,
          mainSessionId: `session-${agentId}`,
          messages: [],
          eventCursor: agentId === 'agent-a' ? 1 : 2,
          updatedAt: '2026-06-07T00:00:00.000Z',
        }),
      },
    });

    await Promise.all([
      store.selectAgent('default', 'agent-a'),
      store.selectAgent('default', 'agent-b'),
    ]);

    expect(store.getSnapshot().agentId).toBe('agent-b');
    expect(store.getSnapshot().conversation?.agentId).toBe('agent-b');
  });

  it('refreshes and caches Agent status projections', async () => {
    const cache = createMemoryAgentChatCache();
    const store = createAgentChatClientStore({
      cache,
      api: {
        listStatuses: async () => [
          {
            workspaceId: 'default',
            ownerUserId: 'single-user',
            agentId: 'agent-a',
            mainSessionId: 'session-a',
            status: 'running',
            activeRunId: 'run-a',
            summary: '正在执行',
            unreadCount: 0,
            eventCursor: 3,
            updatedAt: '2026-06-07T00:00:00.000Z',
          },
        ],
        getConversation: async () => {
          throw new Error('not used');
        },
      },
    });

    await store.refreshStatuses('default');

    expect(store.getSnapshot().statuses).toHaveLength(1);
    await expect(cache.loadStatuses('default')).resolves.toMatchObject([
      { agentId: 'agent-a', status: 'running' },
    ]);
  });

  it('syncs Agent statuses in the background without cache-first rollback', async () => {
    const cache = createMemoryAgentChatCache();
    await cache.saveStatuses('default', [
      {
        workspaceId: 'default',
        ownerUserId: 'single-user',
        agentId: 'agent-a',
        mainSessionId: 'session-a',
        status: 'idle',
        summary: '旧状态',
        unreadCount: 0,
        eventCursor: 1,
        updatedAt: '2026-06-07T00:00:00.000Z',
      },
    ]);
    const store = createAgentChatClientStore({
      cache,
      api: {
        listStatuses: async () => [
          {
            workspaceId: 'default',
            ownerUserId: 'single-user',
            agentId: 'agent-a',
            mainSessionId: 'session-a',
            status: 'running',
            summary: '新状态',
            unreadCount: 0,
            eventCursor: 2,
            updatedAt: '2026-06-07T00:00:01.000Z',
          },
        ],
        getConversation: async () => {
          throw new Error('not used');
        },
      },
    });

    await store.syncStatuses('default');

    expect(store.getSnapshot().statuses).toMatchObject([
      { status: 'running', summary: '新状态' },
    ]);
    await expect(cache.loadStatuses('default')).resolves.toMatchObject([
      { status: 'running' },
    ]);
  });

  it('does not rewrite cache or notify subscribers when status polling is unchanged', async () => {
    const status = {
      workspaceId: 'default',
      ownerUserId: 'single-user',
      agentId: 'agent-a',
      mainSessionId: 'session-a',
      status: 'idle' as const,
      summary: 'ready',
      unreadCount: 0,
      eventCursor: 4,
      updatedAt: '2026-06-07T00:00:00.000Z',
    };
    const memoryCache = createMemoryAgentChatCache();
    const saveStatuses = jest.spyOn(memoryCache, 'saveStatuses');
    const store = createAgentChatClientStore({
      cache: memoryCache,
      api: {
        listStatuses: async () => [{ ...status }],
        getConversation: async () => {
          throw new Error('not used');
        },
      },
    });

    await store.refreshStatuses('default');
    const listener = jest.fn();
    const unsubscribe = store.subscribe(listener);

    await store.syncStatuses('default');

    expect(saveStatuses).toHaveBeenCalledTimes(1);
    expect(listener).not.toHaveBeenCalled();
    unsubscribe();
  });

  it('syncs the currently selected Agent conversation in the background', async () => {
    const cache = createMemoryAgentChatCache();
    const store = createAgentChatClientStore({
      cache,
      api: {
        listStatuses: async () => [],
        getConversation: async (_workspaceId, agentId) => ({
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId,
          mainSessionId: `session-${agentId}`,
          messages: [
            {
              messageId: 'agent-1',
              role: 'agent',
              sourceId: agentId,
              sourceName: 'Agent A',
              createdAt: '2026-06-07T00:00:01.000Z',
              content: 'background recovered output',
              status: 'streaming',
              processItems: [],
            },
          ],
          activeRun: null,
          eventCursor: 12,
          updatedAt: '2026-06-07T00:00:01.000Z',
        }),
      },
    });

    await store.selectAgent('default', 'agent-a');
    await store.syncSelectedAgent();

    expect(store.getSnapshot().conversation?.messages[0]?.content).toBe(
      'background recovered output',
    );
    await expect(
      cache.loadConversation('default', 'agent-a'),
    ).resolves.toMatchObject({ eventCursor: 12 });
  });

  it('forces a full catch-up when a terminal cursor snapshot still ends with the user message', async () => {
    const cache = createMemoryAgentChatCache();
    const knownCursors: Array<number | undefined> = [];
    let callCount = 0;
    const store = createAgentChatClientStore({
      cache,
      api: {
        listStatuses: async () => [],
        getConversation: async (_workspaceId, agentId, knownCursor) => {
          knownCursors.push(knownCursor);
          callCount += 1;
          const messages: AgentConversationView['messages'] = [
            {
              messageId: 'user-terminal-race',
              role: 'user',
              sourceId: 'admin',
              sourceName: 'Pudding Admin',
              createdAt: '2026-06-07T00:00:00.000Z',
              content: 'long task',
              status: 'sent',
              processItems: [],
            },
          ];
          if (callCount > 1) {
            messages.push({
              messageId: 'agent-terminal-race',
              runId: 'run-terminal-race',
              role: 'agent',
              sourceId: agentId,
              sourceName: 'Agent A',
              createdAt: '2026-06-07T00:00:01.000Z',
              content: 'terminal answer',
              status: 'succeeded',
              processItems: [],
            });
          }
          return {
            workspaceId: 'default',
            ownerUserId: 'single-user',
            agentId,
            mainSessionId: `session-${agentId}`,
            messages,
            activeRun: null,
            eventCursor: 12,
            updatedAt: '2026-06-07T00:00:01.000Z',
          };
        },
      },
    });

    await store.selectAgent('default', 'agent-a');
    await store.syncSelectedAgent();

    expect(knownCursors).toEqual([undefined, undefined]);
    expect(store.getSnapshot().conversation?.messages.at(-1)).toMatchObject({
      role: 'agent',
      content: 'terminal answer',
    });
  });

  it('ignores stale background sync after switching agents', async () => {
    const cache = createMemoryAgentChatCache();
    let resolveAgentA: (value: AgentConversationView) => void = () => undefined;
    const agentAPromise = new Promise<AgentConversationView>((resolve) => {
      resolveAgentA = resolve;
    });
    let agentACalls = 0;
    const store = createAgentChatClientStore({
      cache,
      api: {
        listStatuses: async () => [],
        getConversation: async (_workspaceId, agentId) => {
          if (agentId === 'agent-a') {
            agentACalls += 1;
            if (agentACalls > 1) return agentAPromise;
          }
          return {
            workspaceId: 'default',
            ownerUserId: 'single-user',
            agentId,
            mainSessionId: `session-${agentId}`,
            messages: [],
            eventCursor: 2,
            updatedAt: '2026-06-07T00:00:00.000Z',
          };
        },
      },
    });

    await store.selectAgent('default', 'agent-a');
    const staleSync = store.syncSelectedAgent();
    await store.selectAgent('default', 'agent-b');
    resolveAgentA({
      workspaceId: 'default',
      ownerUserId: 'single-user',
      agentId: 'agent-a',
      mainSessionId: 'session-agent-a',
      messages: [],
      eventCursor: 99,
      updatedAt: '2026-06-07T00:00:03.000Z',
    });
    await staleSync;

    expect(store.getSnapshot().agentId).toBe('agent-b');
    expect(store.getSnapshot().conversation?.agentId).toBe('agent-b');
  });

  it('records workflow step timings while selecting an agent', async () => {
    const cache = createMemoryAgentChatCache();
    const store = createAgentChatClientStore({
      cache,
      api: {
        listStatuses: async () => [],
        getConversation: async (_workspaceId, agentId) => ({
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId,
          mainSessionId: `session-${agentId}`,
          messages: [
            {
              messageId: 'm1',
              role: 'agent',
              sourceId: agentId,
              sourceName: 'Agent A',
              createdAt: '2026-06-07T00:00:00.000Z',
              content: 'fresh',
              status: 'succeeded',
              processItems: [],
            },
          ],
          eventCursor: 3,
          updatedAt: '2026-06-07T00:00:00.000Z',
        }),
      },
    });

    await store.selectAgent('default', 'agent-a');

    const workflowSteps = getPerfEvents().filter(
      (event) => event.name === 'chat.workflow.step',
    );
    expect(workflowSteps.map((event) => event.payload?.step)).toEqual(
      expect.arrayContaining([
        'select.commit',
        'cache.loadConversation',
        'api.getConversation',
        'cache.saveConversation',
        'select.finish',
      ]),
    );
    expect(
      new Set(workflowSteps.map((event) => event.payload?.traceId)).size,
    ).toBe(1);
    expect(
      workflowSteps.every(
        (event) => typeof event.payload?.durationMs === 'number',
      ),
    ).toBe(true);
  });

  it('adopts a longer body for the same messageId when the message count is unchanged', async () => {
    const cache = createMemoryAgentChatCache();
    const shortBody = 'partial answer';
    const longBody = 'partial answer with the materialized tail';
    let callCount = 0;
    const store = createAgentChatClientStore({
      cache,
      api: {
        listStatuses: async () => [],
        getConversation: async (_workspaceId, agentId) => {
          callCount += 1;
          return {
            workspaceId: 'default',
            ownerUserId: 'single-user',
            agentId,
            mainSessionId: `session-${agentId}`,
            messages: [
              {
                messageId: 'agent-1',
                role: 'agent',
                sourceId: agentId,
                sourceName: 'Agent A',
                createdAt: '2026-06-07T00:00:01.000Z',
                content: callCount === 1 ? shortBody : longBody,
                status: 'succeeded',
                processItems: [],
              },
            ],
            activeRun: null,
            eventCursor: 12,
            updatedAt: '2026-06-07T00:00:01.000Z',
          };
        },
      },
    });

    await store.selectAgent('default', 'agent-a');
    expect(store.getSnapshot().conversation?.messages[0]?.content).toBe(
      shortBody,
    );

    await store.syncSelectedAgent();

    // 旧实现的 isConversationSame 只比 eventCursor / messages.length /
    // activeRun / mainSessionId：全等 ⇒ 判定「没变」跳过提交，同一 messageId 的
    // 正文增长被丢掉（= 用户报告的「晚一条」最小复现）。
    expect(callCount).toBe(2);
    expect(store.getSnapshot().conversation?.messages[0]?.content).toBe(
      longBody,
    );
    await expect(
      cache.loadConversation('default', 'agent-a'),
    ).resolves.toMatchObject({
      messages: [{ messageId: 'agent-1', content: longBody }],
    });
  });

  it('does not short-circuit the poll while the terminal agent row has no materialized body', async () => {
    const cache = createMemoryAgentChatCache();
    const knownCursors: Array<number | undefined> = [];
    let callCount = 0;
    const buildConversation = (agentId: string, materialized: boolean) => ({
      workspaceId: 'default',
      ownerUserId: 'single-user',
      agentId,
      mainSessionId: `session-${agentId}`,
      messages: [
        {
          messageId: 'user-1',
          role: 'user' as const,
          sourceId: 'admin',
          sourceName: 'Pudding Admin',
          createdAt: '2026-06-07T00:00:00.000Z',
          content: 'long task',
          status: 'sent' as const,
          processItems: [],
        },
        {
          messageId: 'agent-1',
          role: 'agent' as const,
          sourceId: agentId,
          sourceName: 'Agent A',
          createdAt: '2026-06-07T00:00:01.000Z',
          content: materialized ? 'terminal answer' : '',
          status: 'succeeded' as const,
          processItems: [],
        },
      ],
      activeRun: null,
      eventCursor: 12,
      updatedAt: '2026-06-07T00:00:01.000Z',
    });
    const store = createAgentChatClientStore({
      cache,
      api: {
        listStatuses: async () => [
          {
            workspaceId: 'default',
            ownerUserId: 'single-user',
            agentId: 'agent-a',
            mainSessionId: 'session-agent-a',
            status: 'idle' as const,
            summary: 'idle',
            unreadCount: 0,
            eventCursor: 12,
            updatedAt: '2026-06-07T00:00:02.000Z',
          },
        ],
        getConversation: async (_workspaceId, agentId, knownCursor) => {
          knownCursors.push(knownCursor);
          callCount += 1;
          return buildConversation(agentId, callCount > 1);
        },
      },
    });

    await store.selectAgent('default', 'agent-a');
    await store.syncStatuses('default');
    expect(callCount).toBe(1);

    await store.syncSelectedAgent();

    // 旧实现：status 与 conversation 的 eventCursor 相同、无 activeRun，
    // 且末条不是 user ⇒ 入口短路、根本不发请求；只有「再发一条」走发送路径
    // 的定时器才把正文捞出来。
    expect(callCount).toBe(2);
    expect(knownCursors[1]).toBeUndefined();
    expect(
      store.getSnapshot().conversation?.messages.at(-1)?.content,
    ).toBe('terminal answer');
  });

  it('deduplicates concurrent open requests for the same agent scope', async () => {
    const cache = createMemoryAgentChatCache();
    let callCount = 0;
    let resolveFresh: (value: AgentConversationView) => void = () => undefined;
    const freshPromise = new Promise<AgentConversationView>((resolve) => {
      resolveFresh = resolve;
    });

    const store = createAgentChatClientStore({
      cache,
      api: {
        listStatuses: async () => [],
        getConversation: async () => {
          callCount += 1;
          return freshPromise;
        },
      },
    });

    const first = store.selectAgent('default', 'agent-a');
    const second = store.selectAgent('default', 'agent-a');
    await new Promise((resolve) => setTimeout(resolve, 0));
    await new Promise((resolve) => setTimeout(resolve, 0));

    expect(callCount).toBe(1);

    resolveFresh({
      workspaceId: 'default',
      ownerUserId: 'single-user',
      agentId: 'agent-a',
      mainSessionId: 'session-agent-a',
      messages: [],
      eventCursor: 3,
      updatedAt: '2026-06-07T00:00:03.000Z',
    });
    await Promise.all([first, second]);

    expect(callCount).toBe(1);
    expect(store.getSnapshot().isOpening).toBe(false);
    expect(store.getSnapshot().isRefreshing).toBe(false);
  });

  it('aborts the previous open request when switching agents', async () => {
    const cache = createMemoryAgentChatCache();
    const signals: AbortSignal[] = [];
    let resolveA: (value: AgentConversationView) => void = () => undefined;
    let resolveB: (value: AgentConversationView) => void = () => undefined;

    const store = createAgentChatClientStore({
      cache,
      api: {
        listStatuses: async () => [],
        getConversation: async (_workspaceId, agentId, _cursor, signal) => {
          if (signal) signals.push(signal);
          if (agentId === 'agent-a') {
            return new Promise<AgentConversationView>((resolve) => {
              resolveA = resolve;
            });
          }
          return new Promise<AgentConversationView>((resolve) => {
            resolveB = resolve;
          });
        },
      },
    });

    const openA = store.selectAgent('default', 'agent-a');
    await new Promise((resolve) => setTimeout(resolve, 0));
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(signals[0]?.aborted).toBe(false);

    const openB = store.selectAgent('default', 'agent-b');
    await new Promise((resolve) => setTimeout(resolve, 0));
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(signals[0]?.aborted).toBe(true);

    const build = (
      agentId: string,
      sessionId: string,
      cursor: number,
    ): AgentConversationView => ({
      workspaceId: 'default',
      ownerUserId: 'single-user',
      agentId,
      mainSessionId: sessionId,
      messages: [],
      eventCursor: cursor,
      updatedAt: '2026-06-07T00:00:00.000Z',
    });
    resolveA(build('agent-a', 'session-a', 1));
    resolveB(build('agent-b', 'session-b', 2));
    await Promise.all([openA, openB]);

    expect(store.getSnapshot().agentId).toBe('agent-b');
    expect(store.getSnapshot().conversation?.mainSessionId).toBe('session-b');
  });

  it('keeps live content received while an older newest-first page is loading', async () => {
    let resolvePage!: (page: any) => void;
    const store = createAgentChatClientStore({
      cache: createMemoryAgentChatCache(),
      api: {
        listStatuses: async () => [], getConversation: jest.fn(),
        getConversationFromSnapshot: async () => ({
          workspaceId: 'default', ownerUserId: 'single-user', agentId: 'agent-a',
          mainSessionId: 'session-a', messages: [], eventCursor: 10,
          updatedAt: new Date(3000).toISOString(), hasMoreHistory: true,
          historyNextBeforeCreatedAt: 3000, historyNextBeforeMessageId: 'boundary',
        }),
        getHistoryPage: () => new Promise((resolve) => { resolvePage = resolve; }),
      },
    });
    await store.selectAgent('default', 'agent-a');
    const pending = store.loadOlder();
    store.applyLiveEvent('default', 'agent-a', {
      type: 'message.content.appended', eventId: 'live', sequence: 11,
      turnId: 'current-turn', runId: 'current-run', delta: '刚收到的回复',
    } as unknown as AdminChatStreamEvent);
    resolvePage({
      items: [2, 1].map((number) => ({ messageId: `old-${number}`, role: 'agent',
        createdAt: number * 1000, preview: '历史', hasMoreContent: false,
        contentLength: 6, hasContentParts: false })), hasMore: false,
      nextBeforeCreatedAt: null, nextBeforeMessageId: null,
    });
    await pending;
    expect(store.getSnapshot().conversation?.messages.map((message) => message.messageId)).toEqual(['old-1', 'old-2']);
    expect(store.getSnapshot().conversation?.eventCursor).toBe(11);
    expect(store.getSnapshot().conversation?.activeRun?.outputSnapshot.markdown).toBe('刚收到的回复');
  });

  it('expands a truncated message on demand through bounded content segments', async () => {
    const cache = createMemoryAgentChatCache();
    let contentCalls = 0;
    const store = createAgentChatClientStore({
      cache,
      api: {
        listStatuses: async () => [],
        getConversation: jest.fn(),
        getConversationFromSnapshot: async (_workspaceId, agentId) => ({
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId,
          mainSessionId: 'session-agent-a',
          messages: [
            {
              messageId: 'msg-long',
              role: 'agent',
              sourceId: 'agent',
              sourceName: 'Agent',
              createdAt: new Date(1_000).toISOString(),
              content:
                'preview\n\n[展开全文](#pudding-expand-msg-long)',
              status: 'succeeded',
              processItems: [],
              hasMoreContent: true,
              contentLength: 100,
            },
          ],
          eventCursor: 10,
          updatedAt: '2026-06-07T00:00:00.000Z',
        }),
        getMessageContent: async () => {
          contentCalls += 1;
          if (contentCalls === 1) {
            return {
              conversationId: 'session-agent-a',
              messageId: 'msg-long',
              offsetBytes: 0,
              nextOffsetBytes: 50,
              totalBytes: 100,
              content: 'a'.repeat(50),
              hasMore: true,
            };
          }
          return {
            conversationId: 'session-agent-a',
            messageId: 'msg-long',
            offsetBytes: 50,
            nextOffsetBytes: null,
            totalBytes: 100,
            content: 'b'.repeat(50),
            hasMore: false,
          };
        },
      },
    });

    await store.selectAgent('default', 'agent-a');
    await store.expandMessage('msg-long');

    expect(contentCalls).toBe(2);
    const message = store.getSnapshot().conversation?.messages[0];
    expect(message?.content).toBe('a'.repeat(50) + 'b'.repeat(50));
    expect(message?.hasMoreContent).toBe(false);

    await store.expandMessage('msg-long');
    expect(contentCalls).toBe(2);
  });

  it('loads older history page and prepends without duplicates', async () => {
    const cache = createMemoryAgentChatCache();
    let historyCalls = 0;
    const store = createAgentChatClientStore({
      cache,
      api: {
        listStatuses: async () => [],
        getConversation: jest.fn(),
        getConversationFromSnapshot: async (_workspaceId, agentId) => ({
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId,
          mainSessionId: 'session-agent-a',
          messages: [
            {
              messageId: 'msg-2',
              role: 'agent',
              sourceId: 'agent',
              sourceName: 'Agent',
              createdAt: new Date(1_100).toISOString(),
              content: 'newer',
              status: 'succeeded',
              processItems: [],
            },
          ],
          eventCursor: 12,
          updatedAt: '2026-06-07T00:00:00.000Z',
          hasMoreHistory: true,
          historyNextBeforeCreatedAt: 1_100,
          historyNextBeforeMessageId: 'msg-2',
        }),
        getHistoryPage: async (
          _conversationId,
          beforeCreatedAt,
          beforeMessageId,
          _limit,
        ) => {
          historyCalls += 1;
          expect(beforeCreatedAt).toBe(1_100);
          expect(beforeMessageId).toBe('msg-2');
          return {
            items: [
              {
                messageId: 'msg-1',
                role: 'user',
                turnId: null,
                createdAt: 1_000,
                preview: 'older',
                hasMoreContent: false,
                contentLength: 5,
                hasContentParts: false,
              },
              {
                messageId: 'msg-2',
                role: 'agent',
                turnId: null,
                createdAt: 1_100,
                preview: 'newer',
                hasMoreContent: false,
                contentLength: 5,
                hasContentParts: false,
              },
            ],
            nextBeforeCreatedAt: null,
            nextBeforeMessageId: null,
            hasMore: false,
          };
        },
      },
    });

    await store.selectAgent('default', 'agent-a');
    expect(store.getSnapshot().hasMoreHistory).toBe(true);

    await store.loadOlder();

    const conversation = store.getSnapshot().conversation;
    expect(conversation?.messages.map((message) => message.messageId)).toEqual([
      'msg-1',
      'msg-2',
    ]);
    expect(store.getSnapshot().hasMoreHistory).toBe(false);
    expect(store.getSnapshot().isLoadingOlder).toBe(false);

    await store.loadOlder();
    expect(historyCalls).toBe(1);
  });

  it('does not repeat an immediate same-agent open after the first one completed', async () => {
    const cache = createMemoryAgentChatCache();
    let callCount = 0;
    const store = createAgentChatClientStore({
      cache,
      api: {
        listStatuses: async () => [],
        getConversation: jest.fn(),
        getConversationFromSnapshot: async (_workspaceId, agentId) => {
          callCount += 1;
          return {
            workspaceId: 'default',
            ownerUserId: 'single-user',
            agentId,
            mainSessionId: 'session-agent-a',
            messages: [],
            eventCursor: 10,
            updatedAt: '2026-06-07T00:00:00.000Z',
          };
        },
      },
    });

    await store.selectAgent('default', 'agent-a');
    await store.selectAgent('default', 'agent-a');

    expect(callCount).toBe(1);
  });

  it('prefers the unified snapshot open path when the port provides it', async () => {
    const cache = createMemoryAgentChatCache();
    const legacy = jest.fn();
    const snapshotOpen = jest.fn(async (_workspaceId, agentId) => ({
      workspaceId: 'default',
      ownerUserId: 'single-user',
      agentId,
      mainSessionId: 'session-snapshot',
      messages: [],
      eventCursor: 12,
      updatedAt: '2026-06-07T00:00:00.000Z',
    }));

    const store = createAgentChatClientStore({
      cache,
      api: {
        listStatuses: async () => [],
        getConversation: legacy,
        getConversationFromSnapshot: snapshotOpen,
      },
    });

    await store.selectAgent('default', 'agent-a');

    expect(snapshotOpen).toHaveBeenCalledTimes(1);
    expect(legacy).not.toHaveBeenCalled();
    expect(store.getSnapshot().conversation?.mainSessionId).toBe(
      'session-snapshot',
    );
  });

  it('retains peer CLI tool failures, durations and exact counts beyond the compact window', async () => {
    const store = createAgentChatClientStore({
      cache: createMemoryAgentChatCache(),
      api: {
        listStatuses: async () => [],
        getConversation: async (workspaceId, agentId) => ({
          workspaceId, agentId, ownerUserId: 'owner', mainSessionId: 'session',
          messages: [], eventCursor: 0, updatedAt: '2026-12-12T00:00:00Z',
        }),
      },
    });
    await store.selectAgent('default', 'agent-a');
    let sequence = 0;
    const apply = (event: Record<string, unknown>) => store.applyLiveEvent(
      'default', 'agent-a', { turnId: 'peer-t', runId: 'r', sequence: ++sequence, ...event } as AdminChatStreamEvent,
    );
    const output = () => store.getSnapshot().conversation?.activeRun?.outputSnapshot;
    apply({type:'turn.started'});
    apply({type:'message.thinking_summary.appended', delta:'正在检查'});
    for (let i = 0; i < 40; i++) {
      const call = {name:'shell', toolCallId:'cmd-' + i};
      apply({...call,type:'tool.call.requested',arguments:'{"command":"dotnet test"}'});
      apply({...call,type:'tool.call.completed',exitCode:i === 39 ? 1 : 0,durationMs:125,output:'done'});
    }
    apply({type:'tool.call.completed',name:'shell',toolCallId:'cmd-39',exitCode:1});
    expect(output()?.processItems.at(-1)).toMatchObject({status:'failed',durationMs:125});
    apply({type:'turn.completed',reply:'ok',messageId:'final'});
    expect(output()?.processSummary).toMatchObject({toolCalls:40, toolResults:40, failedTools:1,totalItems:81});
    expect(store.getSnapshot().conversation?.messages.at(-1)?.processSummary?.toolCalls).toBe(40);
  });

  it('keeps the CLI decision on the issuing run until resolved and preserves streamed text', async () => {
    const store = createAgentChatClientStore({
      cache: createMemoryAgentChatCache(),
      api: {
        listStatuses: async () => [],
        getConversation: async (workspaceId, agentId) => ({
          workspaceId, agentId, ownerUserId: 'owner', mainSessionId: 'session',
          messages: [], eventCursor: 0, updatedAt: '2026-12-12T00:00:00Z',
        }),
      },
    });
    await store.selectAgent('default', 'agent-a');
    const apply = (event: Record<string, unknown>) => store.applyLiveEvent(
      'default', 'agent-a', { turnId: 't', runId: 'r', ...event } as AdminChatStreamEvent,
    );
    const output = () => store.getSnapshot().conversation?.activeRun?.outputSnapshot;
    apply({ type: 'turn.started', sequence: 1 });
    apply({ type: 'message.content.appended', sequence: 2, delta: '开头' });
    apply({ type: 'approval.requested', sequence: 3, approvalId: 'a', source: 'studio-cli',
      toolName: '查看目录', description: '目录确认', taskId: 't1', allowedDecisions: ['allow_once', 'approve_lease', 'deny'] });
    expect(output()?.approvalCard).toMatchObject({ approvalId: 'a', onceOnly: true, leaseAllowed: true, taskId: 't1', description: '目录确认' });
    expect(apply({ type: 'approval.resolved', sequence: 4, approvalId: 'a', runId: 'other' })).toBe(false);
    expect(apply({ type: 'approval.resolved', sequence: 5, approvalId: 'other' })).toBe(false);
    apply({ type: 'approval.resolved', sequence: 6, approvalId: 'a', decision: 'allow_once' });
    expect(output()?.approvalCard).toBeNull();
    apply({ type: 'message.content.appended', sequence: 7, delta: '结尾' });
    expect(output()?.markdown).toEqual('开头结尾');
  });

  it('stitches live main-session events into the active run without duplicate body', async () => {
    const cache = createMemoryAgentChatCache();
    const store = createAgentChatClientStore({
      cache,
      api: {
        listStatuses: async () => [],
        getConversation: async (_workspaceId, agentId) => ({
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId,
          mainSessionId: 'session-agent-a',
          messages: [],
          eventCursor: 10,
          updatedAt: '2026-06-07T00:00:00.000Z',
        }),
      },
    });
    await store.selectAgent('default', 'agent-a');

    const live = (overrides: Record<string, unknown>) =>
      ({
        eventId: `e-${overrides.sequence}`,
        ...overrides,
      }) as unknown as AdminChatStreamEvent;

    expect(
      store.applyLiveEvent(
        'default',
        'agent-a',
        live({ type: 'turn.started', sequence: 11, turnId: 't1', runId: 'r1' }),
      ),
    ).toBe(true);
    store.applyLiveEvent(
      'default',
      'agent-a',
      live({ type: 'message.content.appended', sequence: 12, delta: '你' }),
    );
    store.applyLiveEvent(
      'default',
      'agent-a',
      live({
        type: 'message.thinking_summary.appended',
        sequence: 13,
        delta: '思考',
      }),
    );
    store.applyLiveEvent(
      'default',
      'agent-a',
      live({ type: 'message.content.appended', sequence: 14, delta: '好' }),
    );
    store.applyLiveEvent(
      'default',
      'agent-a',
      live({
        type: 'tool.call.completed',
        sequence: 15,
        toolCallId: 'call-1',
        name: 'read',
        output: 'ok',
        exitCode: 0,
      }),
    );
    store.applyLiveEvent(
      'default',
      'agent-a',
      live({ type: 'turn.completed', sequence: 16 }),
    );

    const conversation = store.getSnapshot().conversation;
    expect(conversation?.activeRun?.outputSnapshot.markdown).toBe('你好');
    expect(conversation?.activeRun?.status).toBe('succeeded');
    expect(conversation?.activeRun?.completedAt).toBeTruthy();
    expect(conversation?.activeRun?.outputSnapshot.processItems).toHaveLength(2);
    expect(conversation?.eventCursor).toBe(16);
    expect(store.getSnapshot().lastLiveEventAt).toBeGreaterThan(0);

    // 同一 eventId 重放不再叠加正文。
    expect(
      store.applyLiveEvent(
        'default',
        'agent-a',
        live({ type: 'message.content.appended', sequence: 12, delta: '你' }),
      ),
    ).toBe(false);
    expect(store.getSnapshot().conversation?.activeRun?.outputSnapshot.markdown).toBe(
      '你好',
    );

    // 旧身份的事件不得污染当前 Store。
    expect(
      store.applyLiveEvent(
        'default',
        'agent-b',
        live({ type: 'message.content.appended', sequence: 17, delta: 'X' }),
      ),
    ).toBe(false);
  });

  it('keeps the completed reply between user messages when the next Turn starts before a snapshot refresh', async () => {
    const store = createAgentChatClientStore({
      cache: createMemoryAgentChatCache(),
      api: {
        listStatuses: async () => [],
        getConversation: async () => ({
          workspaceId: 'default', ownerUserId: 'single-user', agentId: 'agent-a',
          mainSessionId: 'session-a', eventCursor: 10, updatedAt: '2026-10-20T00:00:00Z',
          messages: ['t1', 't2'].map((turnId, index) => ({
            messageId: `user-${turnId}`, turnId, role: 'user' as const,
            sourceId: 'user', sourceName: '我', content: `问题${index + 1}`,
            createdAt: `2026-10-20T00:00:0${index * 3}Z`,
            status: 'succeeded' as const, processItems: [],
          })),
        }),
      },
    });
    await store.selectAgent('default', 'agent-a');
    const apply = (event: Record<string, unknown>) => store.applyLiveEvent(
      'default', 'agent-a', {
        eventId: `event-${event.sequence}`, occurredAt: '2026-10-20T00:00:02Z', ...event,
      } as unknown as AdminChatStreamEvent,
    );
    apply({ type: 'turn.started', turnId: 't1', runId: 'r1', messageId: 'a1', sequence: 11 });
    apply({ type: 'message.content.appended', turnId: 't1', runId: 'r1', messageId: 'a1', sequence: 12, delta: '部分' });
    apply({ type: 'turn.completed', turnId: 't1', runId: 'r1', messageId: 'a1', sequence: 13, reply: '第一轮完整回复' });
    apply({ type: 'turn.started', turnId: 't2', runId: 'r2', messageId: 'a2', sequence: 14 });
    apply({ type: 'message.content.appended', turnId: 't2', runId: 'r2', messageId: 'a2', sequence: 15, delta: '第二轮' });

    const conversation = store.getSnapshot().conversation!;
    expect(conversation.messages.map((item) => item.content)).toEqual([
      '问题1', '第一轮完整回复', '问题2',
    ]);
    expect(conversation.messages[1]).toMatchObject({
      messageId: 'a1', turnId: 't1', runId: 'r1', status: 'succeeded',
      createdAt: '2026-10-20T00:00:02Z',
    });
    expect(conversation.activeRun).toMatchObject({
      runId: 'r2',
      outputSnapshot: { markdown: '第二轮', window: { turnId: 't2' } },
    });
    const turns: ChatTurn[] = [];
    for (const message of conversation.messages) {
      mergeProjectedMessageIntoTurns(turns, message, 'Pudding');
    }
    expect(buildMessageBlocks(
      mergeActiveRunIntoTurns(turns, conversation.activeRun, 'Pudding'),
    ).map((block) => block.content)).toEqual([
      '问题1', '第一轮完整回复', '问题2', '第二轮',
    ]);
    // A delayed terminal event for t1 must not complete t2 or duplicate its reply.
    apply({ type: 'turn.completed', turnId: 't1', runId: 'r1', messageId: 'a1', sequence: 16, reply: '第一轮完整回复' });
    expect(store.getSnapshot().conversation?.activeRun?.status).toBe('running');
    expect(store.getSnapshot().conversation?.messages.filter((item) => item.messageId === 'a1')).toHaveLength(1);
    expect(apply({
      type: 'turn.started', turnId: 't1', runId: 'r1', messageId: 'a1', sequence: 11,
      eventId: 'replayed-start',
    })).toBe(false);
    expect(store.getSnapshot().conversation?.activeRun?.runId).toBe('r2');
  });

  it.each([
    ['fabric-turn-message:input', 'agent_reply'],
    ['cli-dm-request', 'agent_message'],
    ['cli-dm-reply-result', 'agent_reply'],
  ])('hydrates %s once before the live answer even if the cursor advances', async (messageId, messageType) => {
    const incoming = { messageId, turnId: 'new', role: 'agent' as const, sourceKind: 'agent' as const,
      sourceId: 'b', sourceName: '助手', messageType, llmRole: 'user' as const,
      content: '核对完成', createdAt: '2026-12-12T01:02:03Z', status: 'succeeded' as const, processItems: [] };
    let reads = 0;
    const store = createAgentChatClientStore({
      cache: createMemoryAgentChatCache(),
      api: { listStatuses: async () => [], getConversation: async () => ({
        workspaceId: 'w', ownerUserId: 'owner', agentId: 'a', mainSessionId: 's',
        eventCursor: ++reads, updatedAt: incoming.createdAt, messages: reads > 1 ? [incoming] : [],
      }) },
    });
    await store.selectAgent('w', 'a');
    const event = { type: 'turn.accepted' as const, userMessageId: incoming.messageId, turnId: 'new', sequence: 2 };
    store.applyLiveEvent('w', 'a', event);
    store.applyLiveEvent('w', 'a', event);
    store.applyLiveEvent('w', 'a', { type: 'turn.started', turnId: 'new', runId: 'follow', sequence: 3 });
    await new Promise(resolve => setTimeout(resolve, 0));
    expect(reads).toBe(2);
    expect(store.getSnapshot().conversation?.messages).toMatchObject([incoming]);
    expect(store.getSnapshot().conversation?.activeRun?.runId).toBe('follow');
    const conversation = store.getSnapshot().conversation!;
    const turns: ChatTurn[] = [];
    mergeProjectedMessageIntoTurns(turns, conversation.messages[0], '发起方');
    const blocks = buildMessageBlocks(mergeActiveRunIntoTurns(turns, conversation.activeRun, '发起方', '正在核对'), '发起方');
    expect(blocks.filter(block => block.quotedMessage)).toHaveLength(1);
    expect(blocks[0].quotedMessage).toMatchObject({ sourceName: '助手', content: '核对完成', messageType });
    expect(blocks[1].content).toBe('正在核对');
  });

  it('loads CLI replies queued during a refresh without waiting for another event', async () => {
    let release!: (value: AgentConversationView) => void;
    const pending = new Promise<AgentConversationView>(resolve => { release = resolve; });
    const initial: AgentConversationView = {
      workspaceId: 'w', ownerUserId: 'owner', agentId: 'a', mainSessionId: 's',
      eventCursor: 1, updatedAt: '2026-12-26T10:00:00Z', messages: [],
    };
    const replies = ['a', 'b'].map(id => ({
      messageId: 'cli-dm-reply-' + id, role: 'agent' as const, sourceKind: 'agent' as const,
      sourceId: id, sourceName: id, messageType: 'agent_reply', llmRole: 'user', content: '回信' + id,
      createdAt: initial.updatedAt, status: 'succeeded' as const, processItems: [],
    }));
    const read = jest.fn().mockResolvedValueOnce(initial).mockReturnValueOnce(pending)
      .mockResolvedValue({ ...initial, eventCursor: 3, messages: replies });
    const store = createAgentChatClientStore({
      cache: createMemoryAgentChatCache(), api: { listStatuses: async () => [], getConversation: read },
    });
    await store.selectAgent('w', 'a');
    const refreshing = store.syncSelectedAgent(true);
    replies.forEach((reply, i) => store.applyLiveEvent('w', 'a', {
      type: 'turn.accepted', messageId: reply.messageId, turnId: 't' + i, sequence: i + 2,
    }));
    release(initial);
    await refreshing;
    await new Promise(resolve => setTimeout(resolve, 0));
    expect(read).toHaveBeenCalledTimes(3);
    expect(store.getSnapshot().conversation?.messages).toMatchObject(replies);
    store.applyLiveEvent('w', 'a', { type: 'turn.accepted', userMessageId: replies[0].messageId, sequence: 4 });
    store.applyLiveEvent('w', 'a', { type: 'turn.accepted', userMessageId: 'msg-local', sequence: 5 });
    expect(read).toHaveBeenCalledTimes(3);
  });

  it('recovers the CLI reply at start after reconnecting beyond its acceptance event', async () => {
    const incoming = { messageId: 'cli-dm-reply-1', turnId: 't1', role: 'agent' as const,
      sourceKind: 'agent' as const, llmRole: 'user', messageType: 'agent_reply',
      sourceId: 'b', sourceName: '同伴', content: '送验完成', createdAt: '2026-12-26T10:00:00Z',
      status: 'succeeded' as const, processItems: [] };
    let reads = 0;
    const store = createAgentChatClientStore({
      cache: createMemoryAgentChatCache(),
      api: { listStatuses: async () => [], getConversation: async () => ({
        workspaceId: 'w', ownerUserId: 'owner', agentId: 'a', mainSessionId: 's',
        eventCursor: 2, updatedAt: incoming.createdAt, messages: ++reads === 1 ? [] : [incoming],
      }) },
    });
    await store.selectAgent('w', 'a');
    const started = { type: 'turn.started' as const, sequence: 3, turnId: 't1', runId: 'r1',
      messageId: 'output', invocationOrigin: { kind: 'AgentDelegation' } };
    store.applyLiveEvent('w', 'a', started);
    await new Promise(resolve => setTimeout(resolve, 0));
    expect(store.getSnapshot().conversation?.messages).toMatchObject([incoming]);
    store.applyLiveEvent('w', 'a', { ...started, sequence: 4 });
    expect(reads).toBe(2);
  });

  it.each(['fabric-turn-message:', 'cli-dm-', 'cli-dm-reply-'])('updates only the matching %s input on interruption without inventing an empty answer', async prefix => {
    const messages = ['third', 'fourth'].map(turnId => ({
      messageId: prefix + turnId, turnId, role: 'agent' as const, sourceKind: 'agent' as const,
      sourceId: 'b', sourceName: '助手', messageType: 'agent_message' as const, llmRole: 'user' as const,
      content: turnId, createdAt: '2026-12-12T01:02:03Z', status: 'succeeded' as const,
      peerStatus: 'pending', processItems: [],
    }));
    const store = createAgentChatClientStore({
      cache: createMemoryAgentChatCache(),
      api: { listStatuses: async () => [], getConversation: async () => ({
        workspaceId: 'w', ownerUserId: 'owner', agentId: 'a', mainSessionId: 's',
        eventCursor: 1, updatedAt: messages[0].createdAt, messages,
      }) },
    });
    await store.selectAgent('w', 'a');
    const states = () => store.getSnapshot().conversation?.messages.map(item => item.peerStatus);
    store.applyLiveEvent('w', 'a', { type: 'turn.started', sequence: 2, turnId: 'third', runId: 'r3' });
    expect(states()).toEqual(['running', 'pending']);
    store.applyLiveEvent('w', 'a', { type: 'turn.failed', sequence: 3, turnId: 'third', runId: 'r3',
      messageId: 'out3', errorCode: 'cli.interrupted' });
    expect(states()).toEqual(['interrupted', 'pending']);
    store.applyLiveEvent('w', 'a', { type: 'turn.completed', sequence: 4, turnId: 'fourth', runId: 'r4',
      messageId: 'out4', reply: '已核对' });
    expect(states()).toEqual(['interrupted', 'succeeded', undefined]);
    expect(store.getSnapshot().conversation?.messages[2].content).toBe('已核对');
  });

  it('shows a passive peer reply once without starting another turn', async () => {
    const store = createAgentChatClientStore({
      cache: createMemoryAgentChatCache(),
      api: { listStatuses: async () => [], getConversation: async () => ({
        workspaceId: 'w', ownerUserId: 'owner', agentId: 'a', mainSessionId: 's',
        eventCursor: 1, updatedAt: '2026-12-11T00:00:00Z', messages: [],
      }) },
    });
    await store.selectAgent('w', 'a');
    const event = { type: 'message.created' as const, role: 'user', notification: true, messageId: 'cli-dm-reply-notice',
      content: JSON.stringify({ schema: 'pudding-message', from: { kind: 'agent', id: 'b', display_name: 'DSH' },
        context: { text: '已收到🍮' } }) };
    store.applyLiveEvent('w', 'a', { ...event, sequence: 2 });
    store.applyLiveEvent('w', 'a', { ...event, sequence: 3 });
    expect(store.getSnapshot().conversation?.messages).toMatchObject([{ messageId: event.messageId, sourceId: 'b', sourceName: 'DSH' }]);
    expect(store.getSnapshot().conversation?.activeRun).toBeFalsy();
  });

  it('does not roll back a completed reply received while saving a background snapshot', async () => {
    const cache = createMemoryAgentChatCache();
    let releaseSave!: () => void;
    let notifySaving!: () => void;
    const saving = new Promise<void>((resolve) => { notifySaving = resolve; });
    const saved = new Promise<void>((resolve) => { releaseSave = resolve; });
    const view: AgentConversationView = {
      workspaceId: 'default', ownerUserId: 'single-user', agentId: 'agent-a',
      mainSessionId: 'session-a', messages: [], eventCursor: 10,
      updatedAt: '2026-10-20T00:00:00Z',
    };
    const store = createAgentChatClientStore({
      cache,
      api: { listStatuses: async () => [], getConversation: async () => ({ ...view }) },
    });
    await store.selectAgent('default', 'agent-a');
    view.eventCursor = 11;
    jest.spyOn(cache, 'saveConversation').mockImplementation(async () => {
      notifySaving();
      await saved;
    });
    const refresh = store.syncSelectedAgent();
    await saving;
    store.applyLiveEvent('default', 'agent-a', {
      type: 'turn.completed', sequence: 12, eventId: 'done-12',
      turnId: 't1', runId: 'r1', messageId: 'a1', reply: '完整回复',
      occurredAt: '2026-10-20T00:00:02Z',
    } as unknown as AdminChatStreamEvent);
    releaseSave();
    await refresh;
    expect(store.getSnapshot().conversation?.eventCursor).toBe(12);
    expect(store.getSnapshot().conversation?.messages[0]?.content).toBe('完整回复');
  });
});
