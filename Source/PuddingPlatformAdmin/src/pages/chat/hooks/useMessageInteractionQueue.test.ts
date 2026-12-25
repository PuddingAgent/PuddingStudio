import { act, renderHook, waitFor } from '@testing-library/react';
import { useEffect, useRef } from 'react';
import {
  cancelConversationTurn,
  createChatSteeringMessage,
  getAgentMessageQueue,
} from '@/services/platform/api';
import { useMessageInteractionQueue } from './useMessageInteractionQueue';

jest.mock('@/services/platform/api', () => ({
  cancelConversationTurn: jest.fn(),
  createChatSteeringMessage: jest.fn(),
  getAgentMessageQueue: jest.fn(),
}));

jest.mock('@/utils/perfEventRuntime', () => ({
  recordPerfEvent: jest.fn(),
}));

const messageApi = {
  error: jest.fn(),
  info: jest.fn(),
  success: jest.fn(),
};

interface QueueHarnessOptions {
  draftSessionId?: string;
  agentId?: string;
  loading?: boolean;
  projectedActiveTurnId?: string | null;
  busyTurns?: boolean;
  turns?: any[];
  /** 已受理且仍在运行的 canonical Turn（messageId → server turnId），用于停止测试。 */
  activeTurns?: Array<{ messageId: string; turnId: string }>;
  /**
   * 出站文本装饰（技能提示）；不传则行为等同无技能。
   * 这里用内联结构类型而非导入 OutgoingDecoration：umi 的 jest babel 转换会把
   * 跨模块類型引用当成值导入而报“Cannot transform the imported binding”。
   */
  outgoingDecoration?: {
    apply: (text: string) => string;
    canSendEmpty: () => boolean;
    onConsumed: () => void;
  };
  /** 每条发送路径的隐式 metadata（如思考强度）。 */
  sendMetadata?: () => Record<string, string> | undefined;
}

function useQueueHarness(
  workspaceId?: string,
  options: QueueHarnessOptions = {},
) {
  const sessionIdRef = useRef<string | undefined>('session-1');
  const turnsRef = useRef<any[]>(
    options.busyTurns
      ? [
          {
            turnId: 'active-turn-1',
            assistant: { isStreaming: true, status: 'streaming' },
          },
        ]
      : [],
  );
  const projectedTurns = options.turns ?? turnsRef.current;
  const activeMessageIdsRef = useRef(
    new Set<string>((options.activeTurns ?? []).map((t) => t.messageId)),
  );
  const messageIdToTurnIdRef = useRef(
    new Map<string, string>(
      (options.activeTurns ?? []).map((t) => [t.messageId, t.turnId] as const),
    ),
  );
  const handleCompactCommandRef = useRef(jest.fn(async () => {}));
  const handleCompactCommand = handleCompactCommandRef.current;
  const queue = useMessageInteractionQueue({
    identity: {
      workspaceId,
      agentId: workspaceId ? options.agentId || 'agent-1' : undefined,
      draftSessionId: options.draftSessionId,
      selectedSessionId: 'session-1',
      sessionIdRef,
    },
    execution: {
      loading: options.loading ?? false,
      projectedActiveTurnId: options.projectedActiveTurnId,
      turns: projectedTurns,
      turnsRef: turnsRef as never,
      activeMessageIdsRef,
      messageIdToTurnIdRef,
      handleCompactCommand,
    },
    messageApi: messageApi as never,
    outgoingDecoration: options.outgoingDecoration,
    sendMetadata: options.sendMetadata,
  });
  // Mirror useChatState's ordering: the queue hook registers its effects before
  // the outer owner synchronizes the canonical turns ref.
  useEffect(() => {
    turnsRef.current = projectedTurns;
  }, [projectedTurns]);
  return { ...queue, handleCompactCommand, turnsRef };
}

describe('useMessageInteractionQueue', () => {
  it('keeps delayed draft updates scoped to the original workspace, agent and history tab', () => {
    const initialProps = { ws:'w', agentId:'a', draftSessionId:'' };
    const {result,rerender}=renderHook(({ws,...options})=>useQueueHarness(ws,options), {initialProps});
    const original=result.current.setInputValue;
    act(()=>original('主对话'));
    for(const next of [{ws:'other'}, {agentId:'b'}, {draftSessionId:'history'}]){
      rerender({...initialProps,...next});
      expect(result.current.inputValue).toBe('');
    }
    act(()=>original('恢复主对话'));
    expect(result.current.inputValue).toBe('');
    rerender(initialProps);
    expect(result.current.inputValue).toBe('恢复主对话');
  });
  it('restores stop and steering from a snapshot without local message tracking', async () => {
    const { result } = renderHook(() => useQueueHarness('ws-1', {
      projectedActiveTurnId: 'canonical-active',
      turns: [{ turnId: 'compaction:background', assistant: { status: 'executing', isStreaming: true } }],
    }));
    await act(async () => {
      expect(await result.current.requestActiveTurnCancel()).toBe(1);
      expect(await result.current.submitSteeringInteraction('continue here')).toBe(true);
    });
    expect(cancelConversationTurn).toHaveBeenCalledWith('ws-1', 'session-1', 'canonical-active');
    expect(createChatSteeringMessage).toHaveBeenCalledWith('ws-1', 'session-1', 'canonical-active', expect.objectContaining({ messageText: 'continue here' }));
  });

  it('does not revive stale local controls after the canonical run completes', async () => {
    const { result } = renderHook(() => useQueueHarness('ws-1', {
      projectedActiveTurnId: null, busyTurns: true,
      activeTurns: [{ messageId: 'old-message', turnId: 'old-turn' }],
    }));
    await act(async () => {
      expect(await result.current.requestActiveTurnCancel()).toBe(0);
      expect(await result.current.submitSteeringInteraction('hello')).toBe(false);
    });
    expect(cancelConversationTurn).not.toHaveBeenCalled();
    expect(createChatSteeringMessage).not.toHaveBeenCalled();
  });

  it('never steers into an independent compaction card', async () => {
    const { result } = renderHook(() => useQueueHarness('ws-1', {
      turns: [{ turnId: 'compaction:background', assistant: { status: 'executing', isStreaming: true } }],
    }));
    await act(async () => { expect(await result.current.submitSteeringInteraction('hello')).toBe(false); });
    expect(createChatSteeringMessage).not.toHaveBeenCalled();
  });
  beforeEach(() => {
    jest.clearAllMocks();
    (getAgentMessageQueue as jest.Mock).mockResolvedValue({ items: [] });
    (createChatSteeringMessage as jest.Mock).mockResolvedValue({
      steeringId: 'steering-1',
    });
  });

  it('forwards trimmed interaction commands through the bound sender', async () => {
    const sendMessage = jest.fn(async () => {});
    const { result } = renderHook(() => useQueueHarness());

    act(() => result.current.bindSendMessage(sendMessage));
    await act(async () => result.current.submitInteraction('  hello  '));

    expect(sendMessage).toHaveBeenCalledWith('hello', undefined);
  });

  it('projects only active backend deliveries into the composer queue', async () => {
    let resolveSnapshot: (snapshot: unknown) => void = () => {};
    (getAgentMessageQueue as jest.Mock).mockImplementation(
      () =>
        new Promise((resolve) => {
          resolveSnapshot = resolve;
        }),
    );

    const { result } = renderHook(() => useQueueHarness('ws-1'));

    await waitFor(() =>
      expect(getAgentMessageQueue).toHaveBeenCalledWith('ws-1', 'agent-1', {
        limit: 20,
        includeTerminal: false,
      }),
    );
    await act(async () => {
      resolveSnapshot({
        items: [
          {
            deliveryId: 'delivered-1',
            queueKind: 'message_delivery',
            content: '已完成历史',
            createdAt: 1,
            status: 'delivered',
          },
          {
            deliveryId: 'claimed-1',
            queueKind: 'message_delivery',
            content: '已被消费者认领',
            createdAt: 2,
            status: 'delivering',
          },
          {
            deliveryId: 'queued-1',
            queueKind: 'chat_turn',
            messageId: 'user-1',
            workspaceId: 'ws-1',
            content: '等待处理',
            createdAt: 3,
            status: 'queued',
            priority: 0,
            attemptCount: 0,
          },
        ],
      });
    });
    expect(result.current.interactionQueue.map((item) => item.id)).toEqual([
      'queued-1',
    ]);
    expect(result.current.interactionQueue[0].metadata?.queueKind).toBe(
      'chat_turn',
    );
  });

  it('routes the compact command without invoking the message sender', () => {
    const sendMessage = jest.fn(async () => {});
    const { result } = renderHook(() => useQueueHarness());
    act(() => result.current.bindSendMessage(sendMessage));
    act(() => result.current.setInputValue('/compact'));

    const preventDefault = jest.fn();
    act(() =>
      result.current.handleKeyDown({
        key: 'Enter',
        ctrlKey: false,
        metaKey: false,
        shiftKey: false,
        preventDefault,
      } as never),
    );

    expect(preventDefault).toHaveBeenCalled();
    expect(result.current.handleCompactCommand).toHaveBeenCalled();
    expect(sendMessage).not.toHaveBeenCalled();
  });

  it('submits every normal message to the durable Turn API even while busy', async () => {
    const sendMessage = jest.fn(async () => {});
    const { result } = renderHook(() =>
      useQueueHarness('ws-1', { loading: true, busyTurns: true }),
    );
    act(() => result.current.bindSendMessage(sendMessage));
    await act(async () => result.current.submitInteraction('first'));
    await act(async () => result.current.submitInteraction('second'));

    expect(sendMessage).toHaveBeenNthCalledWith(1, 'first', undefined);
    expect(sendMessage).toHaveBeenNthCalledWith(2, 'second', undefined);
    expect(result.current.interactionQueue).toHaveLength(0);
  });

  it('enqueueInteraction returns no browser-owned id and forwards while busy', () => {
    const sendMessage = jest.fn(async () => {});
    const { result } = renderHook(() =>
      useQueueHarness('ws-1', { loading: true, busyTurns: true }),
    );
    act(() => result.current.bindSendMessage(sendMessage));

    let queueItemId: string | null = 'unexpected';
    act(() => {
      queueItemId = result.current.enqueueInteraction('queued-message');
    });

    expect(queueItemId).toBeNull();
    expect(sendMessage).toHaveBeenCalledWith('queued-message', undefined);
  });

  it('allows only one steering admission in flight for the same source item', async () => {
    let resolveAdmission!: (value: { steeringId: string }) => void;
    (createChatSteeringMessage as jest.Mock).mockImplementationOnce(
      () =>
        new Promise<{ steeringId: string }>((resolve) => {
          resolveAdmission = resolve;
        }),
    );
    const { result } = renderHook(() =>
      useQueueHarness('ws-1', { loading: true, busyTurns: true }),
    );

    let firstAdmission!: Promise<boolean>;
    let secondAccepted = true;
    await act(async () => {
      firstAdmission = result.current.submitSteeringInteraction(
        '只注入一次',
        'source-1',
      );
      secondAccepted = await result.current.submitSteeringInteraction(
        '不应重复注入',
        'source-1',
      );
    });
    expect(createChatSteeringMessage).toHaveBeenCalledTimes(1);
    expect(secondAccepted).toBe(false);

    await act(async () => {
      resolveAdmission({ steeringId: 'steering-once' });
      expect(await firstAdmission).toBe(true);
    });
  });

  it('uses Ctrl+Enter as insertion mode while the active turn is running', async () => {
    const { result } = renderHook(() =>
      useQueueHarness('ws-1', { loading: true, busyTurns: true }),
    );
    act(() => result.current.setInputValue('立即改查日志'));
    const preventDefault = jest.fn();

    await act(async () => {
      result.current.handleKeyDown({
        key: 'Enter',
        ctrlKey: true,
        metaKey: false,
        shiftKey: false,
        preventDefault,
      } as never);
      await Promise.resolve();
    });

    expect(preventDefault).toHaveBeenCalled();
    expect(createChatSteeringMessage).toHaveBeenCalledWith(
      'ws-1',
      'session-1',
      'active-turn-1',
      expect.objectContaining({ messageText: '立即改查日志' }),
    );
    expect(
      result.current.interactionQueue.filter(
        (item) => item.source === 'local_pending',
      ),
    ).toHaveLength(0);
  });

  it('restores direct insertion text when the active turn rejects steering', async () => {
    (createChatSteeringMessage as jest.Mock).mockRejectedValueOnce(
      new Error('Steering rejected: turn is succeeded.'),
    );
    const { result } = renderHook(() =>
      useQueueHarness('ws-1', { loading: true, busyTurns: true }),
    );
    act(() => result.current.setInputValue('不要丢失这条插嘴'));

    await act(async () => {
      result.current.handleKeyDown({
        key: 'Enter',
        ctrlKey: true,
        metaKey: false,
        shiftKey: false,
        preventDefault: jest.fn(),
      } as never);
      await Promise.resolve();
    });

    await waitFor(() => {
      expect(result.current.inputValue).toBe('不要丢失这条插嘴');
    });
  });

  it('stopQueue aborts the current request without deleting server-owned queue items', async () => {
    (getAgentMessageQueue as jest.Mock).mockResolvedValue({
      items: [
        {
          deliveryId: 'turn:cmd-1',
          queueKind: 'chat_turn',
          messageId: 'user-1',
          workspaceId: 'ws-1',
          content: '服务端已受理',
          status: 'queued',
          priority: 0,
          attemptCount: 0,
          createdAt: 1,
        },
      ],
    });
    const cancelAll = jest.fn();
    const { result } = renderHook(() =>
      useQueueHarness('ws-1', { loading: true }),
    );
    act(() => result.current.bindCancelAll(cancelAll));
    await waitFor(() => expect(result.current.interactionQueue).toHaveLength(1));

    act(() => result.current.stopQueue());

    expect(cancelAll).toHaveBeenCalledTimes(1);
    expect(result.current.interactionQueue).toEqual([
      expect.objectContaining({ id: 'turn:cmd-1', text: '服务端已受理' }),
    ]);
  });

  it('requestActiveTurnCancel asks the server to cancel each running canonical turn', async () => {
    (cancelConversationTurn as jest.Mock).mockResolvedValue({
      status: 'cancel_requested',
    });
    const { result } = renderHook(() =>
      useQueueHarness('ws-1', {
        loading: true,
        activeTurns: [{ messageId: 'msg-1', turnId: 'turn-9' }],
      }),
    );

    let requested = -1;
    await act(async () => {
      requested = await result.current.requestActiveTurnCancel();
    });

    expect(cancelConversationTurn).toHaveBeenCalledWith(
      'ws-1',
      'session-1',
      'turn-9',
    );
    expect(requested).toBe(1);
    expect(messageApi.success).toHaveBeenCalledWith(
      '停止请求已受理，当前执行将尽快中断',
    );
    expect(messageApi.error).not.toHaveBeenCalled();
  });

  it('requestActiveTurnCancel treats already-finished turns as races and stays silent', async () => {
    (cancelConversationTurn as jest.Mock).mockRejectedValue(
      new Error('Turn is not running'),
    );
    const { result } = renderHook(() =>
      useQueueHarness('ws-1', {
        loading: true,
        activeTurns: [{ messageId: 'msg-1', turnId: 'turn-9' }],
      }),
    );

    let requested = -1;
    await act(async () => {
      requested = await result.current.requestActiveTurnCancel();
    });

    expect(requested).toBe(0);
    expect(messageApi.success).not.toHaveBeenCalled();
    expect(messageApi.error).not.toHaveBeenCalled();
  });

  it('requestActiveTurnCancel is a no-op without running turns', async () => {
    const { result } = renderHook(() => useQueueHarness('ws-1'));

    let requested = -1;
    await act(async () => {
      requested = await result.current.requestActiveTurnCancel();
    });

    expect(requested).toBe(0);
    expect(cancelConversationTurn).not.toHaveBeenCalled();
  });
});

// ── 出站装饰（技能提示）────────────────────────────────────────
// 回归防线：Enter 发送走 handleKeyDown → submitInteraction，**不经过** ChatPage 的
// handleSend。2026-09-23 曾把技能提示只拼在 handleSend 里，导致「点发送按钮带技能、
// 按 Enter 丢技能」。以下用例锁住「装饰在 hook 层对所有路径生效」。
describe('useMessageInteractionQueue · 出站装饰', () => {
  const enterEvent = () => ({
    key: 'Enter',
    ctrlKey: false,
    metaKey: false,
    shiftKey: false,
    preventDefault: jest.fn(),
  });

  it('applies the decoration on the Enter path', async () => {
    const sendMessage = jest.fn(async () => {});
    const onConsumed = jest.fn();
    const { result } = renderHook(() =>
      useQueueHarness(undefined, {
        outgoingDecoration: {
          apply: (text: string) => `${text}\n（本轮请使用技能：ppt-master）`,
          canSendEmpty: () => true,
          onConsumed,
        },
      }),
    );
    act(() => result.current.bindSendMessage(sendMessage));
    act(() => result.current.setInputValue('做个 PPT'));

    await act(async () => {
      result.current.handleKeyDown(enterEvent() as never);
    });

    expect(sendMessage).toHaveBeenCalledWith(
      '做个 PPT\n（本轮请使用技能：ppt-master）',
      undefined,
    );
    expect(onConsumed).toHaveBeenCalled();
  });

  it('applies the decoration on the direct submit path', async () => {
    const sendMessage = jest.fn(async () => {});
    const { result } = renderHook(() =>
      useQueueHarness(undefined, {
        outgoingDecoration: {
          apply: (text: string) => `${text}\n（本轮请使用技能：ppt-master）`,
          canSendEmpty: () => true,
          onConsumed: jest.fn(),
        },
      }),
    );
    act(() => result.current.bindSendMessage(sendMessage));

    await act(async () => result.current.submitInteraction('做个 PPT'));

    expect(sendMessage).toHaveBeenCalledWith(
      '做个 PPT\n（本轮请使用技能：ppt-master）',
      undefined,
    );
  });

  it('sends when raw text is empty but the decoration has content', async () => {
    const sendMessage = jest.fn(async () => {});
    const { result } = renderHook(() =>
      useQueueHarness(undefined, {
        outgoingDecoration: {
          apply: () => '（本轮请使用技能：ppt-master）',
          canSendEmpty: () => true,
          onConsumed: jest.fn(),
        },
      }),
    );
    act(() => result.current.bindSendMessage(sendMessage));

    await act(async () => {
      result.current.handleKeyDown(enterEvent() as never);
    });

    expect(sendMessage).toHaveBeenCalledWith(
      '（本轮请使用技能：ppt-master）',
      undefined,
    );
  });

  it('does not send empty raw text when the decoration has no content', async () => {
    const sendMessage = jest.fn(async () => {});
    const { result } = renderHook(() =>
      useQueueHarness(undefined, {
        outgoingDecoration: {
          apply: (text: string) => text,
          canSendEmpty: () => false,
          onConsumed: jest.fn(),
        },
      }),
    );
    act(() => result.current.bindSendMessage(sendMessage));

    await act(async () => {
      result.current.handleKeyDown(enterEvent() as never);
    });

    expect(sendMessage).not.toHaveBeenCalled();
  });

  it('keeps trim/forward behavior unchanged without a decoration', async () => {
    const sendMessage = jest.fn(async () => {});
    const { result } = renderHook(() => useQueueHarness());
    act(() => result.current.bindSendMessage(sendMessage));

    await act(async () => result.current.submitInteraction('  hello  '));

    expect(sendMessage).toHaveBeenCalledWith('hello', undefined);
  });
});

// ── 隐式 metadata（思考强度）──────────────────────────────────
// 回归防线：2026-10-25 实测「界面选极致、报文却是 high」，根因是 Enter 发送
// 走 handleKeyDown → submitInteraction(trimmed) 不带 options，只有点发送按钮才带。
// 修复把 metadata 注入固定到 submitInteraction（所有路径的唯一汇聚点），以下用例锁住。
describe('useMessageInteractionQueue · 隐式 metadata', () => {
  const enterEvent = () => ({
    key: 'Enter',
    ctrlKey: false,
    metaKey: false,
    shiftKey: false,
    preventDefault: jest.fn(),
  });

  it('carries implicit metadata on the Enter path', async () => {
    const sendMessage = jest.fn(async () => {});
    const { result } = renderHook(() =>
      useQueueHarness(undefined, {
        sendMetadata: () => ({ reasoningEffort: 'max' }),
      }),
    );
    act(() => result.current.bindSendMessage(sendMessage));
    act(() => result.current.setInputValue('走一次极致'));

    await act(async () => {
      result.current.handleKeyDown(enterEvent() as never);
    });

    expect(sendMessage).toHaveBeenCalledWith('走一次极致', {
      metadata: { reasoningEffort: 'max' },
    });
  });

  it('carries implicit metadata on the direct submit path', async () => {
    const sendMessage = jest.fn(async () => {});
    const { result } = renderHook(() =>
      useQueueHarness(undefined, {
        sendMetadata: () => ({ reasoningEffort: 'high' }),
      }),
    );
    act(() => result.current.bindSendMessage(sendMessage));

    await act(async () => result.current.submitInteraction('普通一轮'));

    expect(sendMessage).toHaveBeenCalledWith('普通一轮', {
      metadata: { reasoningEffort: 'high' },
    });
  });

  it('lets explicit metadata override the implicit value', async () => {
    const sendMessage = jest.fn(async () => {});
    const { result } = renderHook(() =>
      useQueueHarness(undefined, {
        sendMetadata: () => ({ reasoningEffort: 'high' }),
      }),
    );
    act(() => result.current.bindSendMessage(sendMessage));

    await act(async () =>
      result.current.submitInteraction('显式优先', {
        metadata: { reasoningEffort: 'max' },
      }),
    );

    expect(sendMessage).toHaveBeenCalledWith('显式优先', {
      metadata: { reasoningEffort: 'max' },
    });
  });

  it('allows image-only submission with empty text through submitInteraction', async () => {
    const sendMessage = jest.fn(async () => {});
    const { result } = renderHook(() =>
      useQueueHarness('ws-1', {
        sendMetadata: () => ({ reasoningEffort: 'high' }),
      }),
    );
    act(() => result.current.bindSendMessage(sendMessage));

    await act(async () =>
      result.current.submitInteraction('', {
        metadata: { inputMode: 'image', imageCount: '1' },
        imageParts: [{ type: 'image', artifactId: 'vision-1', detail: 'original' }],
      }),
    );

    expect(sendMessage).toHaveBeenCalledWith('', {
      metadata: { reasoningEffort: 'high', inputMode: 'image', imageCount: '1' },
      imageParts: [{ type: 'image', artifactId: 'vision-1', detail: 'original' }],
    });
  });
});
