import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import { outLogin } from '@/services/ant-design-pro/api';
import { listWorkspaces } from '@/services/platform/api';
import { emitWorkspaceAccessDenied } from '@/utils/workspaceAccessEvents';
import {
  RECENT_WORKSPACE_VISIT_KEY,
  rememberWorkspaceVisit,
} from '@/utils/workspaceNavigation';
import { WorkspaceAccessGuard } from './index';

const mockHistoryReplace = jest.fn();
const mockSetInitialState = jest.fn();

jest.mock('@umijs/max', () => ({
  history: {
    replace: (...args: unknown[]) => mockHistoryReplace(...args),
  },
  useModel: () => ({
    initialState: {
      currentUser: {
        userid: 'user-alice',
        name: 'Alice',
        access: 'user',
      },
    },
    setInitialState: mockSetInitialState,
  }),
}));

jest.mock('@/services/ant-design-pro/api', () => ({
  outLogin: jest.fn(),
}));

jest.mock('@/services/platform/api', () => ({
  listWorkspaces: jest.fn(),
}));

const wsWrite = {
  id: 1,
  workspaceId: 'ws-dev',
  slug: 'ws-dev',
  teamId: 'team-1',
  teamName: '研发组',
  name: '研发协作空间',
  teamAccessPolicy: 'Write',
  companyAccessPolicy: 'None',
  currentUserAccessLevel: 'Write',
  isEnabled: true,
  isFrozen: false,
  memberCount: 3,
  createdAt: '2026-12-01T00:00:00Z',
};

const wsManage = {
  ...wsWrite,
  id: 2,
  workspaceId: 'ws-ops',
  slug: 'ws-ops',
  teamName: '运维组',
  name: '运维管理空间',
  currentUserAccessLevel: 'Manage',
};

const wsReadOnly = {
  ...wsWrite,
  id: 3,
  workspaceId: 'ws-ro',
  slug: 'ws-ro',
  teamName: '产品组',
  name: '只读观察空间',
  currentUserAccessLevel: 'ReadOnly',
};

describe('WorkspaceAccessGuard', () => {
  afterEach(() => {
    jest.restoreAllMocks();
  });

  it.each(['viewer', 'reporter', 'qa'])('直接进入研发地址时 %s 不挂载研发面板', async currentUserRole => {
    (listWorkspaces as jest.Mock).mockResolvedValue([{ ...wsWrite, currentUserRole }]);
    const child = jest.fn(() => <div>研发面板</div>);
    render(<WorkspaceAccessGuard developmentOnly requestedWorkspaceId="ws-dev">{child}</WorkspaceAccessGuard>);
    await waitFor(() => expect(mockHistoryReplace).toHaveBeenCalledWith('/workspace/ws-dev/feedback'));
    expect(child).not.toHaveBeenCalled();
  });

  it.each([
    ['manager', 'ReadOnly', 'true|true'],
    ['developer', 'Manage', 'true|false'],
    ['qa', 'Write', 'false|false'],
  ])('显式角色 %s 覆盖旧的 %s 等级', async (currentUserRole, currentUserAccessLevel, expected) => {
    (listWorkspaces as jest.Mock).mockResolvedValue([{ ...wsWrite, currentUserAccessLevel, currentUserRole }]);
    render(<WorkspaceAccessGuard requestedWorkspaceId="ws-dev">
      {({ canWrite, canManage }) => <div data-testid="flags">{String(canWrite)}|{String(canManage)}</div>}
    </WorkspaceAccessGuard>);
    expect((await screen.findByTestId('flags')).textContent).toBe(expected);
  });

  it.each([true, false])('手机引导按钮整行可点，平板恢复紧凑布局（无工作区 %s）', async (empty) => {
    const width = jest.replaceProperty(window, 'innerWidth', 375);
    (listWorkspaces as jest.Mock).mockResolvedValue(empty ? [] : [wsWrite]);
    render(
      <WorkspaceAccessGuard requestedWorkspaceId="denied">
        受保护内容
      </WorkspaceAccessGuard>,
    );
    await screen.findByTestId(empty ? 'workspace-access-empty' : 'workspace-access-denied');
    const actions = screen.getAllByRole('button');
    expect(actions).toHaveLength(empty ? 2 : 3);
    for (const button of actions) {
      expect(button.classList.contains('ant-btn-block')).toBe(true);
      expect(button.style.minHeight).toBe('44px');
    }
    width.replaceValue(768);
    fireEvent(window, new Event('resize'));
    for (const button of screen.getAllByRole('button')) {
      expect(button.classList.contains('ant-btn-block')).toBe(false);
    }
    expect(listWorkspaces).toHaveBeenCalledTimes(1);
    expect(screen.queryByText('受保护内容')).toBeNull();
  });

  beforeEach(() => {
    jest.clearAllMocks();
    (listWorkspaces as jest.Mock).mockReset();
    localStorage.clear();
    (outLogin as jest.Mock).mockResolvedValue({});
  });

  it('无权访问目标工作空间但有其他可用工作空间时，清空旧态并展示一键切换引导页', async () => {
    (listWorkspaces as jest.Mock).mockResolvedValue([wsManage, wsWrite, wsReadOnly]);
    const onAccessRevoked = jest.fn();
    const onSelectWorkspace = jest.fn();

    render(
      <WorkspaceAccessGuard
        requestedWorkspaceId="default"
        onAccessRevoked={onAccessRevoked}
        onSelectWorkspace={onSelectWorkspace}
      >
        <div data-testid="protected-content">敏感工作区内容</div>
      </WorkspaceAccessGuard>,
    );

    expect(await screen.findByTestId('workspace-access-denied')).toBeTruthy();
    expect(screen.queryByTestId('protected-content')).toBeNull();
    expect(screen.getByText(/无权访问工作空间「default」/)).toBeTruthy();
    expect(screen.getByText('运维管理空间')).toBeTruthy();
    expect(screen.getByText('可管理')).toBeTruthy();
    expect(screen.getByText('研发协作空间')).toBeTruthy();
    expect(screen.getByText('可读写')).toBeTruthy();
    expect(screen.getByText('只读观察空间')).toBeTruthy();
    expect(screen.getByText('只读')).toBeTruthy();
    expect(onAccessRevoked).toHaveBeenCalledWith(
      expect.objectContaining({ status: 'denied', workspaceId: 'default' }),
    );

    const switchButtons = screen.getAllByRole('button', { name: /进入工作空间/ });
    fireEvent.click(switchButtons[0]);
    expect(onSelectWorkspace).toHaveBeenCalledWith(wsManage);
  });

  it('账号无任何可用工作空间（0个）时展示零权限空态，支持刷新权限与切换账号', async () => {
    (listWorkspaces as jest.Mock)
      .mockResolvedValueOnce([])
      .mockResolvedValueOnce([wsWrite]);
    rememberWorkspaceVisit({ userId: 'user-alice', workspaceId: 'ws-old' });
    localStorage.setItem('pudding_token', 'tok-123');

    render(
      <WorkspaceAccessGuard requestedWorkspaceId="default">
        {({ workspace }) => (
          <div data-testid="allowed-ws">{workspace.name}</div>
        )}
      </WorkspaceAccessGuard>,
    );

    expect(await screen.findByTestId('workspace-access-empty')).toBeTruthy();
    expect(screen.getByText(/当前账号暂无可用的工作空间/)).toBeTruthy();
    expect(screen.getByText(/当前账号：Alice/)).toBeTruthy();
    expect(screen.getByText(/请联系系统管理员/)).toBeTruthy();

    // 点击切换账号清理 token 和 recent visit 并跳转登录页
    fireEvent.click(screen.getByRole('button', { name: /切换账号/ }));
    await waitFor(() => {
      expect(localStorage.getItem('pudding_token')).toBeNull();
      expect(localStorage.getItem(RECENT_WORKSPACE_VISIT_KEY)).toBeNull();
      expect(mockHistoryReplace).toHaveBeenCalledWith('/user/login');
    });

    // 刷新权限后若获得访问权，自动拉取最新列表
    fireEvent.click(screen.getByRole('button', { name: /刷新权限/ }));
    await waitFor(() => {
      expect(listWorkspaces).toHaveBeenCalledTimes(2);
    });
  });

  it('正向放通态：Write / Manage / ReadOnly 透传准确权限标记，Manage 非 Admin 也有 canManage=true', async () => {
    (listWorkspaces as jest.Mock).mockResolvedValue([wsManage, wsReadOnly]);

    const { rerender } = render(
      <WorkspaceAccessGuard requestedWorkspaceId="ws-ops">
        {({ workspace, isReadOnly, canWrite, canManage }) => (
          <div data-testid="ctx">
            {workspace.workspaceId}|{String(isReadOnly)}|{String(canWrite)}|
            {String(canManage)}
          </div>
        )}
      </WorkspaceAccessGuard>,
    );

    expect((await screen.findByTestId('ctx')).textContent).toBe(
      'ws-ops|false|true|true',
    );

    rerender(
      <WorkspaceAccessGuard requestedWorkspaceId="ws-ro">
        {({ workspace, isReadOnly, canWrite, canManage }) => (
          <div data-testid="ctx">
            {workspace.workspaceId}|{String(isReadOnly)}|{String(canWrite)}|
            {String(canManage)}
          </div>
        )}
      </WorkspaceAccessGuard>,
    );

    expect((await screen.findByTestId('ctx')).textContent).toBe(
      'ws-ro|true|false|false',
    );
  });

  it('切换账号时先卸载前一账号的内容，再校验新账号权限', async () => {
    (listWorkspaces as jest.Mock)
      .mockResolvedValueOnce([wsWrite])
      .mockResolvedValueOnce([]);
    const page = (userid: string) => (
      <WorkspaceAccessGuard currentUser={{ userid }} requestedWorkspaceId="ws-dev">
        <div data-testid="private-content" />
      </WorkspaceAccessGuard>
    );
    const { rerender } = render(page('alice'));
    expect(await screen.findByTestId('private-content')).toBeTruthy();
    rerender(page('bob'));
    expect(screen.queryByTestId('private-content')).toBeNull();
    expect(await screen.findByTestId('workspace-access-empty')).toBeTruthy();
  });

  it('运行时捕获 403 workspace_access_denied 后立即卸载子内容、清空旧态并切入引导页', async () => {
    rememberWorkspaceVisit({ userId: 'user-alice', workspaceId: 'ws-dev', agentId: 'a' });
    (listWorkspaces as jest.Mock)
      .mockResolvedValueOnce([wsWrite, wsManage])
      .mockResolvedValueOnce([wsManage]);
    const onAccessRevoked = jest.fn();

    render(
      <WorkspaceAccessGuard
        requestedWorkspaceId="ws-dev"
        onAccessRevoked={onAccessRevoked}
      >
        <div data-testid="live-chat">正常对话界面</div>
      </WorkspaceAccessGuard>,
    );

    expect(await screen.findByTestId('live-chat')).toBeTruthy();

    act(() => {
      emitWorkspaceAccessDenied({ workspaceId: 'ws-dev' });
      emitWorkspaceAccessDenied({
        workspaceId: 'ws-dev',
        message: '管理员已撤销您对该工作空间的访问权限',
      });
    });

    expect(await screen.findByTestId('workspace-access-denied')).toBeTruthy();
    expect(screen.queryByTestId('live-chat')).toBeNull();
    expect(listWorkspaces).toHaveBeenCalledTimes(2);
    expect(localStorage.getItem(RECENT_WORKSPACE_VISIT_KEY)).toBeNull();
    expect(
      screen.getByText('管理员已撤销您对该工作空间的访问权限'),
    ).toBeTruthy();
    expect(onAccessRevoked).toHaveBeenCalledWith(
      expect.objectContaining({ status: 'denied', workspaceId: 'ws-dev' }),
    );
  });
});
