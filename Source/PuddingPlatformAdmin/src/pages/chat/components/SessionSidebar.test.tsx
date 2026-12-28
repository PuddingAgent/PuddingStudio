import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { listAgentFolders, moveAgentToFolder, saveAgentFolder, deleteAgentFolder } from '@/services/platform/api';
import { directoryTree, folderOptions } from './agentDirectoryTree';
import * as React from 'react';
import { useStudio } from '../studio/StudioContext';
import SessionSidebar, { getAgentContactStatus } from './SessionSidebar';

jest.mock('../studio/StudioContext', () => ({ useStudio: jest.fn() }));
jest.mock('@/services/platform/api', () => ({
  ...jest.requireActual('@/services/platform/api'),
  listAgentFolders: jest.fn().mockResolvedValue([]),
  moveAgentToFolder: jest.fn(),
  saveAgentFolder: jest.fn(),
  deleteAgentFolder: jest.fn(),
}));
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

describe('智能体目录', () => {
  const folders = [
    { id: 'one', name: '研发', workspaceId: 'w', sortOrder: 0 },
    { id: 'two', name: '后端', parentId: 'one', workspaceId: 'w', sortOrder: 0 },
    { id: 'three', name: '审核', parentId: 'two', workspaceId: 'w', sortOrder: 0 },
    { id: 'other', name: '运营', workspaceId: 'w', sortOrder: 1 },
  ];
  const props = {
    ...baseProps, workspaceId: 'w', onCreateAgent: jest.fn(), onAgentUpdated: jest.fn(),
    agents: [{ ...agents[0], folderId: 'three' }, agents[1], { ...agents[2], folderId: 'two' }],
  };
  const button = (name: string) => screen.getByRole('button', { name: name.length === 2
    ? new RegExp('^' + name[0] + '\\s*' + name[1] + '$') : name });
  const root = () => screen.findByRole('button', { name: '研发，2 个智能体' });
  const pick = async (label: string) => {
    fireEvent.mouseDown(screen.getByRole('combobox', { name: '上级目录' }));
    fireEvent.click(await screen.findByText(label, { selector: '.ant-select-item-option-content' }));
  };
  beforeEach(() => {
    jest.clearAllMocks();
    localStorage.clear();
    jest.mocked(listAgentFolders).mockResolvedValue(folders);
  });
  afterEach(() => {
    jest.mocked(listAgentFolders).mockResolvedValue([]);
    localStorage.clear();
  });

  it('逐层统计、折叠并记住状态，窄栏仍可点击全部头像，工作区之间隔离', async () => {
    const first = render(<SessionSidebar {...props} />);
    fireEvent.click(await root());
    expect(screen.queryByText('后端')).toBeNull();
    expect(screen.queryByText('规划 Agent')).toBeNull();
    expect(screen.getByText('审查 Agent')).toBeTruthy();
    first.unmount();
    const next = render(<SessionSidebar {...props} />);
    expect((await root()).getAttribute('aria-expanded')).toBe('false');
    next.rerender(<SessionSidebar {...props} sidebarOpen={false} />);
    expect(screen.queryByText('研发')).toBeNull();
    fireEvent.click(button('规划 Agent 当前 工作中'));
    expect(baseProps.onAgentChange).toHaveBeenCalledWith('planner');
    next.rerender(<SessionSidebar {...props} workspaceId="other" />);
    expect((await root()).getAttribute('aria-expanded')).toBe('true');
    expect(button('审核，1 个智能体')).toBeTruthy();
    expect(button('后端，2 个智能体')).toBeTruthy();
  });

  it('从智能体菜单移入三级目录，保存后自动展开祖先并更新计数', async () => {
    function Controlled() {
      const [members, setMembers] = React.useState(props.agents);
      return <SessionSidebar {...props} agents={members} onAgentUpdated={agent =>
        setMembers(items => items.map(a => a.agentId === agent.agentId ? agent : a))} />;
    }
    render(<Controlled />);
    fireEvent.click(await root());
    fireEvent.contextMenu(button('审查 Agent 在线'));
    fireEvent.click(await screen.findByText('移到目录'));
    await pick('研发 / 后端 / 审核');
    fireEvent.click(button('保存'));
    await screen.findByRole('button', { name: '研发，3 个智能体' });
    expect(moveAgentToFolder).toHaveBeenCalledWith('w', 'reviewer', 'three');
    expect(button('审核，2 个智能体')).toBeTruthy();
  });

  it('冻结智能体也可以移回根目录', async () => {
    render(<SessionSidebar {...props} />);
    await root();
    fireEvent.click(button('冻结 Agent 的更多操作'));
    fireEvent.click(await screen.findByText('移到目录'));
    await pick('根目录（未分组）');
    fireEvent.click(button('保存'));
    await waitFor(() => expect(props.onAgentUpdated).toHaveBeenCalledWith({ ...agents[2], folderId: null }));
    expect(moveAgentToFolder).toHaveBeenCalledWith('w', 'frozen', null);
  });

  it('头部加号保留新建智能体，可选上级新建子目录', async () => {
    render(<SessionSidebar {...props} />);
    await root();
    fireEvent.click(button('新建智能体或目录'));
    expect(await screen.findByText('新建智能体')).toBeTruthy();
    expect(screen.getByText('新建目录')).toBeTruthy();
    fireEvent.click(screen.getByText('新建子目录'));
    await pick('研发 / 后端');
    fireEvent.change(screen.getByLabelText('目录名称'), { target: { value: ' 测试 ' } });
    fireEvent.click(button('保存'));
    await waitFor(() => expect(saveAgentFolder).toHaveBeenCalledWith('w', undefined,
      { name: '测试', parentId: 'two', sortOrder: 0 }));
  });

  it('无目录时仍能创建智能体，新增和删除空目录后刷新列表', async () => {
    const empty = { id: 'empty', workspaceId: 'w', name: '资料', sortOrder: 0 };
    jest.mocked(listAgentFolders).mockResolvedValueOnce([]).mockResolvedValueOnce([empty]).mockResolvedValueOnce([]);
    render(<SessionSidebar {...props} agents={agents} />);
    fireEvent.click(button('新建智能体或目录'));
    fireEvent.click(await screen.findByText('新建智能体'));
    expect(props.onCreateAgent).toHaveBeenCalledTimes(1);
    expect(screen.queryByLabelText(/的更多操作/)).toBeNull();
    fireEvent.click(button('新建智能体或目录'));
    fireEvent.click(await screen.findByText('新建目录'));
    fireEvent.change(screen.getByLabelText('目录名称'), { target: { value: '资料' } });
    fireEvent.click(button('保存'));
    fireEvent.click(await screen.findByRole('button', { name: '资料 的目录操作' }));
    expect(saveAgentFolder).toHaveBeenCalledWith('w', undefined, { name: '资料', parentId: null, sortOrder: 0 });
    fireEvent.click(await screen.findByText('删除目录'));
    fireEvent.click(button('删除'));
    await waitFor(() => expect(screen.queryByText('资料')).toBeNull());
    expect(deleteAgentFolder).toHaveBeenCalledWith('w', 'empty');
    expect(screen.getByText('审查 Agent')).toBeTruthy();
  });

  it('移动排除本目录及全部后代，保留原名', async () => {
    render(<SessionSidebar {...props} />);
    await root();
    fireEvent.click(button('研发 的目录操作'));
    fireEvent.click(await screen.findByText('移动目录'));
    await pick('运营');
    expect(screen.queryByText('研发 / 后端 / 审核')).toBeNull();
    fireEvent.click(button('保存'));
    await waitFor(() => expect(saveAgentFolder).toHaveBeenCalledWith('w', 'one',
      { name: '研发', parentId: 'other', sortOrder: 0 }));
  });

  it('重命名只改名称，保留原上级', async () => {
    render(<SessionSidebar {...props} />);
    await root();
    fireEvent.click(button('后端 的目录操作'));
    fireEvent.click(await screen.findByText('重命名'));
    fireEvent.change(screen.getByLabelText('目录名称'), { target: { value: '服务端' } });
    fireEvent.click(button('保存'));
    await waitFor(() => expect(saveAgentFolder).toHaveBeenCalledWith('w', 'two',
      { name: '服务端', parentId: 'one', sortOrder: 0 }));
  });

  it('删除非空目录显示原因并保留原树', async () => {
    jest.mocked(deleteAgentFolder).mockRejectedValueOnce({ response: {
      status: 409, data: { message: '目录不为空，请先移出智能体和子目录。' },
    } });
    render(<SessionSidebar {...props} />);
    await root();
    fireEvent.click(button('研发 的目录操作'));
    fireEvent.click(await screen.findByText('删除目录'));
    fireEvent.click(button('删除'));
    expect((await screen.findByRole('alert')).textContent).toContain('请先移出');
    expect(button('审核，1 个智能体')).toBeTruthy();
  });

  it('只读用户可折叠和查看，不能修改或移动', async () => {
    render(<SessionSidebar {...props} isReadOnlyWorkspace />);
    await root();
    expect(screen.queryByLabelText(/的目录操作/)).toBeNull();
    expect(screen.queryByLabelText(/的更多操作/)).toBeNull();
    expect((button('新建智能体') as HTMLButtonElement).disabled).toBe(true);
    fireEvent.contextMenu(button('审查 Agent 在线'));
    await screen.findByText('置顶');
    expect(screen.queryByText('移到目录')).toBeNull();
  });

  it('加载失败时平铺仍可用，点击重试恢复树', async () => {
    jest.mocked(listAgentFolders).mockRejectedValueOnce(new Error('network'));
    render(<SessionSidebar {...props} />);
    await screen.findByRole('alert');
    expect(button('规划 Agent 当前 工作中')).toBeTruthy();
    fireEvent.click(button('重试'));
    await root();
  });

  it('右键目录与子目录弹出同一组目录菜单', async () => {
    render(<SessionSidebar {...props} />);
    await root();
    fireEvent.contextMenu(button('后端，2 个智能体'));
    fireEvent.click(await screen.findByText('重命名'));
    expect((screen.getByLabelText('目录名称') as HTMLInputElement).value).toBe('后端');
  });

  it('把智能体拖进目录即移动，展开祖先并更新计数', async () => {
    function Controlled() {
      const [members, setMembers] = React.useState(props.agents);
      return <SessionSidebar {...props} agents={members} onAgentUpdated={agent =>
        setMembers(items => items.map(a => a.agentId === agent.agentId ? agent : a))} />;
    }
    render(<Controlled />);
    await root();
    const dataTransfer = { types: [] as string[], setData(type: string) { this.types.push(type); } };
    fireEvent.dragStart(button('审查 Agent 在线'), { dataTransfer });
    fireEvent.dragOver(button('后端，2 个智能体'), { dataTransfer });
    fireEvent.drop(button('后端，2 个智能体'), { dataTransfer });
    await waitFor(() => expect(moveAgentToFolder).toHaveBeenCalledWith('w', 'reviewer', 'two'));
    expect(await screen.findByRole('button', { name: '研发，3 个智能体' })).toBeTruthy();
    expect(button('后端，3 个智能体')).toBeTruthy();
  });

  it('目录可拖入其它目录，拒绝自己或后代，也可拖回根级', async () => {
    render(<SessionSidebar {...props} />);
    await root();
    const dataTransfer = { types: [] as string[], setData(type: string) { this.types.push(type); } };
    fireEvent.dragStart(button('研发，2 个智能体'), { dataTransfer });
    fireEvent.drop(button('审核，1 个智能体'), { dataTransfer });
    fireEvent.drop(button('研发，2 个智能体'), { dataTransfer });
    expect(saveAgentFolder).not.toHaveBeenCalled();
    fireEvent.dragStart(button('研发，2 个智能体'), { dataTransfer });
    fireEvent.drop(button('运营，0 个智能体'), { dataTransfer });
    await waitFor(() => expect(saveAgentFolder).toHaveBeenCalledWith('w', 'one',
      { name: '研发', parentId: 'other', sortOrder: 0 }));
  });

  it('把目录内智能体拖到智能体标题可移出目录', async () => {
    render(<SessionSidebar {...props} />);
    await root();
    const dataTransfer = { types: [] as string[], setData(type: string) { this.types.push(type); } };
    fireEvent.dragStart(button('规划 Agent 当前 工作中'), { dataTransfer });
    const header = button('新建智能体或目录').closest('.ps-section');
    if (!header) throw new Error('未找到智能体分组标题');
    fireEvent.dragOver(header, { dataTransfer });
    fireEvent.drop(header, { dataTransfer });
    await waitFor(() => expect(moveAgentToFolder).toHaveBeenCalledWith('w', 'planner', null));
    expect(props.onAgentUpdated).toHaveBeenCalledWith(
      expect.objectContaining({ agentId: 'planner', folderId: null }));
  });

  it('深树使用迭代遍历，失效归属仍在根级可见', () => {
    const deep = Array.from({ length: 10000 }, (_, i) => ({
      id: String(i), name: String(i), workspaceId: 'w', sortOrder: 0, parentId: i ? String(i - 1) : null,
    }));
    const tree = directoryTree(deep, [{ ...agents[0], folderId: '9999' }, { ...agents[1], folderId: 'gone' }]);
    expect(tree.ordered[0].count).toBe(1);
    expect(tree.ordered[9999].depth).toBe(9999);
    expect(tree.ungrouped[0].agentId).toBe('reviewer');
    expect(folderOptions(tree.ordered, '1')).toEqual([{ label: '0', value: '0' }]);
  });
});

describe('SessionSidebar agent contacts', () => {
  it('任务徽标固定显示工作区未结束数，包括零条', () => {
    const studio = {
      tabs: { current: { page: { kind: 'chat' } }, chat: {} },
      workspaceActiveCount: 45, filteredCounts: { active: 0, ended: 1, all: 1 }, total: 1,
    };
    (useStudio as jest.Mock).mockReturnValue(studio);
    try {
      const view = render(<SessionSidebar {...baseProps} />);
      const badge = () => screen.getByRole('button', { name: '任务' }).querySelector('small')?.textContent;
      expect(badge()).toBe('45');
      studio.workspaceActiveCount = 0;
      view.rerender(<SessionSidebar {...baseProps} />);
      expect(badge()).toBe('0');
    } finally { (useStudio as jest.Mock).mockReset(); }
  });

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

  it('手机选择智能体、历史会话和新建后收起，平板保持展开', () => {
    const original = window.innerWidth;
    const onToggleSidebar = jest.fn();
    try {
      Object.defineProperty(window, 'innerWidth', { configurable: true, value: 767 });
      render(<SessionSidebar {...baseProps} onToggleSidebar={onToggleSidebar} />);
      fireEvent.click(screen.getByRole('button', { name: /审查 Agent/ }));
      fireEvent.click(screen.getByTestId('chat-history-toggle'));
      fireEvent.click(screen.getByTestId('chat-session-session-1'));
      fireEvent.click(screen.getByRole('button', { name: '新任务' }));
      expect(onToggleSidebar).toHaveBeenCalledTimes(3);
      Object.defineProperty(window, 'innerWidth', { configurable: true, value: 768 });
      fireEvent(window, new Event('resize'));
      fireEvent.click(screen.getByRole('button', { name: /审查 Agent/ }));
      expect(onToggleSidebar).toHaveBeenCalledTimes(3);
    } finally {
      Object.defineProperty(window, 'innerWidth', { configurable: true, value: original });
    }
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
