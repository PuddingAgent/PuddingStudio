import { fireEvent, render, screen, within } from '@testing-library/react';
import * as React from 'react';
import { useStudio } from '../studio/StudioContext';
import SessionSidebar, { getAgentContactStatus } from './SessionSidebar';

jest.mock('../studio/StudioContext', () => ({ useStudio: jest.fn() }));
jest.mock('@umijs/max', () => ({ useModel: () => ({ initialState: {} }) }));
jest.mock('../styles', () => ({
  useChatStyles: () => ({
    cx: (...items: Array<string | false | undefined>) =>
      items.filter(Boolean).join(' '),
    styles: new Proxy({}, { get: (_target, prop) => String(prop) }),
  }),
}));

const agents = [
  {
    agentId: 'planner',
    name: '规划 Agent',
    isEnabled: true,
    isFrozen: false,
    avatarEmoji: '计',
  },
  { agentId: 'reviewer', name: '审查 Agent', isEnabled: true, isFrozen: false },
  { agentId: 'frozen', name: '冻结 Agent', isEnabled: true, isFrozen: true },
] as any[];

const baseProps = {
  sidebarOpen: true,
  onToggleSidebar: jest.fn(),
  sessionsLoading: false,
  groups: [
    {
      label: '今天',
      items: [{ sessionId: 'session-1', title: '实现主会话', timestamp: 1 }],
    },
  ],
  selectedSessionId: 'session-1',
  creatingSession: false,
  onNewSession: jest.fn(),
  onSelectSession: jest.fn(),
  onRenameStart: jest.fn(),
  onArchiveSession: jest.fn(),
  onDeleteSession: jest.fn(),
  agents,
  agentId: 'planner',
  agentLoading: false,
  onAgentChange: jest.fn(),
  workingAgentIds: ['planner'],
};

describe('SessionSidebar agent contacts', () => {
  it('新建提供四类单据，侧栏仅列常驻联系人，编排器收进任务页', async () => {
    const newTask = jest.fn();
    (useStudio as jest.Mock).mockReturnValue({
      newTask, tabs: { current: { page: { kind: 'chat' } }, chat: {} },
    });
    try {
      render(<SessionSidebar {...baseProps} agents={[...agents,
        { agentId: 'crew.a', name: '临时助手', isEnabled: true },
        { agentId: 'bound', lifecycle: 'TaskBound', name: '单据助手', isEnabled: true }]} />);
      expect(screen.queryByText('临时助手')).toBeNull();
      expect(screen.queryByText('单据助手')).toBeNull();
      expect(screen.queryByRole('button', { name: '工作流编排器' })).toBeNull();
      expect(screen.getByRole('button', { name: '新建' })).toBeTruthy();
      fireEvent.click(screen.getByRole('button', { name: '更多新建选项' }));
      await screen.findByText('提需求');
      expect(screen.getByText('建任务')).toBeTruthy();
      expect(screen.getByText('记问题')).toBeTruthy();
      fireEvent.click(screen.getByText('报缺陷'));
      expect(newTask).toHaveBeenCalledWith('defect');
    } finally { (useStudio as jest.Mock).mockReset(); }
  });

  it('收起后仍可通过头像直接进入主对话', () => {
    const onAgentChange = jest.fn();
    render(<SessionSidebar {...baseProps} sidebarOpen={false} onAgentChange={onAgentChange} />);
    const contact = screen.getByRole('button', { name: /审查 Agent/ });
    fireEvent.click(within(contact).getByTestId('agent-profile-trigger'));
    expect(onAgentChange).toHaveBeenCalledWith(agents[1].agentId);
    expect(screen.getByRole('button', {name:'展开侧栏'})).toBeTruthy();
  });

  it('从联系人头像打开资料卡和配置，不切换当前对话', async () => {
    const onAgentChange = jest.fn();
    const onEditAgent = jest.fn();
    render(<SessionSidebar {...baseProps} workspaceId="default" onAgentChange={onAgentChange} onEditAgent={onEditAgent} />);
    const contact = screen.getByRole('button', { name: /审查 Agent/ });
    fireEvent.mouseEnter(within(contact).getByTestId('agent-profile-trigger'));
    expect(await screen.findByRole('button', { name: '更换头像' })).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: '修改配置' }));
    expect(onEditAgent).toHaveBeenCalledWith(agents[1]);
    expect(onAgentChange).not.toHaveBeenCalled();
  });

  it('opens agent creation and new task independently', () => {
    const onCreateAgent = jest.fn();
    const onNewSession = jest.fn();
    render(<SessionSidebar {...baseProps} onNewSession={onNewSession} onCreateAgent={onCreateAgent} />);
    fireEvent.click(screen.getByRole('button', { name: '新建智能体' }));
    expect(onCreateAgent).toHaveBeenCalledTimes(1);
    expect(onNewSession).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole('button', { name: '新任务' }));
    expect(onNewSession).toHaveBeenCalledTimes(1);
  });

  it('renders agents as the primary contact list and switches by contact', () => {
    const onAgentChange = jest.fn();
    render(<SessionSidebar {...baseProps} onAgentChange={onAgentChange} />);

    expect(
      screen.getByRole('navigation', { name: '智能体通讯录' }),
    ).toBeTruthy();
    expect(
      screen.getByRole('button', { name: /规划 Agent/ }).getAttribute('title'),
    ).toBeNull();
    expect(screen.getByText('工作中')).toBeTruthy();
    expect(screen.getByRole('button', { name: /渠道会话/ }).getAttribute('aria-expanded')).toBe('false');
    expect(screen.queryByText('收到渠道消息后显示在这里')).toBeNull();
    expect(screen.queryByRole('region', { name: '会话细节' })).toBeNull();
    expect(screen.queryByText('最近会话')).toBeNull();

    fireEvent.click(screen.getByRole('button', { name: /审查 Agent/ }));
    expect(onAgentChange).toHaveBeenCalledWith('reviewer');
  });

  it('keeps session history behind a secondary details toggle', () => {
    render(<SessionSidebar {...baseProps} />);

    const historyToggle = screen.getByRole('button', { name: '查看历史会话' });
    expect(historyToggle.getAttribute('aria-expanded')).toBe('false');
    fireEvent.click(historyToggle);

    const details = screen.getByRole('region', { name: '会话细节' });
    expect(
      screen
        .getByRole('button', { name: '隐藏历史会话' })
        .getAttribute('aria-expanded'),
    ).toBe('true');
    expect(screen.getByText('最近会话')).toBeTruthy();
    expect(within(details).getByText('实现主会话')).toBeTruthy();
  });

  it('exposes channel threads without opening history and selects their isolated session', () => {
    const onSelectSession = jest.fn();
    render(<SessionSidebar {...baseProps} onSelectSession={onSelectSession} groups={[{ label: '今天', items: [
      { sessionId: 'slack-thread', title: 'Slack 频道线程 · 检查构建', timestamp: 2, principalKind: 'channel', principalId: 'T/C/1.0', agentInstanceId: 'reviewer' },
    ] }]} />);
    expect(screen.queryByRole('region', { name: '会话细节' })).toBeNull();
    expect(screen.queryByRole('button', { name: /Slack 频道线程/ })).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: /渠道会话/ }));
    fireEvent.click(screen.getByRole('button', { name: /Slack 频道线程/ }));
    expect(onSelectSession).toHaveBeenCalledWith('slack-thread');
  });

  it('derives concise agent contact statuses', () => {
    expect(getAgentContactStatus(agents[0], true).label).toBe('工作中');
    expect(getAgentContactStatus(agents[1], false).label).toBe('在线');
    expect(getAgentContactStatus(agents[2], false).label).toBe('冻结');
  });

  it('does not turn selected contacts into working status', () => {
    render(<SessionSidebar {...baseProps} workingAgentIds={[]} />);

    expect(
      screen.getByRole('button', { name: '规划 Agent 当前 在线' }),
    ).toBeTruthy();
    expect(screen.queryByText('工作中')).toBeNull();
    expect(screen.queryByText('当前')).toBeNull();
  });

  it('prefers Agent status projection over legacy working ids', () => {
    render(
      <SessionSidebar
        {...baseProps}
        workingAgentIds={[]}
        agentStatuses={{
          planner: { status: 'running', summary: '正在整理日志' },
        }}
      />,
    );

    expect(
      screen.getByRole('button', { name: '规划 Agent 当前 工作中' }),
    ).toBeTruthy();
    expect(screen.getByText('工作中')).toBeTruthy();
    // 角色视角：第二行优先展示最近进展，而不是对每个角色重复「主线会话」
    expect(screen.getByText('正在整理日志')).toBeTruthy();
  });

  it('falls back to the agent description when no recent progress exists', () => {
    render(
      <SessionSidebar
        {...baseProps}
        agents={[
          {
            agentId: 'auditor',
            name: '审批审计员',
            description: '审查高风险操作',
            isEnabled: true,
            isFrozen: false,
          },
        ] as any[]}
        agentId="auditor"
        workingAgentIds={[]}
      />,
    );

    expect(screen.getByText('审查高风险操作')).toBeTruthy();
    expect(screen.queryByText('主线会话')).toBeNull();
  });

  it('keeps the generic subtitle when neither summary nor description exists', () => {
    render(
      <SessionSidebar
        {...baseProps}
        agents={[
          { agentId: 'bare', name: '空白 Agent', isEnabled: true, isFrozen: false },
        ] as any[]}
        agentId="bare"
        workingAgentIds={[]}
      />,
    );

    expect(screen.getByText('默认助手')).toBeTruthy();
  });
});
