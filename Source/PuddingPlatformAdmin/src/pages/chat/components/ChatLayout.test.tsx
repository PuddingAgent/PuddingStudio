import { render, screen } from '@testing-library/react';
import * as React from 'react';
import ChatLayout from './ChatLayout';

jest.mock('../styles', () => ({
  useChatStyles: () => ({
    styles: new Proxy({}, { get: (_target, prop) => String(prop) }),
  }),
}));

jest.mock('./ChatMain', () => function MockChatMain(props: any) {
  const { useStudio } = require('../studio/StudioContext');
  return (
    <main
      data-testid="chat-main"
      data-title={useStudio()?.title}
      data-conversation-agent={props.conversationView?.agentId ?? ''}
      data-disabled={String(props.disabled)}
      data-channel-title={props.channelConversationTitle ?? ''}
    />
  );
});
jest.mock('./SessionSidebar', () => (props: any) => (
  <aside
    data-testid="session-sidebar"
    data-working-agent-ids={props.workingAgentIds.join(',')}
    data-agent-status={props.agentStatuses?.['agent-1']?.status ?? ''}
  />
));

const baseProps = {
  sidebarOpen: true,
  onToggleSidebar: jest.fn(),
  sessionsLoading: false,
  groups: [],
  selectedSessionId: 'session-1',
  creatingSession: false,
  onNewSession: jest.fn(),
  onSelectSession: jest.fn(),
  onRenameStart: jest.fn(),
  onArchiveSession: jest.fn(),
  onDeleteSession: jest.fn(),
  workspaces: [],
  workspaceId: 'default',
  workspaceLoading: false,
  wsOpts: [],
  onWorkspaceChange: jest.fn(),
  agents: [
    { agentId: 'agent-1', name: 'Agent 1', isEnabled: true, isFrozen: false },
  ],
  agentId: 'agent-1',
  agentLoading: false,
  agOpts: [],
  selectedAgent: {
    agentId: 'agent-1',
    name: 'Agent 1',
    isEnabled: true,
    isFrozen: false,
  },
  onAgentChange: jest.fn(),
  onCreateWorkspace: jest.fn(),
  turns: [],
  chatInteractionRuntimeEvents: [],
  historyLoading: false,
  loadingMore: false,
  hasMoreMessages: false,
  error: null,
  onClearError: jest.fn(),
  onLoadMore: jest.fn(),
  inputValue: '',
  onInputChange: jest.fn(),
  onKeyDown: jest.fn(),
  loading: false,
  workingAgentIds: [],
  interactionQueue: [],
  onUpdateQueuedInteraction: jest.fn(),
  onDeleteQueuedInteraction: jest.fn(),
  onSendQueuedInteractionNow: jest.fn(),
  onSteerQueuedInteraction: jest.fn(),
  onSend: jest.fn(),
  onStop: jest.fn(),
  onExport: jest.fn(),
  disabled: false,
  tLimit: 0,
  tUsed: 0,
  tPct: 0,
  formatTime: jest.fn(),
  onDeleteTurn: jest.fn(),
  onContextMenu: jest.fn(),
  onRerunTurn: jest.fn(),
  onPinTurn: jest.fn(),
  messageListRef: React.createRef<HTMLDivElement>(),
  listEndRef: React.createRef<HTMLDivElement>(),
  subAgentCards: {},
};

describe('ChatLayout 对话标题', () => {
  const agent = {
    ...baseProps.selectedAgent, mainSessionId: 'main', displayName: '鲸鲸',
    createdAt: '2026-12-12', updatedAt: '2026-12-12',
  };
  const session = { sessionId: 'main', title: '压缩 - 默认助手', timestamp: 1 };
  const props = {
    ...baseProps,
    workspaceId: undefined,
    agents: [agent],
    selectedAgent: agent,
    selectedSessionId: 'main',
    groups: [{ label: '今天', items: [session] }],
  };
  const title = () => screen.getByTestId('chat-main').getAttribute('data-title');

  it('主对话跟随通讯录改名，不显示压缩时保存的旧标题', () => {
    const { rerender } = render(<ChatLayout {...(props as any)} />);
    expect(title()).toBe('鲸鲸');
    const renamed = { ...agent, displayName: '', name: '新名称' };
    rerender(<ChatLayout {...(props as any)} agents={[renamed]} selectedAgent={renamed} />);
    expect(title()).toBe('新名称');
  });

  it('压缩切换后的新主会话先于智能体资料更新时仍显示当前名称', () => {
    const successor = { ...session, sessionId: 'new' };
    render(<ChatLayout {...(props as any)} selectedSessionId="new" mainSessionId="new"
      groups={[{ label: '今天', items: [successor] }]} />);
    expect(title()).toBe('鲸鲸');
  });

  it.each([
    ['old', 'agent', '历史讨论'],
    ['main', 'channel', '渠道会话'],
    ['main', 'group', '项目群'],
  ])('保留独立会话的标题 %s / %s', (sessionId, principalKind, name) => {
    const item = { ...session, sessionId, principalKind, title: name };
    render(<ChatLayout {...(props as any)} selectedSessionId={sessionId}
      groups={[{ label: '今天', items: [item] }]} />);
    expect(title()).toBe(name);
  });
});

describe('ChatLayout agent status projection', () => {
  it('marks channel sessions as observable and disables the web composer', () => {
    render(<ChatLayout {...(baseProps as any)} groups={[{ label: '今天', items: [
      { sessionId: 'session-1', title: 'Slack 频道线程', principalKind: 'channel', timestamp: 1 },
    ] }]} />);
    expect(screen.getByTestId('chat-main').getAttribute('data-disabled')).toBe('true');
    expect(screen.getByTestId('chat-main').getAttribute('data-channel-title')).toBe('Slack 频道线程');
  });
  it('passes through real working agent ids instead of deriving them from the selected active turn', () => {
    render(
      <ChatLayout
        {...(baseProps as any)}
        turns={[
          {
            turnId: 'turn-1',
            userMessage: {
              id: 'user-1',
              text: 'hello',
              timestamp: 1,
              status: 'success',
            },
            assistant: {
              id: 'assistant-1',
              status: 'thinking',
              isStreaming: true,
              answerMarkdown: '',
              timelineItems: [],
              renderMode: 'structured',
            },
          },
        ]}
        workingAgentIds={[]}
      />,
    );

    expect(
      screen
        .getByTestId('session-sidebar')
        .getAttribute('data-working-agent-ids'),
    ).toBe('');
  });

  it('passes Agent status projection through to the contact list', () => {
    render(
      <ChatLayout
        {...(baseProps as any)}
        agentStatuses={{
          'agent-1': { status: 'running', summary: '正在执行' },
        }}
      />,
    );

    expect(
      screen.getByTestId('session-sidebar').getAttribute('data-agent-status'),
    ).toBe('running');
  });

  it('passes Agent conversation projection through to the main message area', () => {
    render(
      <ChatLayout
        {...(baseProps as any)}
        conversationView={{
          workspaceId: 'default',
          ownerUserId: 'single-user',
          agentId: 'agent-1',
          mainSessionId: 'session-agent-1',
          messages: [],
          eventCursor: 1,
          updatedAt: '2026-06-07T00:00:00.000Z',
        }}
      />,
    );

    expect(
      screen.getByTestId('chat-main').getAttribute('data-conversation-agent'),
    ).toBe('agent-1');
  });
});

describe('ChatLayout 右侧产物区宽度约束', () => {
  it('没有 sidePanel 时不渲染外壳（不占空间）', () => {
    render(<ChatLayout {...(baseProps as any)} />);
    expect(screen.queryByTestId('side-panel-host')).toBeNull();
  });

  // 2026-10-20 用户裁定：文档预览改由 Shell 的原生 tab + WebView2 承载，
  // ChatLayout 不再有内嵌侧栏槽位。原“侧栏可拖宽 / 无 sidePanel 不渲染分隔条”
  // 两条用例随功能一并移除（保留会让 tsc 报未知 prop）。
});
