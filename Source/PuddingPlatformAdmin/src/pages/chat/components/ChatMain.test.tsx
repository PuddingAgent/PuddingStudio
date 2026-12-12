import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import { PUDDING_HELP_URL } from '@/components/RightContent';
import ChatMain from './ChatMain';

const mockHistoryPush = jest.fn();

jest.mock('@umijs/max', () => ({
  history: {
    push: (...args: unknown[]) => mockHistoryPush(...args),
  },
}));

jest.mock('@/components', () => ({
  WorkspaceNavigationHeader: ({ crumbs, controls, extraActions }: any) => (
    <header>
      <nav aria-label="工作台路径">
        <button type="button">Pudding</button>
        {crumbs?.map((crumb: any) => (
          <span key={crumb.label}>{crumb.label}</span>
        ))}
      </nav>
      {controls}
      {extraActions}
    </header>
  ),
}));

let _mockLatestInputAreaProps: any;
let _mockLatestMessageListProps: any;
jest.mock('./InputArea', () => (props: any) => {
  _mockLatestInputAreaProps = props;
  return (
    <div role="tablist" aria-label="意图输入模式" data-testid="input-area" />
  );
});
jest.mock('./IntentConsole', () => (props: any) => {
  _mockLatestInputAreaProps = props;
  return (
    <div>
      <div role="tablist" aria-label="意图输入模式" data-testid="input-area">
        <button type="button" role="tab" aria-selected="true">
          键盘
        </button>
        <button type="button" role="tab" aria-selected="false">
          语音
        </button>
      </div>
      {props.status === 'thinking' && <div>正在思考</div>}
      <div data-testid="voice-conversation-panel">
        <button type="button" aria-label="开始语音会话">
          开始语音会话
        </button>
        <button type="button" aria-label="朗读最新回复">
          朗读最新回复
        </button>
        <button type="button" aria-label="发送语音内容">
          发送语音内容
        </button>
      </div>
    </div>
  );
});
jest.mock('./MessageList', () => (props: any) => {
  _mockLatestMessageListProps = props;
  return (
    <div
      data-testid="message-list"
      data-conversation-agent={props.conversationView?.agentId ?? ''}
    />
  );
});
jest.mock('./DevPanel', () => ({
  __esModule: true,
  default: (props: any) => (
    <div data-testid="dev-panel">
      <button
        type="button"
        onClick={() =>
          props.onRunBenchmarkPrompt?.(
            '请创建一个 Markdown 摘要脚本并运行验证。',
            {
              source: 'benchmark_launcher',
              benchmarkCaseId: 'case-1',
            },
          )
        }
      >
        运行试题
      </button>
    </div>
  ),
}));
const mockOpenSearch = jest.fn();
jest.mock('@/components/GlobalSearch', () => ({
  useSearchScope: () => mockOpenSearch,
}));
jest.mock('@/pages/workspace-tasks', () => ({
  TaskBoardModal: (props: any) =>
    props.open ? (
      <div
        data-testid="task-board-modal"
        data-workspace-id={props.workspaceId}
      >
        <button type="button" aria-label="关闭任务看板" onClick={props.onClose}>
          关闭任务看板
        </button>
      </div>
    ) : null,
}));
jest.mock('./subagent-pool/SubAgentPoolPanel', () => ({
  __esModule: true,
  default: (props: any) =>
    props.open ? (
      <div data-testid="subagent-pool-modal">
        <button type="button" aria-label="关闭子代理" onClick={props.onClose}>
          关闭子代理
        </button>
      </div>
    ) : null,
}));

const workspace = {
  workspaceId: 'default',
  name: '默认工作空间',
  isEnabled: true,
  isFrozen: false,
} as any;

const agents = [
  {
    agentId: 'agent-1',
    name: '默认助手',
    avatarId: 'thinking',
    isEnabled: true,
    isFrozen: false,
  },
  {
    agentId: 'agent-2',
    name: '分析助手',
    isEnabled: true,
    isFrozen: false,
  },
] as any[];

const createChatMainElement = ({
  onAgentChange = jest.fn(),
  selectedSessionId = null,
  turns = [],
  loading = false,
  chatInteractionRuntimeEvents = [],
  subAgentCards = {},
  onInputChange = jest.fn(),
  onSendWithMetadata,
  conversationView,
  channelConversationTitle,
}: {
  onAgentChange?: jest.Mock;
  selectedSessionId?: string | null;
  turns?: any[];
  loading?: boolean;
  chatInteractionRuntimeEvents?: any[];
  subAgentCards?: any;
  onInputChange?: jest.Mock;
  onSendWithMetadata?: jest.Mock;
  conversationView?: any;
  channelConversationTitle?: string;
} = {}) => (
  <ChatMain
    sidebarOpen
    onToggleSidebar={jest.fn()}
    workspaces={[workspace]}
    workspaceId="default"
    workspaceLoading={false}
    wsOpts={[{ value: 'default', label: '默认工作空间', disabled: false }]}
    onWorkspaceChange={jest.fn()}
    agents={agents}
    agentId="agent-1"
    agentLoading={false}
    agOpts={agents.map((agent) => ({
      value: agent.agentId,
      label: agent.name,
      disabled: false,
    }))}
    selectedAgent={agents[0]}
    onAgentChange={onAgentChange}
    onCreateWorkspace={jest.fn()}
    selectedSessionId={selectedSessionId}
    turns={turns}
    conversationView={conversationView}
    channelConversationTitle={channelConversationTitle}
    chatInteractionRuntimeEvents={chatInteractionRuntimeEvents}
    subAgentCards={subAgentCards}
    historyLoading={false}
    loadingMore={false}
    hasMoreMessages={false}
    error={null}
    onClearError={jest.fn()}
    onLoadMore={jest.fn()}
    inputValue=""
    onInputChange={onInputChange}
    onKeyDown={jest.fn()}
    loading={loading}
    onSend={jest.fn()}
    onSendWithMetadata={onSendWithMetadata}
    onStop={jest.fn()}
    onExport={jest.fn()}
    disabled={false}
    tLimit={0}
    tUsed={0}
    tPct={0}
    formatTime={(ts) => String(ts)}
    onDeleteTurn={jest.fn()}
    onContextMenu={jest.fn()}
    onRerunTurn={jest.fn()}
    onPinTurn={jest.fn()}
    messageListRef={React.createRef()}
    listEndRef={React.createRef()}
  />
);

const renderChatMain = (
  options: Parameters<typeof createChatMainElement>[0] = {},
) => render(createChatMainElement(options));

/** 已展开的“更多”菜单可见文本（antd 关闭后仍保留 DOM，故只取未隐藏的那层）。 */
const visibleMenuText = (): string =>
  Array.from(
    document.querySelectorAll('.ant-dropdown:not(.ant-dropdown-hidden)'),
  )
    .map((node) => node.textContent ?? '')
    .join(' | ');

describe('ChatMain workbench header', () => {
  beforeEach(() => {
    mockHistoryPush.mockClear();
    _mockLatestInputAreaProps = undefined;
    _mockLatestMessageListProps = undefined;
    localStorage.removeItem('pudding-dev-mode');
    localStorage.removeItem('pudding_token');
    localStorage.removeItem('pudding_pinned_message');
  });

  it('uses the header for workspace context without duplicating the selected agent contact', () => {
    renderChatMain({ selectedSessionId: 'session-visible-123456' });

    expect(screen.getByRole('navigation', { name: '工作台路径' })).toBeTruthy();
    expect(screen.getAllByText('默认工作空间').length).toBeGreaterThan(0);
    expect(screen.getByRole('button', { name: 'Pudding' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: '切换助手' })).toBeNull();
    expect(screen.queryByRole('menu', { name: '助手列表' })).toBeNull();
    expect(screen.queryByText('默认助手')).toBeNull();
    expect(screen.queryByText(/session-visible/)).toBeNull();
  });

  it('opens the current workspace task board modal from the visible header entry', () => {
    renderChatMain();

    fireEvent.click(screen.getByRole('button', { name: '任务看板' }));

    expect(mockHistoryPush).not.toHaveBeenCalled();
    const modal = screen.getByTestId('task-board-modal');
    expect(modal).toBeTruthy();
    expect(modal.getAttribute('data-workspace-id')).toBe('default');
  });

  it('closes the task board modal via its close handler', () => {
    renderChatMain();

    fireEvent.click(screen.getByRole('button', { name: '任务看板' }));
    expect(screen.getByTestId('task-board-modal')).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: '关闭任务看板' }));
    expect(screen.queryByTestId('task-board-modal')).toBeNull();
  });

  it('opens and closes the sub-agent pool modal from the header entry', () => {
    renderChatMain();

    expect(screen.queryByTestId('subagent-pool-modal')).toBeNull();

    fireEvent.click(screen.getByRole('button', { name: '子代理' }));

    expect(mockHistoryPush).not.toHaveBeenCalled();
    expect(screen.getByTestId('subagent-pool-modal')).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: '关闭子代理' }));
    expect(screen.queryByTestId('subagent-pool-modal')).toBeNull();
  });

  it('renders the Agent Workbench with timeline and intent console without a side presence rail', () => {
    renderChatMain();

    expect(screen.getByRole('main', { name: 'Agent 工作台' })).toBeTruthy();
    expect(screen.getByRole('region', { name: '会话时间线' })).toBeTruthy();
    expect(screen.getByRole('tablist', { name: '意图输入模式' })).toBeTruthy();
    expect(
      screen.queryByRole('complementary', { name: 'Agent 感知栏' }),
    ).toBeNull();
    expect(screen.getByRole('tab', { name: '语音' })).toBeTruthy();
  });

  it('passes Agent conversation projection to MessageList', () => {
    renderChatMain({
      conversationView: {
        workspaceId: 'default',
        ownerUserId: 'single-user',
        agentId: 'agent-1',
        mainSessionId: 'session-agent-1',
        messages: [],
        eventCursor: 1,
        updatedAt: '2026-06-07T00:00:00.000Z',
      },
    });

    expect(
      screen
        .getByTestId('message-list')
        .getAttribute('data-conversation-agent'),
    ).toBe('agent-1');
  });

  it('does not scan raw timeline events while developer mode is off', () => {
    const readTimelineItems = jest.fn(() => []);
    const turn = {
      turnId: 'turn-1',
      userMessage: {
        id: 'user-1',
        text: 'hello',
        timestamp: 1,
        status: 'success',
      },
      assistant: {
        id: 'assistant-1',
        status: 'streaming',
        get timelineItems() {
          return readTimelineItems();
        },
        answerMarkdown: 'partial answer',
        isStreaming: true,
        renderMode: 'structured',
      },
    } as any;

    renderChatMain({ turns: [turn] });

    expect(readTimelineItems).not.toHaveBeenCalled();
  });

  it('does not refetch inferred sessions when only the turn count changes', async () => {
    localStorage.setItem('pudding_token', 'token');
    const fetchMock = jest.fn().mockResolvedValue({
      ok: true,
      json: async () => [{ sessionId: 'session-1' }],
    });
    (globalThis as any).fetch = fetchMock;

    const turn = {
      turnId: 'turn-1',
      userMessage: {
        id: 'user-1',
        text: 'hello',
        timestamp: 1,
        status: 'success',
      },
      assistant: {
        id: 'assistant-1',
        status: 'success',
        timelineItems: [],
        answerMarkdown: 'answer',
        isStreaming: false,
        renderMode: 'structured',
      },
    } as any;

    const { rerender } = renderChatMain({ turns: [] });

    await waitFor(() => {
      expect(fetchMock).toHaveBeenCalledTimes(1);
    });

    rerender(createChatMainElement({ turns: [turn] }));

    expect(fetchMock).toHaveBeenCalledTimes(1);
  });

  it('does not render the selected agent virtual avatar or standalone presence rail', () => {
    renderChatMain();

    expect(screen.queryByLabelText('默认助手 虚拟形象')).toBeNull();
    expect(
      screen.queryByRole('img', { name: /Agent agent-1 状态/ }),
    ).toBeNull();
    expect(
      screen.queryByRole('complementary', { name: 'Agent 感知栏' }),
    ).toBeNull();
  });

  it('projects assistant response status into text-only presence state without a virtual avatar', () => {
    const turn = {
      turnId: 'turn-thinking',
      userMessage: {
        id: 'user-1',
        text: '帮我分析',
        timestamp: 1,
        status: 'success',
      },
      assistant: {
        id: 'assistant-1',
        status: 'thinking',
        timelineItems: [],
        answerMarkdown: '',
        isStreaming: true,
        renderMode: 'structured',
      },
    } as any;

    renderChatMain({ loading: true, turns: [turn] });

    expect(screen.getByText('正在思考')).toBeTruthy();
    expect(screen.queryByLabelText('默认助手 虚拟形象')).toBeNull();
    expect(
      screen.queryByRole('complementary', { name: 'Agent 感知栏' }),
    ).toBeNull();
  });

  it('counts only active sub-agents in the composer status summary', () => {
    renderChatMain({
      subAgentCards: {
                'sa-running': {
          turnId: 'sa-running',
          subSessionId: 'session-1-sub-running',
          status: 'running',
          originToolId: 'spawn_sub_agent',
          taskSummary: 'running task',
          parentTurnId: 'turn-running',
          spawnedAt: 1_000,
        },
        'sa-completed': {
          turnId: 'sa-completed',
          subSessionId: 'session-1-sub-completed',
          status: 'completed',
          taskSummary: 'completed task',
          spawnedAt: 1_000,
          completedAt: 2_000,
          output: 'done',
        },
      },
    });

    expect(_mockLatestInputAreaProps.subAgentsRunning).toBe(1);
    expect(_mockLatestMessageListProps.subAgentCards).toBeUndefined();
        expect(_mockLatestMessageListProps.parentDelegationActivity).toEqual({
      activeCount: 1,
      label: undefined,
      turnId: 'turn-running',
      startedAt: 1_000,
      updatedAt: 1_000,
    });
    expect(screen.getByTestId('subagent-activity-dock')).toBeTruthy();
    expect(screen.queryByTestId('subagent-anchor')).toBeNull();
  });

  it('excludes async sub-agents from the parent waiting card but keeps them in the dock count', () => {
    renderChatMain({
      subAgentCards: {
        'sa-sync': {
          turnId: 'sa-sync',
          subSessionId: 'session-1-sub-sync',
          status: 'running',
          invocationMode: 'sync',
          originToolId: 'spawn_sub_agent',
          taskSummary: 'sync task',
          parentTurnId: 'turn-sync',
          spawnedAt: 1_000,
        },
        'sa-async': {
          turnId: 'sa-async',
          subSessionId: 'session-1-sub-async',
          status: 'running',
          invocationMode: 'async',
          originToolId: 'spawn_sub_agent',
          taskSummary: 'async task',
          spawnedAt: 2_000,
        },
      },
    });

        expect(_mockLatestInputAreaProps.subAgentsRunning).toBe(2);
    expect(_mockLatestMessageListProps.parentDelegationActivity).toEqual({
      activeCount: 1,
      label: undefined,
      turnId: 'turn-sync',
      startedAt: 1_000,
      updatedAt: 1_000,
    });
  });

  it('excludes sync sub-agents without a parentTurnId from the waiting card (571fb2fa no-orphan)', () => {
    renderChatMain({
      subAgentCards: {
        'sa-orphan': {
          turnId: 'sa-orphan',
          subSessionId: 'session-1-sub-orphan',
          status: 'running',
          invocationMode: 'sync',
          originToolId: 'spawn_sub_agent',
          taskSummary: 'orphan task',
          spawnedAt: 1_000,
        },
      },
    });

    // 缺 parentTurnId 的 sync 卡宁缺勿滥：不进入主消息等待卡片（防串台）。
    expect(_mockLatestInputAreaProps.subAgentsRunning).toBe(1);
    expect(_mockLatestMessageListProps.parentDelegationActivity).toBeUndefined();
  });

  it('opens global search with the history filter from the chat header', () => {
    mockOpenSearch.mockClear();
    renderChatMain();
    expect(mockOpenSearch).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole('button', { name: '搜索历史消息' }));
    expect(mockOpenSearch).toHaveBeenCalledWith('history');
  });

  // ── IMG03（设计规格 §13.2 / §4 矩阵）：顶部只留高频动作，低频开关分组进“更多” ──
  it('IMG03：高频入口仍在顶部可直接到达，低频开关不再并排堆在顶部', () => {
    renderChatMain();

    // 高频：任务看板 / 搜索 / 快照仍是顶部可直接点击的入口
    expect(screen.getByRole('button', { name: '任务看板' })).toBeTruthy();
    expect(screen.getByRole('button', { name: '搜索历史消息' })).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Checkpoint 时间线' })).toBeTruthy();

    // 低频开关不再作为独立顶部按钮暴露
    expect(screen.queryByRole('button', { name: '开发者模式' })).toBeNull();
    expect(screen.queryByRole('button', { name: '开启自动朗读' })).toBeNull();
    expect(screen.queryByRole('button', { name: '关闭自动朗读' })).toBeNull();
  });

  it('IMG03：低频开关经“更多”仍可到达，并显示当前开启状态', async () => {
    renderChatMain();

    fireEvent.click(screen.getByRole('button', { name: '更多操作' }));

    // 自动朗读默认开启：断言“带明确状态后缀”的菜单项而非固定档位
    expect(await screen.findByText(/^自动朗读（已(开启|关闭)）$/)).toBeTruthy();
    expect(screen.getByText(/^开发者模式（已(开启|关闭)）$/)).toBeTruthy();
  });

  it('IMG03：帮助并入同一“更多”，顶部不再单留问号图标', async () => {
    renderChatMain();

    const helpLinks = () =>
      document.querySelectorAll(`a[href="${PUDDING_HELP_URL}"]`);

    // 顶部只剩高频动作：帮助不在顶栏内联出现
    expect(helpLinks().length).toBe(0);

    fireEvent.click(screen.getByRole('button', { name: '更多操作' }));

    expect(await screen.findByText(/^帮助（GitHub 仓库）$/)).toBeTruthy();
    expect(helpLinks().length).toBe(1);
    expect(helpLinks()[0].getAttribute('target')).toBe('_blank');
  });

  it('IMG03：更多里的开关切换后选中语义跟着变化，不丢失开关能力', async () => {
    renderChatMain();

    fireEvent.click(screen.getByRole('button', { name: '更多操作' }));
    const before = (await screen.findByText(/^自动朗读（已(开启|关闭)）$/))
      .textContent;
    fireEvent.click(screen.getByText(/^自动朗读（已(开启|关闭)）$/));

    // 再次展开应反映切换后的状态（原“开/关自动朗读”按钮的能力保留）
    fireEvent.click(screen.getByRole('button', { name: '更多操作' }));
    const expected = before?.includes('已开启')
      ? '自动朗读（已关闭）'
      : '自动朗读（已开启）';
    await waitFor(() => {
      expect(visibleMenuText()).toContain(expected);
    });
  });

  it('keeps voice interaction inside the main input surface without a side rail', () => {
    const { rerender } = renderChatMain({
      chatInteractionRuntimeEvents: [
        {
          type: 'camera_capture_status',
          agentId: 'agent-1',
          status: 'capturing',
          sessionId: 'camera-1',
          artifactId: 'vision-frame-1',
          now: 100,
        },
      ],
    });

    expect(
      screen.queryByRole('complementary', { name: 'Agent 感知栏' }),
    ).toBeNull();
    fireEvent.click(screen.getByRole('tab', { name: '语音' }));
    expect(screen.getByTestId('voice-conversation-panel')).toBeTruthy();
    expect(screen.getByRole('button', { name: '开始语音会话' })).toBeTruthy();

    rerender(
      createChatMainElement({
        chatInteractionRuntimeEvents: [
          {
            type: 'voice_capture_status',
            agentId: 'agent-1',
            status: 'recording',
            sessionId: 'voice-1',
            now: 110,
          },
        ],
      }),
    );

    expect(screen.getByTestId('voice-conversation-panel')).toBeTruthy();
    expect(screen.queryByLabelText('默认助手 虚拟形象')).toBeNull();
    expect(
      screen.queryByRole('complementary', { name: 'Agent 感知栏' }),
    ).toBeNull();
  });

  it('keeps local voice input and output controls in the main voice panel', () => {
    renderChatMain();
    fireEvent.click(screen.getByRole('tab', { name: '语音' }));

    expect(screen.getByRole('button', { name: '开始语音会话' })).toBeTruthy();
    expect(screen.getByRole('button', { name: '朗读最新回复' })).toBeTruthy();
    expect(screen.getByRole('button', { name: '发送语音内容' })).toBeTruthy();
    expect(
      screen.queryByRole('img', { name: /Agent agent-1 状态/ }),
    ).toBeNull();
    expect(
      screen.queryByRole('complementary', { name: 'Agent 感知栏' }),
    ).toBeNull();
  });

  it('sends a benchmark prompt through metadata without appending runner text', async () => {
    localStorage.setItem('pudding-dev-mode', '1');
    const onInputChange = jest.fn();
    const onSendWithMetadata = jest.fn();

    renderChatMain({ onInputChange, onSendWithMetadata });

    fireEvent.click(await screen.findByRole('button', { name: '运行试题' }));

    await waitFor(() => {
      expect(onSendWithMetadata).toHaveBeenCalledWith(
        '请创建一个 Markdown 摘要脚本并运行验证。',
        {
          source: 'benchmark_launcher',
          benchmarkCaseId: 'case-1',
        },
      );
    });
    expect(onInputChange).toHaveBeenCalledWith(
      '请创建一个 Markdown 摘要脚本并运行验证。',
    );
  });

  it('wires pinned quote insertion from MessageList into the composer', () => {
    const onInputChange = jest.fn();

    renderChatMain({ onInputChange });

    _mockLatestMessageListProps.onPinnedQuote('> 摘要：已钉住\n');

    expect(onInputChange).toHaveBeenCalledWith('> 摘要：已钉住\n');
  });

  it('shows channel context and process details without an unusable message composer', () => {
    renderChatMain({ channelConversationTitle: 'Slack 频道线程 · 测试' });
    expect(screen.getByRole('region', { name: '渠道会话信息' })).toBeTruthy();
    expect(screen.getByRole('note').textContent).toContain('请在原渠道回复');
    expect(screen.queryByTestId('input-area')).toBeNull();
    expect(_mockLatestMessageListProps.channelProcessDetails).toBe(true);
  });
});
