import { act, fireEvent, render, screen } from '@testing-library/react';
import * as React from 'react';
import MessageList, { mergeActiveRunIntoTurns, mergeLocalTurnsAwaitingProjection } from './MessageList';
import { buildMessageBlocks } from '../types';

jest.mock('../styles', () => {
  const styles = new Proxy(
    {},
    {
      get: (_target, prop) => String(prop),
    },
  );
  return {
    useChatStyles: () => ({ styles }),
  };
});

jest.mock('./MessageRow', () => ({ block, onContextMenu, executionFlowProjection }: any) => (
  <div
    data-testid="message-row"
    data-role={block.role}
    data-projection={executionFlowProjection ? 'yes' : 'no'}
    onContextMenu={(event) =>
      onContextMenu?.(
        event,
        block.turnId,
        block.role === 'agent' ? 'assistant' : 'user',
        block.content,
      )
    }
  >
    <span>{block.content}</span>
    {block.visionArtifactIds?.length ? (
      <span data-testid="vision-artifact-ids">
        {block.visionArtifactIds.join(',')}
      </span>
    ) : null}
    {block.quotedMessage && (
      <span data-testid="quoted-message">
        {block.quotedMessage.sourceName}: {block.quotedMessage.content}
      </span>
    )}
    <span>
      {(block.processItems ?? []).map((item: any) => item.text).join('\n')}
    </span>
  </div>
));
jest.mock('./ChatEmptyState', () => () => <div data-testid="empty-state" />);

const baseProps = {
  turns: [],
  sessionId: 'session-1',
  agentId: 'agent-1',
  error: null,
  historyLoading: false,
  loadingMore: false,
  hasMoreMessages: false,
  onClearError: jest.fn(),
  onLoadMore: jest.fn(),
  formatTime: () => '刚刚',
  onDeleteTurn: jest.fn(),
  onContextMenu: jest.fn(),
  messageListRef: React.createRef<HTMLDivElement>(),
  listEndRef: React.createRef<HTMLDivElement>(),
};

it('renders the workflow inside the measured rows and keeps later chat below it', () => {
  const turn = (id: string, timestamp: number) => ({
    turnId: id,
    userMessage: { id: id + '-user', text: id, timestamp, status: 'success' as const },
    assistant: { id, status: 'success' as const, isStreaming: false,
      renderMode: 'structured' as const, answerMarkdown: id + ' reply', timelineItems: [] },
  });
  const props = {
    ...baseProps,
    workflows: [{ runId: 'r1', createdAtUtc: new Date(2000).toISOString() }],
    renderWorkflow: (id: string, compact: boolean) => <span>{id + (compact ? ' folded' : ' open')}</span>,
  };
  const first = turn('start', 1000);
  const view = render(<MessageList {...props} turns={[first]} />);
  const row = screen.getByText('r1 open').parentElement!;
  expect(row.dataset.viewportItemId).toBe('workflow:r1');
  expect(row.parentElement).toBe(screen.getByTestId('chat-message-viewport-content'));
  view.rerender(<MessageList {...props} turns={[first, turn('next', 3000)]} />);
  expect(screen.getByText('r1 folded').parentElement).toBe(row);
  expect(row.nextElementSibling?.textContent).toContain('next');
});

it('keeps a heartbeat input separate from its still-running reply', () => {
  const heartbeat = {
    turnId: 'turn-active',
    userMessage: { id: 'heartbeat-input', text: '', timestamp: 1000, status: 'success' as const },
    assistant: { id: 'heartbeat', status: 'success' as const, isStreaming: false,
      renderMode: 'heartbeat' as const, answerMarkdown: 'INTERNAL HEARTBEAT INPUT', timelineItems: [] },
  };
  const run = {
    runId: 'run-active', workspaceId: 'ws', ownerUserId: 'owner', agentId: 'agent', mainSessionId: 'session',
    status: 'running' as const, statusText: '正在执行', summary: '', eventCursor: 10,
    startedAt: new Date(1000).toISOString(), updatedAt: new Date(2000).toISOString(),
    outputSnapshot: { markdown: '', processItems: [], window: {
      turnId: 'turn-active', throughSequence: 10, minSequence: 1, maxSequence: 10, hasMoreBefore: false,
    } },
  };
  const merged = mergeActiveRunIntoTurns([heartbeat], run, 'Pudding');
  expect(merged).toHaveLength(2);
  expect(merged[0]).toBe(heartbeat);
  expect(merged[1].assistant).toMatchObject({ status: 'streaming', isStreaming: true, answerMarkdown: '', renderMode: 'structured' });
  const blocks = buildMessageBlocks(merged, 'Pudding');
  expect(blocks.map(block => block.role)).toEqual(['heartbeat', 'agent']);
  expect(blocks[1].isStreaming).toBe(true);
  expect(blocks[1].content).not.toContain('INTERNAL');
});

it.each(['completed', 'failed', 'unknown'] as const)(
  'preserves an empty-body %s compaction record through snapshot merge and rendering', (state) => {
    const card = {
      turnId: 'compaction:one',
      userMessage: { id: 'compact-input', text: '', timestamp: 3000, status: 'success' as const },
      assistant: { id: 'compact-card', status: 'success' as const, isStreaming: false,
        renderMode: 'structured' as const, answerMarkdown: '', timelineItems: [{
          id: 'compact-item', type: 'subconscious_step' as const, timestamp: 3000, collapsed: false,
          compaction: { id: 'one', state },
        }] },
    };
    const user = { ...card, turnId: 'turn-user', userMessage: { ...card.userMessage, id: 'user', text: 'hello' },
      assistant: { ...card.assistant, id: 'placeholder', timelineItems: [] } };
    const merged = mergeLocalTurnsAwaitingProjection([user], [card]);
    expect(merged).toEqual([user, card]);
    expect(buildMessageBlocks(merged, 'Pudding').map(block => block.id)).toContain('compact-card:assistant:0');
    const laterReply = { ...user, turnId: 'later', userMessage: { ...user.userMessage, id: 'later-user', timestamp: 5000 },
      assistant: { ...user.assistant, id: 'latest-answer', answerMarkdown: 'latest reply' } };
    expect(mergeLocalTurnsAwaitingProjection([user, laterReply], [card]))
      .toEqual([user, card, laterReply]);
  },
);

it('does not render a standalone card for a single skipped compaction record, and collapses 6 skipped + completed into 1 completed card', () => {
  const user = {
    turnId: 'turn-user',
    userMessage: { id: 'user', text: '你好', timestamp: 1000, status: 'success' as const },
    assistant: { id: 'reply', status: 'success' as const, isStreaming: false,
      renderMode: 'structured' as const, answerMarkdown: '你好！', timelineItems: [] },
  };
  const makeCompact = (id: string, state: 'skipped' | 'completed', timestamp: number, reason = 'candidate_owner_disposed') => ({
    turnId: `compaction:${id}`,
    userMessage: { id: `u:${id}`, text: '', timestamp, status: 'success' as const },
    assistant: {
      id: `a:${id}`, status: 'success' as const, isStreaming: false,
      renderMode: 'structured' as const, answerMarkdown: '',
      timelineItems: [{
        id: `item:${id}`, type: 'subconscious_step' as const, timestamp, collapsed: false,
        message: reason,
        compaction: { id: `compaction:${id}`, state, startedAt: timestamp - 5000, endedAt: timestamp },
      }],
    },
  });

  // 一条 skipped 不单独成卡
  const singleSkipped = makeCompact('skip-1', 'skipped', 2000);
  const mergedSingle = mergeLocalTurnsAwaitingProjection([user], [singleSkipped]);
  expect(mergedSingle).toEqual([user]);
  expect(buildMessageBlocks(mergedSingle, 'DSH 助手').filter(b => b.turnId?.startsWith('compaction:'))).toHaveLength(0);

  // 多条 skipped（含重复 id）+ 多条 completed → 去重合并为最多 1 张 completed 卡，skipped 折叠进详情
  const noisy = [
    makeCompact('skip-1', 'skipped', 2000),
    makeCompact('skip-1', 'skipped', 2100),
    makeCompact('skip-2', 'skipped', 2200),
    makeCompact('done-old', 'completed', 2500, '已整理 10 条历史消息'),
    makeCompact('done-new', 'completed', 3000, '已整理 20 条历史消息'),
  ];
  const mergedNoisy = mergeLocalTurnsAwaitingProjection([user], noisy);
  const compactTurns = mergedNoisy.filter(t => t.turnId.startsWith('compaction:'));
  expect(compactTurns).toHaveLength(1);
  expect(compactTurns[0].turnId).toBe('compaction:done-new');
  expect(compactTurns[0].assistant.timelineItems[0].compaction?.skippedRecords).toHaveLength(2);
  expect(buildMessageBlocks(mergedNoisy, 'DSH 助手').filter(b => b.turnId?.startsWith('compaction:'))).toHaveLength(1);
});

it('keeps the live reply after maintenance when its queued input is older', () => {
  const input = {
    turnId: 'turn-active',
    userMessage: { id: 'queued-input', text: 'next task', timestamp: 1000, status: 'success' as const },
    assistant: { id: 'placeholder', isPlaceholder: true, status: 'success' as const, isStreaming: false,
      renderMode: 'structured' as const, answerMarkdown: '', timelineItems: [] },
  };
  const maintenance = { ...input, turnId: 'compaction:later', userMessage: { ...input.userMessage, id: 'maintenance', text: '', timestamp: 2000 } };
  const run = {
    runId: 'active-run', workspaceId: 'ws', ownerUserId: 'owner', agentId: 'agent', mainSessionId: 'session',
    commandClientId: 'queued-input', status: 'running' as const, statusText: '正在执行', summary: '', eventCursor: 10,
    startedAt: new Date(1500).toISOString(), updatedAt: new Date(2500).toISOString(),
    outputSnapshot: { markdown: 'live response', processItems: [], window: {
      turnId: 'turn-active', throughSequence: 10, minSequence: 1, maxSequence: 10, hasMoreBefore: false,
    } },
  };
  const merged = mergeActiveRunIntoTurns([input, maintenance], run, 'Pudding');
  expect(merged.slice(0, 2)).toEqual([input, maintenance]);
  expect(merged[2].assistant).toMatchObject({ answerMarkdown: 'live response', isStreaming: true });
  expect(buildMessageBlocks(merged, 'Pudding').filter(block => block.role === 'agent')).toHaveLength(1);
});

const createTurn = (
  turnId: string,
  timestamp: number,
  userText: string,
  answerText: string,
) => ({
  turnId,
  userMessage: {
    id: `${turnId}:user`,
    text: userText,
    timestamp,
    status: 'success' as const,
  },
  assistant: {
    id: `${turnId}:assistant`,
    status: 'success' as const,
    timelineItems: [],
    answerMarkdown: answerText,
    isStreaming: false,
    renderMode: 'structured' as const,
  },
});

it('sends a growing Turn projection only to its latest message row', () => {
  const earlier = createTurn('turn-1', 1000, '', 'earlier');
  const latest = createTurn('turn-1', 2000, '', 'latest');
  latest.assistant.id = 'latest-message';
  const turns = [earlier, latest];
  const getTurnProjection = () => ({ nodes: [], roots: [], terminal: false } as any);
  const { rerender } = render(<MessageList {...baseProps} turns={turns} getTurnProjection={getTurnProjection} />);
  expect(screen.getAllByTestId('message-row').map((row) => row.getAttribute('data-projection'))).toEqual(['no', 'yes']);
  rerender(<MessageList {...baseProps} turns={turns} getTurnProjection={() => ({ nodes: [], roots: [], terminal: false } as any)} />);
  expect(screen.getAllByTestId('message-row')[0].textContent).toContain('earlier');
  expect(screen.getAllByTestId('message-row').map((row) => row.getAttribute('data-projection'))).toEqual(['no', 'yes']);
});

it('renders a normalized heartbeat and a real expansion link for a plain user message', () => {
  render(<MessageList {...baseProps} conversationView={{
    workspaceId: 'default', ownerUserId: 'single-user', agentId: 'agent-1',
    mainSessionId: 'session-1', activeRun: null, eventCursor: 2, updatedAt: new Date(2000).toISOString(),
    messages: [
      { messageId: 'heartbeat', role: 'system', sourceKind: 'system', sourceId: 'heartbeat',
        sourceName: '系统心跳', messageType: 'heartbeat', llmRole: 'user',
        content: '检查任务', createdAt: new Date(1000).toISOString(), status: 'succeeded', processItems: [] },
      { messageId: 'long-user', role: 'user', sourceKind: 'user', sourceId: 'user', sourceName: '用户',
        content: '这是预览', hasMoreContent: true, contentLength: 10000,
        createdAt: new Date(2000).toISOString(), status: 'succeeded', processItems: [] },
    ],
  }} />);
  expect(screen.getAllByTestId('message-row').map((row) => row.getAttribute('data-role'))).toEqual(['heartbeat', 'user']);
  expect(screen.getByRole('link', { name: '展开全文' }).getAttribute('href')).toBe('#pudding-expand-long-user');
  expect(screen.queryByText(/\[展开全文\]/)).toBeNull();
});

it('renders normalized agent ingress as a quote without requiring its wire envelope', () => {
  render(<MessageList {...baseProps} conversationView={{
    workspaceId: 'default', ownerUserId: 'single-user', agentId: 'agent-1',
    mainSessionId: 'session-1', eventCursor: 1, updatedAt: new Date(1000).toISOString(),
    messages: [{ messageId: 'inbound', role: 'agent', sourceKind: 'agent', sourceId: 'reviewer',
      sourceName: '审阅助手', llmRole: 'user', messageType: 'agent_message', content: '请核对结果',
      createdAt: new Date(1000).toISOString(), status: 'succeeded', processItems: [] }],
  }} />);
  expect(screen.getByTestId('quoted-message').textContent).toContain('审阅助手: 请核对结果');
});

describe('MessageList scroll performance', () => {
  let rafCallbacks: FrameRequestCallback[];
  let originalRaf: typeof window.requestAnimationFrame;
  let originalCancelRaf: typeof window.cancelAnimationFrame;
  let originalResizeObserver: typeof ResizeObserver | undefined;
  let resizeObserverCallbacks: ResizeObserverCallback[];

  beforeEach(() => {
    rafCallbacks = [];
    resizeObserverCallbacks = [];
    originalRaf = window.requestAnimationFrame;
    originalCancelRaf = window.cancelAnimationFrame;
    originalResizeObserver = window.ResizeObserver;
    window.requestAnimationFrame = jest.fn((callback: FrameRequestCallback) => {
      rafCallbacks.push(callback);
      return rafCallbacks.length;
    });
    window.cancelAnimationFrame = jest.fn();
    window.ResizeObserver = jest.fn((callback: ResizeObserverCallback) => {
      resizeObserverCallbacks.push(callback);
      return {
        observe: jest.fn(),
        unobserve: jest.fn(),
        disconnect: jest.fn(),
      };
    }) as any;
  });

  afterEach(() => {
    window.requestAnimationFrame = originalRaf;
    window.cancelAnimationFrame = originalCancelRaf;
    if (originalResizeObserver) {
      window.ResizeObserver = originalResizeObserver;
    } else {
      delete (window as any).ResizeObserver;
    }
  });

  it('coalesces repeated scroll events into a single layout read per frame', () => {
    const props = {
      ...baseProps,
      messageListRef: React.createRef<HTMLDivElement>(),
      listEndRef: React.createRef<HTMLDivElement>(),
    };
    render(<MessageList {...props} />);

    const node = props.messageListRef.current!;
    let scrollHeightReads = 0;
    Object.defineProperty(node, 'scrollHeight', {
      configurable: true,
      get: () => {
        scrollHeightReads++;
        return 2000;
      },
    });
    Object.defineProperty(node, 'clientHeight', {
      configurable: true,
      value: 500,
    });
    Object.defineProperty(node, 'scrollTop', {
      configurable: true,
      writable: true,
      value: 100,
    });

    scrollHeightReads = 0;
    fireEvent.scroll(node);
    fireEvent.scroll(node);
    fireEvent.scroll(node);

    expect(scrollHeightReads).toBe(0);
    expect(rafCallbacks).toHaveLength(1);

    act(() => {
      rafCallbacks.shift()?.(performance.now());
    });

    expect(scrollHeightReads).toBe(1);
  });

  it('restores follow mode when the user scrolls back to the bottom', () => {
    const originalScrollIntoView = HTMLElement.prototype.scrollIntoView;
    HTMLElement.prototype.scrollIntoView = jest.fn();
    const props = {
      ...baseProps,
      sessionId: 'session-scroll-follow-recovery',
      messageListRef: React.createRef<HTMLDivElement>(),
      listEndRef: React.createRef<HTMLDivElement>(),
      turns: [
        createTurn('older-turn', 1_000, 'older user', 'older answer'),
        createTurn('latest-turn', 2_000, 'latest user', 'latest answer'),
      ],
    };
    try {
      render(<MessageList {...props} />);

      const node = props.messageListRef.current!;
      Object.defineProperty(node, 'scrollHeight', {
        configurable: true,
        get: () => 2_000,
      });
      Object.defineProperty(node, 'clientHeight', {
        configurable: true,
        value: 500,
      });
      Object.defineProperty(node, 'scrollTop', {
        configurable: true,
        writable: true,
        value: 0,
      });
      act(() => {
        while (rafCallbacks.length) rafCallbacks.shift()?.(performance.now());
      });

      node.scrollTop = 900;
      fireEvent.scroll(node);
      act(() => {
        while (rafCallbacks.length) rafCallbacks.shift()?.(performance.now());
      });
      expect(
        screen.getByRole('button', { name: '回到底部' }),
      ).toBeTruthy();

      node.scrollTop = 1_500;
      fireEvent.scroll(node);
      act(() => {
        while (rafCallbacks.length) rafCallbacks.shift()?.(performance.now());
      });

      expect(
        screen.queryByRole('button', { name: '回到底部' }),
      ).toBeNull();
    } finally {
      HTMLElement.prototype.scrollIntoView = originalScrollIntoView;
    }
  });

  it('keeps the viewport anchored when older history is prepended', () => {
    let scrollHeight = 2_000;
    const originalScrollHeight = Object.getOwnPropertyDescriptor(
      HTMLElement.prototype,
      'scrollHeight',
    );
    const originalClientHeight = Object.getOwnPropertyDescriptor(
      HTMLElement.prototype,
      'clientHeight',
    );
    Object.defineProperty(HTMLElement.prototype, 'scrollHeight', {
      configurable: true,
      get() {
        return this.getAttribute?.('data-testid') === 'chat-message-list'
          ? scrollHeight
          : 0;
      },
    });
    Object.defineProperty(HTMLElement.prototype, 'clientHeight', {
      configurable: true,
      get() {
        return this.getAttribute?.('data-testid') === 'chat-message-list'
          ? 500
          : 0;
      },
    });
    const props = {
      ...baseProps,
      messageListRef: React.createRef<HTMLDivElement>(),
      listEndRef: React.createRef<HTMLDivElement>(),
      turns: [
        createTurn('middle-turn', 2_000, 'middle user', 'middle answer'),
        createTurn('latest-turn', 3_000, 'latest user', 'latest answer'),
      ],
    };
    try {
      const { rerender } = render(<MessageList {...props} />);
      const node = props.messageListRef.current!;
      Object.defineProperty(node, 'scrollTop', {
        configurable: true,
        writable: true,
        value: 0,
      });
      act(() => {
        while (rafCallbacks.length) rafCallbacks.shift()?.(performance.now());
      });
      node.scrollTop = 100;
      fireEvent.scroll(node);
      act(() => {
        while (rafCallbacks.length) rafCallbacks.shift()?.(performance.now());
      });
      const scrollIntoView = jest.fn();
      if (props.listEndRef.current) {
        props.listEndRef.current.scrollIntoView = scrollIntoView;
      }

      scrollHeight = 2_600;
      rerender(
        <MessageList
          {...props}
          turns={[
            createTurn('older-turn', 1_000, 'older user', 'older answer'),
            ...props.turns,
          ]}
        />,
      );

      expect(node.scrollTop).toBe(700);
      expect(scrollIntoView).not.toHaveBeenCalled();
    } finally {
      if (originalScrollHeight) {
        Object.defineProperty(
          HTMLElement.prototype,
          'scrollHeight',
          originalScrollHeight,
        );
      } else {
        delete (HTMLElement.prototype as any).scrollHeight;
      }
      if (originalClientHeight) {
        Object.defineProperty(
          HTMLElement.prototype,
          'clientHeight',
          originalClientHeight,
        );
      } else {
        delete (HTMLElement.prototype as any).clientHeight;
      }
    }
  });

  it('starts from the latest message on first open', () => {
    const originalScrollIntoView = HTMLElement.prototype.scrollIntoView;
    const scrollIntoView = jest.fn();
    HTMLElement.prototype.scrollIntoView = scrollIntoView;
    const originalScrollHeight = Object.getOwnPropertyDescriptor(
      HTMLElement.prototype,
      'scrollHeight',
    );
    Object.defineProperty(HTMLElement.prototype, 'scrollHeight', {
      configurable: true,
      get() {
        return this.getAttribute?.('data-testid') === 'chat-message-list'
          ? 1_800
          : 0;
      },
    });
    const originalClientHeight = Object.getOwnPropertyDescriptor(
      HTMLElement.prototype,
      'clientHeight',
    );
    Object.defineProperty(HTMLElement.prototype, 'clientHeight', {
      configurable: true,
      get() {
        return this.getAttribute?.('data-testid') === 'chat-message-list'
          ? 500
          : 0;
      },
    });
    const ref = React.createRef<HTMLDivElement>();
    try {
      render(
        <MessageList
          {...baseProps}
          sessionId="session-first-open-without-saved-position"
          messageListRef={ref}
          listEndRef={React.createRef<HTMLDivElement>()}
          turns={[
            createTurn('older-turn', 1_000, 'older user', 'older answer'),
            createTurn('latest-turn', 2_000, 'latest user', 'latest answer'),
          ]}
        />,
      );

      expect(ref.current?.scrollTop).toBe(1_300);
      expect(scrollIntoView).not.toHaveBeenCalled();
    } finally {
      HTMLElement.prototype.scrollIntoView = originalScrollIntoView;
      if (originalScrollHeight) {
        Object.defineProperty(
          HTMLElement.prototype,
          'scrollHeight',
          originalScrollHeight,
        );
      } else {
        delete (HTMLElement.prototype as any).scrollHeight;
      }
      if (originalClientHeight) {
        Object.defineProperty(
          HTMLElement.prototype,
          'clientHeight',
          originalClientHeight,
        );
      } else {
        delete (HTMLElement.prototype as any).clientHeight;
      }
    }
  });

  it('settles at the latest message after first-open content measurement expands', () => {
    let scrollHeight = 1_000;
    const originalScrollIntoView = HTMLElement.prototype.scrollIntoView;
    delete (HTMLElement.prototype as any).scrollIntoView;
    const originalScrollHeight = Object.getOwnPropertyDescriptor(
      HTMLElement.prototype,
      'scrollHeight',
    );
    const originalClientHeight = Object.getOwnPropertyDescriptor(
      HTMLElement.prototype,
      'clientHeight',
    );
    Object.defineProperty(HTMLElement.prototype, 'scrollHeight', {
      configurable: true,
      get() {
        return this.getAttribute?.('data-testid') === 'chat-message-list'
          ? scrollHeight
          : 0;
      },
    });
    Object.defineProperty(HTMLElement.prototype, 'clientHeight', {
      configurable: true,
      get() {
        return this.getAttribute?.('data-testid') === 'chat-message-list'
          ? 500
          : 0;
      },
    });
    const ref = React.createRef<HTMLDivElement>();
    try {
      const { rerender } = render(
        <MessageList
          {...baseProps}
          sessionId="session-first-open-expands-after-measure"
          historyLoading
          messageListRef={ref}
          listEndRef={React.createRef<HTMLDivElement>()}
          turns={[
            createTurn('older-turn', 1_000, 'older user', 'older answer'),
            createTurn('latest-turn', 2_000, 'latest user', 'latest answer'),
          ]}
        />,
      );

      act(() => {
        while (rafCallbacks.length) rafCallbacks.shift()?.(performance.now());
      });
      expect(ref.current?.scrollTop).toBe(0);

      rerender(
        <MessageList
          {...baseProps}
          sessionId="session-first-open-expands-after-measure"
          historyLoading={false}
          messageListRef={ref}
          listEndRef={React.createRef<HTMLDivElement>()}
          turns={[
            createTurn('older-turn', 1_000, 'older user', 'older answer'),
            createTurn('latest-turn', 2_000, 'latest user', 'latest answer'),
          ]}
        />,
      );
      act(() => {
        while (rafCallbacks.length) rafCallbacks.shift()?.(performance.now());
      });
      expect(ref.current?.scrollTop).toBe(500);

      // Programmatic scroll events from scrollTop/virtualizer corrections must
      // not be mistaken for a user leaving the latest-message position.
      fireEvent.scroll(ref.current!);
      act(() => {
        while (rafCallbacks.length) rafCallbacks.shift()?.(performance.now());
      });

      scrollHeight = 2_000;
      act(() => {
        for (const callback of resizeObserverCallbacks) {
          callback([], {} as ResizeObserver);
        }
        while (rafCallbacks.length) rafCallbacks.shift()?.(performance.now());
      });

      expect(ref.current?.scrollTop).toBe(1_500);

      // Explicit user input releases initial settlement, so later layout
      // changes no longer steal the reader's chosen position.
      fireEvent.wheel(ref.current!);
      scrollHeight = 2_500;
      act(() => {
        for (const callback of resizeObserverCallbacks) {
          callback([], {} as ResizeObserver);
        }
        while (rafCallbacks.length) rafCallbacks.shift()?.(performance.now());
      });
      expect(ref.current?.scrollTop).toBe(1_500);
    } finally {
      HTMLElement.prototype.scrollIntoView = originalScrollIntoView;
      if (originalScrollHeight) {
        Object.defineProperty(
          HTMLElement.prototype,
          'scrollHeight',
          originalScrollHeight,
        );
      } else {
        delete (HTMLElement.prototype as any).scrollHeight;
      }
      if (originalClientHeight) {
        Object.defineProperty(
          HTMLElement.prototype,
          'clientHeight',
          originalClientHeight,
        );
      } else {
        delete (HTMLElement.prototype as any).clientHeight;
      }
    }
  });

  it('does not force follow mode when the user submits a new local turn from a saved history position', () => {
    let scrollHeight = 2_000;
    const originalScrollIntoView = HTMLElement.prototype.scrollIntoView;
    const scrollIntoView = jest.fn();
    HTMLElement.prototype.scrollIntoView = scrollIntoView;
    const originalScrollHeight = Object.getOwnPropertyDescriptor(
      HTMLElement.prototype,
      'scrollHeight',
    );
    const originalClientHeight = Object.getOwnPropertyDescriptor(
      HTMLElement.prototype,
      'clientHeight',
    );
    Object.defineProperty(HTMLElement.prototype, 'scrollHeight', {
      configurable: true,
      get() {
        return this.getAttribute?.('data-testid') === 'chat-message-list'
          ? scrollHeight
          : 0;
      },
    });
    Object.defineProperty(HTMLElement.prototype, 'clientHeight', {
      configurable: true,
      get() {
        return this.getAttribute?.('data-testid') === 'chat-message-list'
          ? 500
          : 0;
      },
    });
    const sessionId = 'session-local-submit-forces-follow';
    sessionStorage.setItem(`pudding-chat-scroll:agent-1::${sessionId}`, '240');
    const ref = React.createRef<HTMLDivElement>();
    const pendingTurn = {
      ...createTurn('pending-turn', 2_000, 'new user', ''),
      userMessage: {
        id: 'pending-turn:user',
        text: 'new user',
        timestamp: 2_000,
        status: 'sending' as const,
      },
      assistant: {
        ...createTurn('pending-turn', 2_000, 'new user', '').assistant,
        status: 'thinking' as const,
        isStreaming: true,
      },
    };
    try {
      const { rerender } = render(
        <MessageList
          {...baseProps}
          sessionId={sessionId}
          messageListRef={ref}
          listEndRef={React.createRef<HTMLDivElement>()}
          turns={[
            createTurn('older-turn', 1_000, 'older user', 'older answer'),
          ]}
        />,
      );

      expect(ref.current?.scrollTop).not.toBe(240);
      scrollIntoView.mockClear();
      scrollHeight = 2_400;
      rerender(
        <MessageList
          {...baseProps}
          sessionId={sessionId}
          messageListRef={ref}
          listEndRef={React.createRef<HTMLDivElement>()}
          turns={[
            createTurn('older-turn', 1_000, 'older user', 'older answer'),
            pendingTurn,
          ]}
        />,
      );

      expect(scrollIntoView).not.toHaveBeenCalled();
    } finally {
      HTMLElement.prototype.scrollIntoView = originalScrollIntoView;
      sessionStorage.removeItem(`pudding-chat-scroll:agent-1::${sessionId}`);
      if (originalScrollHeight) {
        Object.defineProperty(
          HTMLElement.prototype,
          'scrollHeight',
          originalScrollHeight,
        );
      } else {
        delete (HTMLElement.prototype as any).scrollHeight;
      }
      if (originalClientHeight) {
        Object.defineProperty(
          HTMLElement.prototype,
          'clientHeight',
          originalClientHeight,
        );
      } else {
        delete (HTMLElement.prototype as any).clientHeight;
      }
    }
  });

  it('does not restore a session scroll position persisted in sessionStorage', () => {
    const originalScrollIntoView = HTMLElement.prototype.scrollIntoView;
    HTMLElement.prototype.scrollIntoView = jest.fn();
    const sessionId = 'session-restores-persisted-scroll';
    sessionStorage.setItem(`pudding-chat-scroll:agent-1::${sessionId}`, '640');
    const props = {
      ...baseProps,
      sessionId,
      messageListRef: React.createRef<HTMLDivElement>(),
      listEndRef: React.createRef<HTMLDivElement>(),
      turns: [
        createTurn('older-turn', 1_000, 'older user', 'older answer'),
        createTurn('latest-turn', 2_000, 'latest user', 'latest answer'),
      ],
    };
    try {
      render(<MessageList {...props} />);
      expect(props.messageListRef.current?.scrollTop).not.toBe(640);
      expect(HTMLElement.prototype.scrollIntoView).not.toHaveBeenCalled();
    } finally {
      sessionStorage.removeItem(`pudding-chat-scroll:agent-1::${sessionId}`);
      HTMLElement.prototype.scrollIntoView = originalScrollIntoView;
    }
  });

  it('does not auto-scroll when a run is already streaming', () => {
    const originalScrollIntoView = HTMLElement.prototype.scrollIntoView;
    const scrollIntoView = jest.fn();
    HTMLElement.prototype.scrollIntoView = scrollIntoView;
    const sessionId = 'session-active-run-ignores-old-scroll';
    const props = {
      ...baseProps,
      sessionId,
      messageListRef: React.createRef<HTMLDivElement>(),
      listEndRef: React.createRef<HTMLDivElement>(),
      conversationView: {
        workspaceId: 'default',
        ownerUserId: 'single-user',
        agentId: 'agent-1',
        mainSessionId: sessionId,
        messages: [],
        activeRun: {
          runId: 'run-streaming',
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId: 'agent-1',
          mainSessionId: sessionId,
          status: 'running' as const,
          statusText: '正在输出',
          summary: '',
          eventCursor: 1,
          outputSnapshot: {
            markdown: 'streaming answer',
            processItems: [],
          },
          startedAt: '2026-06-07T00:00:00.000Z',
          updatedAt: '2026-06-07T00:00:00.000Z',
        },
        eventCursor: 1,
        updatedAt: '2026-06-07T00:00:00.000Z',
      },
    };
    try {
      render(<MessageList {...props} />);

      expect(scrollIntoView).not.toHaveBeenCalled();
    } finally {
      HTMLElement.prototype.scrollIntoView = originalScrollIntoView;
    }
  });

  it('can toggle bottom anchor mode for streaming output', () => {
    const props = {
      ...baseProps,
      sessionId: 'session-anchor-streaming',
      messageListRef: React.createRef<HTMLDivElement>(),
      listEndRef: React.createRef<HTMLDivElement>(),
      conversationView: {
        workspaceId: 'default',
        ownerUserId: 'single-user',
        agentId: 'agent-1',
        mainSessionId: 'session-anchor-streaming',
        messages: [],
        activeRun: {
          runId: 'run-streaming',
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId: 'agent-1',
          mainSessionId: 'session-anchor-streaming',
          status: 'running' as const,
          statusText: '正在输出',
          summary: '',
          eventCursor: 1,
          outputSnapshot: {
            markdown: 'streaming answer',
            processItems: [],
          },
          startedAt: '2026-06-07T00:00:00.000Z',
          updatedAt: '2026-06-07T00:00:00.000Z',
        },
        eventCursor: 1,
        updatedAt: '2026-06-07T00:00:00.000Z',
      },
    };
    let scrollHeight = 1_200;
    const { rerender } = render(<MessageList {...props} />);
    const node = props.messageListRef.current!;
    Object.defineProperty(node, 'scrollHeight', {
      configurable: true,
      get: () => scrollHeight,
    });
    Object.defineProperty(node, 'clientHeight', {
      configurable: true,
      value: 400,
    });
    Object.defineProperty(node, 'scrollTop', {
      configurable: true,
      writable: true,
      value: 0,
    });

    fireEvent.click(screen.getByRole('button', { name: '开启贴底跟随' }));
    expect(node.scrollTop).toBe(800);

    scrollHeight = 1_600;
    rerender(
      <MessageList
        {...props}
        conversationView={{
          ...props.conversationView,
          activeRun: {
            ...props.conversationView.activeRun,
            outputSnapshot: {
              markdown: 'streaming answer grows',
              processItems: [],
            },
          },
        }}
      />,
    );
    act(() => {
      while (rafCallbacks.length) rafCallbacks.shift()?.(performance.now());
    });
    expect(node.scrollTop).toBe(1_200);

    fireEvent.click(screen.getByRole('button', { name: '取消贴底跟随' }));
    expect(
      screen.getByRole('button', { name: '开启贴底跟随' }),
    ).toBeTruthy();

    scrollHeight = 2_000;
    rerender(
      <MessageList
        {...props}
        conversationView={{
          ...props.conversationView,
          activeRun: {
            ...props.conversationView.activeRun,
            outputSnapshot: {
              markdown: 'streaming answer grows again',
              processItems: [],
            },
          },
        }}
      />,
    );
    act(() => {
      while (rafCallbacks.length) rafCallbacks.shift()?.(performance.now());
    });
    // Cancelling pinned mode returns to ordinary auto-follow while the reader
    // is still at the bottom; a later real upward scroll can turn auto off.
    expect(node.scrollTop).toBe(1_600);
  });

  it('anchors bottom controls to the message area shell (always above composer)', () => {
    render(
      <MessageList
        {...baseProps}
        sessionId="session-fixed-bottom-controls"
        messageListRef={React.createRef<HTMLDivElement>()}
        listEndRef={React.createRef<HTMLDivElement>()}
        turns={[
          createTurn('older-turn', 1_000, 'older user', 'older answer'),
          createTurn('latest-turn', 2_000, 'latest user', 'latest answer'),
        ]}
      />,
    );

    screen.getByRole('button', { name: '开启贴底跟随' });
    const controls = screen.getByTestId('chat-bottom-scroll-controls');

    // 行为链对齐：控制簇不再使用视口 fixed 内联样式（写死偏移会随 composer
    // 高度错位）；由 messageViewportControls 类锚定 messageListShell 右下角。
    expect(controls.style.position).toBe('');
    expect(controls.className).toBeTruthy();
  });

  it('keeps bottom anchor mode on for newly appended local turns', () => {
    const ref = React.createRef<HTMLDivElement>();
    const props = {
      ...baseProps,
      sessionId: 'session-anchor-appended-turn',
      messageListRef: ref,
      listEndRef: React.createRef<HTMLDivElement>(),
      turns: [createTurn('older-turn', 1_000, 'older user', 'older answer')],
    };
    const pendingTurn = {
      ...createTurn('pending-turn', 2_000, 'new user', ''),
      userMessage: {
        id: 'pending-turn:user',
        text: 'new user',
        timestamp: 2_000,
        status: 'sending' as const,
      },
      assistant: {
        ...createTurn('pending-turn', 2_000, 'new user', '').assistant,
        status: 'thinking' as const,
        isStreaming: true,
      },
    };
    let scrollHeight = 1_000;
    const { rerender } = render(<MessageList {...props} />);
    const node = ref.current!;
    Object.defineProperty(node, 'scrollHeight', {
      configurable: true,
      get: () => scrollHeight,
    });
    Object.defineProperty(node, 'clientHeight', {
      configurable: true,
      value: 400,
    });
    Object.defineProperty(node, 'scrollTop', {
      configurable: true,
      writable: true,
      value: 0,
    });

    fireEvent.click(screen.getByRole('button', { name: '开启贴底跟随' }));
    expect(node.scrollTop).toBe(600);

    scrollHeight = 1_400;
    rerender(
      <MessageList {...props} turns={[...props.turns, pendingTurn]} />,
    );
    act(() => {
      while (rafCallbacks.length) rafCallbacks.shift()?.(performance.now());
    });

    expect(node.scrollTop).toBe(1_000);
  });

  it('settles bottom anchor across delayed layout growth', () => {
    let scrollHeight = 1_000;
    const originalScrollIntoView = HTMLElement.prototype.scrollIntoView;
    const originalScrollHeight = Object.getOwnPropertyDescriptor(
      HTMLElement.prototype,
      'scrollHeight',
    );
    const originalClientHeight = Object.getOwnPropertyDescriptor(
      HTMLElement.prototype,
      'clientHeight',
    );
    delete (HTMLElement.prototype as any).scrollIntoView;
    Object.defineProperty(HTMLElement.prototype, 'scrollHeight', {
      configurable: true,
      get() {
        return this.getAttribute?.('data-testid') === 'chat-message-list'
          ? scrollHeight
          : 0;
      },
    });
    Object.defineProperty(HTMLElement.prototype, 'clientHeight', {
      configurable: true,
      get() {
        return this.getAttribute?.('data-testid') === 'chat-message-list'
          ? 500
          : 0;
      },
    });
    const ref = React.createRef<HTMLDivElement>();
    const props = {
      ...baseProps,
      sessionId: 'session-anchor-delayed-layout',
      messageListRef: ref,
      listEndRef: React.createRef<HTMLDivElement>(),
      conversationView: {
        workspaceId: 'default',
        ownerUserId: 'single-user',
        agentId: 'agent-1',
        mainSessionId: 'session-anchor-delayed-layout',
        messages: [],
        activeRun: {
          runId: 'run-streaming',
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId: 'agent-1',
          mainSessionId: 'session-anchor-delayed-layout',
          status: 'running' as const,
          statusText: '正在输出',
          summary: '',
          eventCursor: 1,
          outputSnapshot: {
            markdown: 'streaming answer',
            processItems: [],
          },
          startedAt: '2026-06-07T00:00:00.000Z',
          updatedAt: '2026-06-07T00:00:00.000Z',
        },
        eventCursor: 1,
        updatedAt: '2026-06-07T00:00:00.000Z',
      },
    };
    try {
      const { rerender } = render(<MessageList {...props} />);
      fireEvent.click(screen.getByRole('button', { name: '开启贴底跟随' }));

      expect(ref.current?.scrollTop).toBe(500);

      rerender(
        <MessageList
          {...props}
          conversationView={{
            ...props.conversationView,
            activeRun: {
              ...props.conversationView.activeRun,
              outputSnapshot: {
                markdown: 'streaming answer with a later expanding block',
                processItems: [],
              },
            },
          }}
        />,
      );
      act(() => {
        rafCallbacks.shift()?.(performance.now());
        rafCallbacks.shift()?.(performance.now());
      });
      expect(ref.current?.scrollTop).toBe(500);
      scrollHeight = 1_800;
      act(() => {
        resizeObserverCallbacks.forEach((callback) => {
          callback(
            [] as unknown as ResizeObserverEntry[],
            {} as ResizeObserver,
          );
        });
        while (rafCallbacks.length) rafCallbacks.shift()?.(performance.now());
      });

      expect(ref.current?.scrollTop).toBe(1_300);
    } finally {
      HTMLElement.prototype.scrollIntoView = originalScrollIntoView;
      if (originalScrollHeight) {
        Object.defineProperty(
          HTMLElement.prototype,
          'scrollHeight',
          originalScrollHeight,
        );
      } else {
        delete (HTMLElement.prototype as any).scrollHeight;
      }
      if (originalClientHeight) {
        Object.defineProperty(
          HTMLElement.prototype,
          'clientHeight',
          originalClientHeight,
        );
      } else {
        delete (HTMLElement.prototype as any).clientHeight;
      }
    }
  });

  it('does not auto-scroll when opening a populated session with a zero persisted position', () => {
    const originalScrollIntoView = HTMLElement.prototype.scrollIntoView;
    const scrollIntoView = jest.fn();
    HTMLElement.prototype.scrollIntoView = scrollIntoView;
    const sessionId = 'session-ignores-stale-zero-scroll';
    sessionStorage.setItem(`pudding-chat-scroll:agent-1::${sessionId}`, '0');
    const props = {
      ...baseProps,
      sessionId,
      messageListRef: React.createRef<HTMLDivElement>(),
      listEndRef: React.createRef<HTMLDivElement>(),
      turns: [
        createTurn('older-turn', 1_000, 'older user', 'older answer'),
        createTurn('latest-turn', 2_000, 'latest user', 'latest answer'),
      ],
    };
    try {
      render(<MessageList {...props} />);

      expect(scrollIntoView).not.toHaveBeenCalled();
    } finally {
      sessionStorage.removeItem(`pudding-chat-scroll:agent-1::${sessionId}`);
      HTMLElement.prototype.scrollIntoView = originalScrollIntoView;
    }
  });

  it('does not restore the recorded session scroll position when returning to a session', () => {
    const originalScrollIntoView = HTMLElement.prototype.scrollIntoView;
    HTMLElement.prototype.scrollIntoView = jest.fn();
    const props = {
      ...baseProps,
      sessionId: 'session-a',
      messageListRef: React.createRef<HTMLDivElement>(),
      listEndRef: React.createRef<HTMLDivElement>(),
      turns: [
        createTurn('older-turn', 1_000, 'older user', 'older answer'),
        createTurn('latest-turn', 2_000, 'latest user', 'latest answer'),
      ],
    };
    try {
      const { rerender } = render(<MessageList {...props} />);
      const node = props.messageListRef.current!;
      Object.defineProperty(node, 'scrollHeight', {
        configurable: true,
        get: () => 2_000,
      });
      Object.defineProperty(node, 'clientHeight', {
        configurable: true,
        value: 500,
      });
      Object.defineProperty(node, 'scrollTop', {
        configurable: true,
        writable: true,
        value: 320,
      });

      fireEvent.scroll(node);

      rerender(
        <MessageList
          {...props}
          sessionId="session-b"
          turns={[
            createTurn('session-b-turn', 3_000, 'other user', 'other answer'),
          ]}
        />,
      );
      node.scrollTop = 0;

      rerender(<MessageList {...props} />);

      expect(node.scrollTop).not.toBe(320);
    } finally {
      HTMLElement.prototype.scrollIntoView = originalScrollIntoView;
    }
  });

  it('renders active run output through the normal message stream with process items', () => {
    render(
      <MessageList
        {...baseProps}
        conversationView={{
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId: 'agent-a',
          mainSessionId: 'session-a',
          messages: [],
          activeRun: {
            runId: 'run-a',
            workspaceId: 'default',
            ownerUserId: 'single-user',
            agentId: 'agent-a',
            mainSessionId: 'session-a',
            status: 'running',
            statusText: '正在输出',
            summary: '',
            eventCursor: 1,
            outputSnapshot: {
              markdown: 'active output',
              processItems: [
                {
                  id: 'thinking-1',
                  kind: 'thinking',
                  status: 'running',
                  text: 'active thinking process',
                  timestamp: '2026-06-07T00:00:00.000Z',
                  sequence: 1,
                },
              ],
            },
            startedAt: '2026-06-07T00:00:00.000Z',
            updatedAt: '2026-06-07T00:00:00.000Z',
          },
          eventCursor: 1,
          updatedAt: '2026-06-07T00:00:00.000Z',
        }}
      />,
    );

    expect(screen.getByText('active output')).toBeTruthy();
    expect(screen.getByText('active thinking process')).toBeTruthy();
    expect(screen.getAllByTestId('message-row').length).toBeGreaterThan(0);
    expect(screen.queryByLabelText('当前输出')).toBeNull();
    expect(screen.queryByTestId('empty-state')).toBeNull();
  });

  it('keeps legacy sub-agent process items out of the main message stream', () => {
    render(
      <MessageList
        {...baseProps}
        conversationView={{
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId: 'agent-a',
          mainSessionId: 'session-a',
          messages: [],
          activeRun: {
            runId: 'run-a',
            workspaceId: 'default',
            ownerUserId: 'single-user',
            agentId: 'agent-a',
            mainSessionId: 'session-a',
            status: 'running',
            statusText: '正在输出',
            summary: '',
            eventCursor: 2,
            outputSnapshot: {
              markdown: 'active output',
              processItems: [
                {
                  id: 'legacy-subagent',
                  kind: 'subagent.spawned',
                  status: 'running',
                  text: 'stale sub-agent card',
                  timestamp: '2026-06-07T00:00:00.000Z',
                  sequence: 1,
                },
                {
                  id: 'thinking-1',
                  kind: 'thinking',
                  status: 'running',
                  text: 'main agent thinking',
                  timestamp: '2026-06-07T00:00:01.000Z',
                  sequence: 2,
                },
              ],
            },
            startedAt: '2026-06-07T00:00:00.000Z',
            updatedAt: '2026-06-07T00:00:01.000Z',
          },
          eventCursor: 2,
          updatedAt: '2026-06-07T00:00:01.000Z',
        }}
      />,
    );

    expect(screen.getByText('active output')).toBeTruthy();
    expect(screen.getByText('main agent thinking')).toBeTruthy();
    expect(screen.queryByText('stale sub-agent card')).toBeNull();
  });

  it('keeps active run markdown visible when an intermediate stream snapshot is shorter', () => {
    const activeRun = {
      runId: 'run-a',
      workspaceId: 'default',
      ownerUserId: 'single-user',
      agentId: 'agent-a',
      mainSessionId: 'session-a',
      status: 'running' as const,
      statusText: '正在输出',
      summary: '',
      eventCursor: 1,
      outputSnapshot: {
        markdown: '第一段已经输出',
        processItems: [],
      },
      startedAt: '2026-06-07T00:00:00.000Z',
      updatedAt: '2026-06-07T00:00:00.000Z',
    };
    const conversationView = {
      workspaceId: 'default',
      ownerUserId: 'single-user',
      agentId: 'agent-a',
      mainSessionId: 'session-a',
      messages: [],
      activeRun,
      eventCursor: 1,
      updatedAt: '2026-06-07T00:00:00.000Z',
    };
    const { rerender } = render(
      <MessageList {...baseProps} conversationView={conversationView} />,
    );

    expect(screen.getByText('第一段已经输出')).toBeTruthy();

    rerender(
      <MessageList
        {...baseProps}
        conversationView={{
          ...conversationView,
          activeRun: {
            ...activeRun,
            eventCursor: 2,
            outputSnapshot: {
              markdown: '',
              processItems: [],
            },
          },
          eventCursor: 2,
        }}
      />,
    );

    expect(screen.getByText('第一段已经输出')).toBeTruthy();

    rerender(
      <MessageList
        {...baseProps}
        conversationView={{
          ...conversationView,
          activeRun: {
            ...activeRun,
            eventCursor: 3,
            outputSnapshot: {
              markdown: '第一段已经输出，第二段继续输出',
              processItems: [],
            },
          },
          eventCursor: 3,
        }}
      />,
    );

    expect(screen.getByText('第一段已经输出，第二段继续输出')).toBeTruthy();
  });

  it('renders projected conversation history when legacy turns are empty', () => {
    render(
      <MessageList
        {...baseProps}
        turns={[]}
        conversationView={{
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId: 'agent-a',
          mainSessionId: 'session-a',
          messages: [
            {
              messageId: 'user-1',
              runId: 'run-1',
              role: 'user',
              sourceId: 'admin',
              sourceName: 'Pudding Admin',
              createdAt: '2026-06-07T00:00:00.000Z',
              content: 'persisted user prompt',
              status: 'sent',
              processItems: [],
            },
            {
              messageId: 'agent-1',
              runId: 'run-1',
              role: 'agent',
              sourceId: 'agent-a',
              sourceName: 'Agent A',
              createdAt: '2026-06-07T00:00:01.000Z',
              content: 'persisted agent answer',
              status: 'succeeded',
              processItems: [],
            },
          ],
          activeRun: null,
          eventCursor: 2,
          updatedAt: '2026-06-07T00:00:02.000Z',
        }}
      />,
    );

    expect(screen.getByText('persisted user prompt')).toBeTruthy();
    expect(screen.getByText('persisted agent answer')).toBeTruthy();
    expect(screen.queryByTestId('empty-state')).toBeNull();
  });

  it('keeps paged local history that is older than the bounded projection window', () => {
    render(
      <MessageList
        {...baseProps}
        turns={[
          createTurn('older-local', 1_000, 'older local prompt', 'older local answer'),
          createTurn('projected-turn', 2_000, 'projected prompt', 'fresh projected answer'),
        ]}
        conversationView={{
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId: 'agent-a',
          mainSessionId: 'session-a',
          messages: [
            {
              messageId: 'projected-user',
              turnId: 'projected-turn',
              role: 'user',
              sourceId: 'admin',
              sourceName: 'Pudding Admin',
              createdAt: '1970-01-01T00:00:02.000Z',
              content: 'projected prompt',
              status: 'sent',
              processItems: [],
            },
            {
              messageId: 'projected-agent',
              turnId: 'projected-turn',
              role: 'agent',
              sourceId: 'agent-a',
              sourceName: 'Agent A',
              createdAt: '1970-01-01T00:00:02.001Z',
              content: 'fresh projected answer',
              status: 'succeeded',
              processItems: [],
            },
          ],
          activeRun: null,
          eventCursor: 2,
          updatedAt: '1970-01-01T00:00:02.001Z',
        }}
      />,
    );

    expect(screen.getByText('older local prompt')).toBeTruthy();
    expect(screen.getByText('older local answer')).toBeTruthy();
    expect(screen.getByText('projected prompt')).toBeTruthy();
    expect(screen.getByText('fresh projected answer')).toBeTruthy();
  });

  it('replaces the local running shell when the canonical turn reply is projected', () => {
    render(
      <MessageList
        {...baseProps}
        turns={[
          {
            turnId: 'turn-current',
            userMessage: {
              id: 'user-current',
              text: 'current prompt',
              timestamp: 2_000,
              status: 'success',
            },
            assistant: {
              id: 'local-assistant',
              status: 'executing',
              timelineItems: [
                {
                  id: 'stale-subagent',
                  type: 'subagent_completed',
                  status: 'error',
                  text: 'stale running shell',
                  timestamp: 2_001,
                  collapsed: false,
                },
              ],
              answerMarkdown: '',
              isStreaming: true,
              renderMode: 'structured',
            },
          },
        ]}
        conversationView={{
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId: 'agent-a',
          mainSessionId: 'session-a',
          messages: [
            {
              messageId: 'user-current',
              turnId: 'turn-current',
              role: 'user',
              sourceId: 'admin',
              sourceName: 'Pudding Admin',
              createdAt: '1970-01-01T00:00:02.000Z',
              content: 'current prompt',
              status: 'sent',
              processItems: [],
            },
            {
              messageId: 'agent-current',
              turnId: 'turn-current',
              runId: 'run-current',
              role: 'agent',
              sourceId: 'agent-a',
              sourceName: 'Agent A',
              createdAt: '1970-01-01T00:00:02.001Z',
              content: 'FINAL_REPLY',
              status: 'succeeded',
              processItems: [],
            },
          ],
          activeRun: null,
          eventCursor: 2,
          updatedAt: '1970-01-01T00:00:02.001Z',
        }}
      />,
    );

    const rows = screen.getAllByTestId('message-row');
    expect(rows).toHaveLength(2);
    expect(rows.map((row) => row.getAttribute('data-role'))).toEqual([
      'user',
      'agent',
    ]);
    expect(screen.getByText('FINAL_REPLY')).toBeTruthy();
    expect(screen.queryByText('stale running shell')).toBeNull();
  });

  it('preserves multi-image metadata from the canonical conversation projection', () => {
    render(
      <MessageList
        {...baseProps}
        turns={[]}
        conversationView={{
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId: 'agent-a',
          mainSessionId: 'session-a',
          messages: [
            {
              messageId: 'user-image',
              turnId: 'turn-image',
              role: 'user',
              sourceId: 'admin',
              sourceName: 'Pudding Admin',
              createdAt: '2026-07-23T00:00:00.000Z',
              content: 'describe both images',
              metadata: {
                inputMode: 'image',
                visionArtifactId: 'vision-a',
                visionArtifactIds: 'vision-a,vision-b',
              },
              status: 'sent',
              processItems: [],
            },
          ],
          activeRun: null,
          eventCursor: 1,
          updatedAt: '2026-07-23T00:00:00.000Z',
        }}
      />,
    );

    expect(screen.getByTestId('vision-artifact-ids').textContent).toBe(
      'vision-a,vision-b',
    );
  });

  it('keeps an incoming message separate from the local agent reply on the same run', () => {
    render(
      <MessageList
        {...baseProps}
        turns={[]}
        conversationView={{
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId: 'agent-b',
          mainSessionId: 'session-b',
          messages: [
            {
              messageId: 'inbound-1',
              runId: 'run-1',
              role: 'agent',
              sourceKind: 'agent',
              sourceId: 'agent-a',
              sourceName: 'Agent A',
              messageType: 'agent_message',
              llmRole: 'user',
              createdAt: '2026-06-07T00:00:00.000Z',
              content: `<pudding-message version="1">
                <message-type>agent_message</message-type>
                <from kind="agent" id="agent-a" display-name="Agent A" />
                <context content-type="text/markdown"><![CDATA[请确认跨 Agent 消息。]]></context>
              </pudding-message>`,
              status: 'sent',
              processItems: [],
            },
            {
              messageId: 'agent-1',
              runId: 'run-1',
              role: 'agent',
              sourceId: 'agent-b',
              sourceName: 'Agent B',
              createdAt: '2026-06-07T00:00:01.000Z',
              content: '已收到 Agent A 的消息。',
              status: 'succeeded',
              processItems: [],
            },
          ],
          activeRun: null,
          eventCursor: 2,
          updatedAt: '2026-06-07T00:00:02.000Z',
        }}
      />,
    );

    const rows = screen.getAllByTestId('message-row');
    expect(rows).toHaveLength(2);
    expect(rows.map(row => row.getAttribute('data-role'))).toEqual(['agent', 'agent']);
    expect(rows[0].textContent).toContain('Agent A: 请确认跨 Agent 消息。');
    expect(rows[1].textContent).toBe('已收到 Agent A 的消息。');
    expect(screen.getByTestId('quoted-message').textContent).toContain(
      'Agent A: 请确认跨 Agent 消息。',
    );
    expect(screen.queryByText(/<pudding-message/)).toBeNull();
  });

  it('passes projected message content to the context menu callback', () => {
    const onContextMenu = jest.fn();
    render(
      <MessageList
        {...baseProps}
        turns={[]}
        onContextMenu={onContextMenu}
        conversationView={{
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId: 'agent-a',
          mainSessionId: 'session-a',
          messages: [
            {
              messageId: 'user-1',
              runId: 'run-1',
              role: 'user',
              sourceId: 'admin',
              sourceName: 'Pudding Admin',
              createdAt: '2026-06-07T00:00:00.000Z',
              content: 'projected user prompt for copy',
              status: 'sent',
              processItems: [],
            },
            {
              messageId: 'agent-1',
              runId: 'run-1',
              role: 'agent',
              sourceId: 'agent-a',
              sourceName: 'Agent A',
              createdAt: '2026-06-07T00:00:01.000Z',
              content: 'projected agent answer for copy',
              status: 'succeeded',
              processItems: [],
            },
          ],
          activeRun: null,
          eventCursor: 2,
          updatedAt: '2026-06-07T00:00:02.000Z',
        }}
      />,
    );

    fireEvent.contextMenu(screen.getByText('projected user prompt for copy'));
    fireEvent.contextMenu(screen.getByText('projected agent answer for copy'));

    expect(onContextMenu).toHaveBeenNthCalledWith(
      1,
      expect.anything(),
      'run-1',
      'user',
      'projected user prompt for copy',
    );
    expect(onContextMenu).toHaveBeenNthCalledWith(
      2,
      expect.anything(),
      'run-1',
      'assistant',
      'projected agent answer for copy',
    );
  });

  it('prefers projected conversation history over stale legacy turns', () => {
    render(
      <MessageList
        {...baseProps}
        turns={[
          {
            turnId: 'stale-turn',
            userMessage: {
              id: 'stale-user',
              text: 'stale user prompt',
              timestamp: 1,
              status: 'success',
            },
            assistant: {
              id: 'stale-agent',
              status: 'success',
              timelineItems: [],
              answerMarkdown: 'stale legacy answer',
              isStreaming: false,
              renderMode: 'structured',
            },
          },
        ]}
        conversationView={{
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId: 'agent-a',
          mainSessionId: 'session-a',
          messages: [
            {
              messageId: 'user-1',
              runId: 'run-1',
              role: 'user',
              sourceId: 'admin',
              sourceName: 'Pudding Admin',
              createdAt: '2026-06-07T00:00:00.000Z',
              content: 'projected user prompt',
              status: 'sent',
              processItems: [],
            },
            {
              messageId: 'agent-1',
              runId: 'run-1',
              role: 'agent',
              sourceId: 'agent-a',
              sourceName: 'Agent A',
              createdAt: '2026-06-07T00:00:01.000Z',
              content: 'projected agent answer',
              status: 'succeeded',
              processItems: [],
            },
          ],
          activeRun: null,
          eventCursor: 2,
          updatedAt: '2026-06-07T00:00:02.000Z',
        }}
      />,
    );

    expect(screen.getByText('projected user prompt')).toBeTruthy();
    expect(screen.getByText('projected agent answer')).toBeTruthy();
    expect(screen.queryByText('stale user prompt')).toBeNull();
    expect(screen.queryByText('stale legacy answer')).toBeNull();
  });

  it('keeps a local pending turn visible until projection materializes it', () => {
    render(
      <MessageList
        {...baseProps}
        turns={[
          {
            turnId: 'pending-turn',
            userMessage: {
              id: 'pending-user',
              text: 'new local prompt',
              timestamp: 3,
              status: 'sending',
            },
            assistant: {
              id: 'pending-agent',
              status: 'thinking',
              timelineItems: [],
              answerMarkdown: '',
              isStreaming: true,
              renderMode: 'structured',
            },
          },
        ]}
        conversationView={{
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId: 'agent-a',
          mainSessionId: 'session-a',
          messages: [
            {
              messageId: 'user-1',
              runId: 'run-1',
              role: 'user',
              sourceId: 'admin',
              sourceName: 'Pudding Admin',
              createdAt: '2026-06-07T00:00:00.000Z',
              content: 'projected user prompt',
              status: 'sent',
              processItems: [],
            },
            {
              messageId: 'agent-1',
              runId: 'run-1',
              role: 'agent',
              sourceId: 'agent-a',
              sourceName: 'Agent A',
              createdAt: '2026-06-07T00:00:01.000Z',
              content: 'projected agent answer',
              status: 'succeeded',
              processItems: [],
            },
          ],
          activeRun: null,
          eventCursor: 2,
          updatedAt: '2026-06-07T00:00:02.000Z',
        }}
      />,
    );

    expect(screen.getByText('projected user prompt')).toBeTruthy();
    expect(screen.getByText('projected agent answer')).toBeTruthy();
    expect(screen.getByText('new local prompt')).toBeTruthy();
  });

  it('keeps a realtime terminal reply visible while the canonical projection is still user-only', () => {
    render(
      <MessageList
        {...baseProps}
        turns={[
          {
            turnId: 'terminal-turn',
            userMessage: {
              id: 'terminal-user',
              text: 'long task',
              timestamp: 2_000,
              status: 'success',
            },
            assistant: {
              id: 'terminal-agent',
              status: 'success',
              timelineItems: [],
              answerMarkdown: 'LIVE_TERMINAL_REPLY',
              isStreaming: false,
              renderMode: 'structured',
            },
          },
        ]}
        conversationView={{
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId: 'agent-a',
          mainSessionId: 'session-a',
          messages: [
            {
              messageId: 'terminal-user',
              role: 'user',
              sourceId: 'admin',
              sourceName: 'Pudding Admin',
              createdAt: '1970-01-01T00:00:02.000Z',
              content: 'long task',
              status: 'sent',
              processItems: [],
            },
          ],
          activeRun: {
            runId: 'terminal-run',
            workspaceId: 'default',
            ownerUserId: 'single-user',
            agentId: 'agent-a',
            mainSessionId: 'session-a',
            commandClientId: 'terminal-user',
            status: 'running',
            statusText: '正在输出',
            summary: '',
            eventCursor: 12,
            outputSnapshot: { markdown: '', processItems: [] },
            startedAt: '1970-01-01T00:00:02.000Z',
            updatedAt: '1970-01-01T00:00:02.000Z',
          },
          eventCursor: 12,
          updatedAt: '1970-01-01T00:00:02.000Z',
        }}
      />,
    );

    expect(screen.getByText('long task')).toBeTruthy();
    expect(screen.getByText('LIVE_TERMINAL_REPLY')).toBeTruthy();
    expect(screen.queryByText('等待运行事件...')).toBeNull();
  });

  it('keeps a realtime running reply visible after a later system command clears activeRun', () => {
    render(
      <MessageList
        {...baseProps}
        turns={[
          {
            turnId: 'long-running-turn',
            userMessage: {
              id: 'long-running-user',
              text: 'audit the frontend',
              timestamp: 2_000,
              status: 'success',
            },
            assistant: {
              id: 'long-running-agent',
              status: 'executing',
              timelineItems: [],
              answerMarkdown: 'LIVE_RUNNING_PROGRESS',
              isStreaming: true,
              renderMode: 'structured',
            },
          },
        ]}
        conversationView={{
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId: 'agent-a',
          mainSessionId: 'session-a',
          messages: [
            {
              messageId: 'long-running-user',
              role: 'user',
              sourceId: 'admin',
              sourceName: 'Pudding Admin',
              createdAt: '1970-01-01T00:00:02.000Z',
              content: 'audit the frontend',
              status: 'sent',
              processItems: [],
            },
            {
              messageId: 'runtime-command-user',
              role: 'user',
              sourceId: 'admin',
              sourceName: 'Pudding Admin',
              createdAt: '1970-01-01T00:00:03.000Z',
              content: '/yolo',
              status: 'succeeded',
              processItems: [],
            },
            {
              messageId: 'runtime-command-agent',
              role: 'agent',
              sourceId: 'agent-a',
              sourceName: 'Agent A',
              createdAt: '1970-01-01T00:00:03.001Z',
              content: 'Runtime mode is now Yolo',
              status: 'succeeded',
              processItems: [],
            },
          ],
          activeRun: null,
          eventCursor: 13,
          updatedAt: '1970-01-01T00:00:03.001Z',
        }}
      />,
    );

    expect(screen.getByText('audit the frontend')).toBeTruthy();
    expect(screen.getByText('LIVE_RUNNING_PROGRESS')).toBeTruthy();
    expect(screen.getByText('Runtime mode is now Yolo')).toBeTruthy();
    expect(screen.queryByText('等待运行事件...')).toBeNull();
  });

  it('keeps a repeated pending prompt visible when older projection has the same text', () => {
    render(
      <MessageList
        {...baseProps}
        turns={[
          {
            turnId: 'pending-repeat-turn',
            userMessage: {
              id: 'pending-repeat-user',
              text: '你好',
              timestamp: 30_000,
              status: 'sending',
            },
            assistant: {
              id: 'pending-repeat-agent',
              status: 'thinking',
              timelineItems: [],
              answerMarkdown: '',
              isStreaming: true,
              renderMode: 'structured',
            },
          },
        ]}
        conversationView={{
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId: 'agent-a',
          mainSessionId: 'session-a',
          messages: [
            {
              messageId: 'user-old',
              runId: 'run-old',
              role: 'user',
              sourceId: 'admin',
              sourceName: 'Pudding Admin',
              createdAt: '1970-01-01T00:00:10.000Z',
              content: '你好',
              status: 'sent',
              processItems: [],
            },
            {
              messageId: 'agent-old',
              runId: 'run-old',
              role: 'agent',
              sourceId: 'agent-a',
              sourceName: 'Agent A',
              createdAt: '1970-01-01T00:00:11.000Z',
              content: '旧回复',
              status: 'succeeded',
              processItems: [],
            },
          ],
          activeRun: null,
          eventCursor: 2,
          updatedAt: '1970-01-01T00:00:11.000Z',
        }}
      />,
    );

    expect(screen.getAllByText('你好')).toHaveLength(2);
    expect(screen.getByText('旧回复')).toBeTruthy();
    expect(screen.getAllByTestId('message-row')).toHaveLength(4);
  });

  it('does not attach an older active run output to a newer pending prompt', () => {
    render(
      <MessageList
        {...baseProps}
        turns={[
          {
            turnId: 'pending-new-question',
            userMessage: {
              id: 'pending-new-user',
              text: 'new current question',
              timestamp: 30_000,
              status: 'sending',
            },
            assistant: {
              id: 'pending-new-agent',
              status: 'thinking',
              timelineItems: [],
              answerMarkdown: '',
              isStreaming: true,
              renderMode: 'structured',
            },
          },
        ]}
        conversationView={{
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId: 'agent-a',
          mainSessionId: 'session-a',
          messages: [],
          activeRun: {
            runId: 'older-run',
            workspaceId: 'default',
            ownerUserId: 'single-user',
            agentId: 'agent-a',
            mainSessionId: 'session-a',
            status: 'running',
            statusText: '正在输出',
            summary: '',
            eventCursor: 1,
            outputSnapshot: {
              markdown: 'older run output',
              processItems: [],
            },
            startedAt: '1970-01-01T00:00:10.000Z',
            updatedAt: '1970-01-01T00:00:10.000Z',
          },
          eventCursor: 1,
          updatedAt: '1970-01-01T00:00:10.000Z',
        }}
      />,
    );

    const rows = screen.getAllByTestId('message-row');
    expect(rows.map((row) => row.getAttribute('data-role'))).toEqual([
      'user',
      'agent',
      'agent',
    ]);
    expect(rows[0].textContent).toContain('new current question');
    expect(rows[1].textContent).not.toContain('older run output');
    expect(rows[2].textContent).toContain('older run output');
  });

  it('attaches active run output to the pending prompt with the same server message id', () => {
    render(
      <MessageList
        {...baseProps}
        turns={[
          {
            turnId: 'pending-current-question',
            userMessage: {
              id: 'message-current',
              text: 'current question',
              timestamp: 30_000,
              status: 'sending',
            },
            assistant: {
              id: 'pending-current-agent',
              status: 'thinking',
              timelineItems: [],
              answerMarkdown: '',
              isStreaming: true,
              renderMode: 'structured',
            },
          },
        ]}
        conversationView={{
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId: 'agent-a',
          mainSessionId: 'session-a',
          messages: [],
          activeRun: {
            runId: 'run-current',
            commandClientId: 'message-current',
            workspaceId: 'default',
            ownerUserId: 'single-user',
            agentId: 'agent-a',
            mainSessionId: 'session-a',
            status: 'running',
            statusText: '正在输出',
            summary: '',
            eventCursor: 1,
            outputSnapshot: {
              markdown: 'current answer fragment',
              processItems: [],
            },
            startedAt: '1970-01-01T00:00:10.000Z',
            updatedAt: '1970-01-01T00:00:10.000Z',
          },
          eventCursor: 1,
          updatedAt: '1970-01-01T00:00:10.000Z',
        }}
      />,
    );

    const rows = screen.getAllByTestId('message-row');
    expect(rows.map((row) => row.getAttribute('data-role'))).toEqual([
      'user',
      'agent',
    ]);
    expect(rows[0].textContent).toContain('current question');
    expect(rows[1].textContent).toContain('current answer fragment');
  });

  it('rerenders a waiting bubble when only its live process timeline changes', () => {
    const buildPendingTurn = (timelineText: string) => ({
      turnId: 'live-process-turn',
      userMessage: {
        id: 'live-process-user',
        text: 'use smart develop',
        timestamp: 30_000,
        status: 'success' as const,
      },
      assistant: {
        id: 'live-process-agent',
        status: 'executing' as const,
        timelineItems: [
          {
            id: 'tool-smart-develop',
            type: 'tool_call' as const,
            name: 'smart_develop',
            text: timelineText,
            status: 'running',
            timestamp: 31_000,
            collapsed: false,
          },
        ],
        answerMarkdown: '',
        isStreaming: true,
        renderMode: 'structured' as const,
      },
    });

    const { rerender } = render(
      <MessageList
        {...baseProps}
        turns={[buildPendingTurn('子代理正在启动')]}
      />,
    );

    expect(screen.getByText('子代理正在启动')).toBeTruthy();

    rerender(
      <MessageList
        {...baseProps}
        turns={[buildPendingTurn('子代理正在执行第 2 轮')]}
      />,
    );

    expect(screen.queryByText('子代理正在启动')).toBeNull();
    expect(screen.getByText('子代理正在执行第 2 轮')).toBeTruthy();
  });

  it('keeps live SSE reasoning when the matching active run snapshot is still empty', () => {
    render(
      <MessageList
        {...baseProps}
        turns={[
          {
            turnId: 'pending-current-question',
            userMessage: {
              id: 'message-current',
              text: 'current question',
              timestamp: 30_000,
              status: 'success',
            },
            assistant: {
              id: 'pending-current-agent',
              status: 'thinking',
              timelineItems: [
                {
                  id: 'live-thinking-1',
                  type: 'thinking',
                  text: 'LIVE_REASONING_FRAGMENT',
                  status: 'streaming',
                  timestamp: 30_100,
                  collapsed: true,
                },
              ],
              answerMarkdown: '',
              isStreaming: true,
              renderMode: 'structured',
            },
          },
        ]}
        conversationView={{
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId: 'agent-a',
          mainSessionId: 'session-a',
          messages: [],
          activeRun: {
            runId: 'run-current',
            commandClientId: 'message-current',
            workspaceId: 'default',
            ownerUserId: 'single-user',
            agentId: 'agent-a',
            mainSessionId: 'session-a',
            status: 'running',
            statusText: '正在输出',
            summary: '',
            eventCursor: 1,
            outputSnapshot: {
              markdown: '',
              processItems: [],
            },
            startedAt: '1970-01-01T00:00:30.000Z',
            updatedAt: '1970-01-01T00:00:30.000Z',
          },
          eventCursor: 1,
          updatedAt: '1970-01-01T00:00:30.000Z',
        }}
      />,
    );

    expect(screen.getByText('LIVE_REASONING_FRAGMENT')).toBeTruthy();
  });

  it('does not duplicate a persisted assistant answer while its run is still streaming', () => {
    render(
      <MessageList
        {...baseProps}
        turns={[]}
        conversationView={{
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId: 'agent-a',
          mainSessionId: 'session-a',
          messages: [
            {
              messageId: 'user-1',
              turnId: 'turn-1',
              runId: 'run-1',
              role: 'user',
              sourceId: 'admin',
              sourceName: 'Pudding Admin',
              createdAt: '2026-06-07T00:00:00.000Z',
              content: 'persisted prompt',
              status: 'sent',
              processItems: [],
            },
            {
              messageId: 'agent-1',
              turnId: 'turn-1',
              runId: 'run-1',
              role: 'agent',
              sourceId: 'agent-a',
              sourceName: 'Agent A',
              createdAt: '2026-06-07T00:00:01.000Z',
              content: '同一个回复',
              status: 'succeeded',
              processItems: [],
            },
          ],
          activeRun: {
            runId: 'run-1',
            workspaceId: 'default',
            ownerUserId: 'single-user',
            agentId: 'agent-a',
            mainSessionId: 'session-a',
            status: 'running',
            statusText: '正在输出',
            summary: '',
            eventCursor: 2,
            outputSnapshot: {
              markdown: '同一个回复',
              processItems: [],
            },
            startedAt: '2026-06-07T00:00:00.000Z',
            updatedAt: '2026-06-07T00:00:01.000Z',
          },
          eventCursor: 2,
          updatedAt: '2026-06-07T00:00:01.000Z',
        }}
      />,
    );

    // 历史已完成消息与 activeRun（同 runId 仍在 streaming）内容一致时，
    // 必须合并为同一条消息行，而不是渲染两条相同的 assistant 回复。
    expect(screen.getAllByText('同一个回复')).toHaveLength(1);
    expect(screen.getAllByTestId('message-row')).toHaveLength(2);
  });

  it('keeps distinct multi-turn assistant answers separate from the active run', () => {
    render(
      <MessageList
        {...baseProps}
        turns={[]}
        conversationView={{
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId: 'agent-a',
          mainSessionId: 'session-a',
          messages: [
            {
              messageId: 'user-old',
              turnId: 'turn-old',
              runId: 'run-old',
              role: 'user',
              sourceId: 'admin',
              sourceName: 'Pudding Admin',
              createdAt: '2026-06-07T00:00:00.000Z',
              content: 'old prompt',
              status: 'sent',
              processItems: [],
            },
            {
              messageId: 'agent-old',
              turnId: 'turn-old',
              runId: 'run-old',
              role: 'agent',
              sourceId: 'agent-a',
              sourceName: 'Agent A',
              createdAt: '2026-06-07T00:00:01.000Z',
              content: '旧回复',
              status: 'succeeded',
              processItems: [],
            },
          ],
          activeRun: {
            runId: 'run-new',
            workspaceId: 'default',
            ownerUserId: 'single-user',
            agentId: 'agent-a',
            mainSessionId: 'session-a',
            status: 'running',
            statusText: '正在输出',
            summary: '',
            eventCursor: 2,
            outputSnapshot: {
              markdown: '新的流式回复',
              processItems: [],
            },
            startedAt: '2026-06-07T00:00:02.000Z',
            updatedAt: '2026-06-07T00:00:03.000Z',
          },
          eventCursor: 2,
          updatedAt: '2026-06-07T00:00:03.000Z',
        }}
      />,
    );

    // 内容不同的多轮消息必须保持独立：历史回复与 activeRun 各渲染一行。
    expect(screen.getByText('旧回复')).toBeTruthy();
    expect(screen.getByText('新的流式回复')).toBeTruthy();
    expect(screen.getAllByTestId('message-row')).toHaveLength(3);
  });

  it('renders a single assistant card when local SSE turn + projected turn + activeRun represent the same reply', () => {
    const ANSWER = '收到「先提交代码」。先恢复上下文，再检查工作区待提交…';
    render(
      <MessageList
        {...baseProps}
        turns={[
          {
            turnId: 'turn-1',
            source: {
              sourceId: 'agent-a',
              sourceType: 'agent',
              displayName: 'Agent A',
              avatarEmoji: '🤖',
              avatarColor: '#7c3aed',
            },
            userMessage: {
              // 本地 SSE 流的稳定 clientMessageId（服务端投影的 messageId 不同）
              id: 'client-message-1',
              text: '先提交代码',
              timestamp: 1_787_616_000_000,
              status: 'success',
            },
            assistant: {
              id: 'local-assistant-1',
              status: 'executing',
              timelineItems: [
                {
                  id: 't1',
                  type: 'tool_call',
                  name: 'goal_read',
                  text: 'goal_read',
                  timestamp: 1_787_616_001_000,
                  collapsed: true,
                },
                {
                  id: 't2',
                  type: 'tool_call',
                  name: 'git_status',
                  text: 'git_status',
                  timestamp: 1_787_616_002_000,
                  collapsed: true,
                },
              ],
              answerMarkdown: ANSWER,
              isStreaming: true,
              renderMode: 'structured',
            },
          },
        ]}
        conversationView={{
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId: 'agent-a',
          mainSessionId: 'session-1',
          messages: [
            {
              messageId: 'user-msg-1',
              turnId: 'turn-1',
              runId: 'run-1',
              role: 'user',
              sourceId: 'admin',
              sourceName: 'Pudding Admin',
              createdAt: '2026-08-24T00:00:00.000Z',
              content: '先提交代码',
              status: 'sent',
              processItems: [],
            },
            {
              messageId: 'agent-msg-1',
              turnId: 'turn-1',
              runId: 'run-1',
              role: 'agent',
              sourceId: 'agent-a',
              sourceName: 'Agent A',
              createdAt: '2026-08-24T00:00:01.000Z',
              content: ANSWER,
              status: 'streaming',
              processItems: [
                {
                  id: 'p1',
                  kind: 'tool_call',
                  status: 'running',
                  text: 'shell git log',
                  timestamp: '2026-08-24T00:00:03.000Z',
                  name: 'shell',
                  sequence: 1,
                },
                {
                  id: 'p2',
                  kind: 'tool_call',
                  status: 'running',
                  text: 'shell git diff',
                  timestamp: '2026-08-24T00:00:04.000Z',
                  name: 'shell',
                  sequence: 2,
                },
              ],
            },
          ],
          activeRun: {
            runId: 'run-1',
            workspaceId: 'default',
            ownerUserId: 'single-user',
            agentId: 'agent-a',
            mainSessionId: 'session-1',
            commandClientId: 'client-message-1',
            status: 'running',
            statusText: '正在输出',
            summary: '',
            eventCursor: 5,
            outputSnapshot: {
              markdown: ANSWER,
              processItems: [
                {
                  id: 'p3',
                  kind: 'tool_call',
                  status: 'running',
                  text: 'git_add',
                  timestamp: '2026-08-24T00:00:05.000Z',
                  name: 'git_add',
                  sequence: 3,
                },
                {
                  id: 'p4',
                  kind: 'tool_call',
                  status: 'running',
                  text: 'git_commit',
                  timestamp: '2026-08-24T00:00:06.000Z',
                  name: 'git_commit',
                  sequence: 4,
                },
              ],
            },
            startedAt: '2026-08-24T00:00:00.000Z',
            updatedAt: '2026-08-24T00:00:06.000Z',
          },
          eventCursor: 5,
          updatedAt: '2026-08-24T00:00:06.000Z',
        }}
      />,
    );

    // 本地 SSE turn、服务端投影 turn、activeRun 快照代表同一条回复时，
    // 必须合并为同一张 assistant 卡：正文只出现一次，agent 行只有一行。
    expect(screen.getAllByText(ANSWER)).toHaveLength(1);
    const agentRows = screen
      .getAllByTestId('message-row')
      .filter((row) => row.getAttribute('data-role') === 'agent');
    expect(agentRows).toHaveLength(1);
  });

});
