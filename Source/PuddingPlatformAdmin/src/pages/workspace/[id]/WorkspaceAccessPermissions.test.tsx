import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import * as React from 'react';
import { history, request } from '@umijs/max';
import {
  getWorkspace,
  updateWorkspace,
  listWorkspaceMemberCandidates,
  listWorkspaceMembersDirect,
  listWorkspaces,
} from '@/services/platform/api';
import { emitWorkspaceAccessDenied } from '@/utils/workspaceAccessEvents';
import WorkspaceDetailPage from './index';

let mockParamId = 'ws-manage';
let mockAdmin = false;

jest.mock('@umijs/max', () => ({
  history: { push: jest.fn(), replace: jest.fn() },
  useLocation: () => ({ search: '?tab=members' }),
  useParams: () => ({ id: mockParamId }),
  useModel: () => ({
    initialState: {
      currentUser: {
        userid: 'u-manager',
        name: 'ManagerUser',
        access: mockAdmin ? 'admin' : 'user',
      },
    },
    setInitialState: jest.fn(),
  }),
  request: jest.fn(),
}));

jest.mock('@/services/ant-design-pro/api', () => ({
  outLogin: jest.fn().mockResolvedValue({}),
}));

jest.mock('@/services/platform/api', () => ({
  ...jest.requireActual('@/services/platform/api'),
  listWorkspaces: jest.fn(),
  getWorkspace: jest.fn(),
  updateWorkspace: jest.fn(),
  listWorkspaceMembersDirect: jest.fn(),
  listWorkspaceMemberCandidates: jest.fn(),
}));

const manageWorkspace = {
  id: 10,
  workspaceId: 'ws-manage',
  slug: 'ws-manage',
  teamId: 'team-1',
  teamName: '核心团队',
  name: '核心业务空间',
  description: '团队协作',
  teamAccessPolicy: 'Write',
  companyAccessPolicy: 'None',
  currentUserAccessLevel: 'Manage',
  isEnabled: true,
  isFrozen: false,
  memberCount: 1,
  createdAt: '2026-12-10T00:00:00Z',
};

const readOnlyWorkspace = {
  ...manageWorkspace,
  id: 11,
  workspaceId: 'ws-ro',
  slug: 'ws-ro',
  name: '只读审计空间',
  currentUserAccessLevel: 'ReadOnly',
};

describe('WorkspaceDetailPage 权限体验与无权限引导', () => {
  beforeEach(() => {
    jest.clearAllMocks();
    mockParamId = 'ws-manage';
    mockAdmin = false;
    (listWorkspaceMembersDirect as jest.Mock).mockResolvedValue([
      {
        id: 100,
        userId: 'u-member',
        username: 'bob',
        displayName: 'Bob',
        accessLevel: 'Write',
      },
    ]);
    (listWorkspaceMemberCandidates as jest.Mock).mockResolvedValue([
      { userId: 'u-2', username: 'charlie', displayName: 'Charlie' },
    ]);
  });

  it('系统管理员可在工作区选择全公司开放，已有只读配置不会自动开启共享', async () => {
    mockAdmin = true;
    const workspace = { ...manageWorkspace, currentUserAccessLevel: 'Admin', companyAccessPolicy: 'ReadOnly' };
    const shared = { ...workspace, companySharingEnabled: true };
    (listWorkspaces as jest.Mock).mockResolvedValue([workspace]);
    (getWorkspace as jest.Mock).mockResolvedValueOnce(workspace).mockResolvedValue(shared);
    (updateWorkspace as jest.Mock).mockResolvedValue(shared);
    render(<WorkspaceDetailPage />);
    fireEvent.click(await screen.findByRole('button', { name: /修改权限/ }));
    const toggle = await screen.findByRole('switch', { name: '向全公司开放' });
    expect(toggle.getAttribute('aria-checked')).toBe('false');
    fireEvent.click(toggle);
    expect(await screen.findByText('全公司权限')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: /保\s*存/ }));
    await waitFor(() => expect(updateWorkspace).toHaveBeenCalledWith('ws-manage',
      expect.objectContaining({ companySharingEnabled: true, companyAccessPolicy: 'ReadOnly' })));
    expect(await screen.findByText(/全公司开放 · 只读/)).toBeTruthy();
  });

  it('Manage 成员（即使非全局 Admin）可正常编辑工作区配置并管理已有成员', async () => {
    (listWorkspaces as jest.Mock).mockResolvedValue([manageWorkspace]);
    (getWorkspace as jest.Mock).mockResolvedValue(manageWorkspace);

    render(<WorkspaceDetailPage />);

    const editBtn = await screen.findByRole('button', { name: /编辑设置/ });
    expect((editBtn as HTMLButtonElement).disabled).toBe(false);

    const addMemberBtn = await screen.findByRole('button', { name: /添加成员/ });
    expect((addMemberBtn as HTMLButtonElement).disabled).toBe(false);

    const removeBtn = await screen.findByRole('button', { name: /移\s*除/ });
    expect((removeBtn as HTMLButtonElement).disabled).toBe(false);

    expect(screen.getByText(/未向全公司开放/)).toBeTruthy();
    fireEvent.click(addMemberBtn);
    expect(listWorkspaceMemberCandidates).toHaveBeenCalledWith('ws-manage');
    expect(await screen.findByText('添加工作区成员')).toBeTruthy();
  });

  it('主管可从五个角色中选择，调整已有成员时只更新角色', async () => {
    const ws = { ...manageWorkspace, currentUserAccessLevel: 'ReadOnly', currentUserRole: 'manager' };
    (listWorkspaces as jest.Mock).mockResolvedValue([ws]);
    (getWorkspace as jest.Mock).mockResolvedValue(ws);
    render(<WorkspaceDetailPage />);

    fireEvent.click(await screen.findByRole('button', { name: '调整角色' }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByText('开发者')).toBeTruthy();
    fireEvent.mouseDown(within(dialog).getByLabelText('工作区角色'));
    const qa = await screen.findByText('测试 QA');
    for (const name of ['查看者', '反馈者', '开发者', '主管']) {
      expect(screen.getAllByText(name).length).toBeGreaterThan(0);
    }
    fireEvent.click(qa);
    fireEvent.click(within(dialog).getByRole('button', { name: /保\s*存/ }));
    await waitFor(() => expect(request).toHaveBeenCalledWith(
      '/api/workspaces/ws-manage/members/100/role', { method: 'PUT', data: { role: 'qa' } },
    ));
    expect(listWorkspaceMembersDirect).toHaveBeenCalledTimes(2);
    expect(listWorkspaceMemberCandidates).not.toHaveBeenCalled();
  });

  it('添加反馈者时基础权限仍然是只读', async () => {
    (listWorkspaces as jest.Mock).mockResolvedValue([manageWorkspace]);
    (getWorkspace as jest.Mock).mockResolvedValue(manageWorkspace);
    render(<WorkspaceDetailPage />);

    fireEvent.click(await screen.findByRole('button', { name: /添加成员/ }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByText('查看者')).toBeTruthy();
    fireEvent.mouseDown(within(dialog).getByLabelText('用户'));
    fireEvent.click(await screen.findByText('charlie (Charlie)'));
    fireEvent.mouseDown(within(dialog).getByLabelText('工作区角色'));
    fireEvent.click(await screen.findByText('反馈者'));
    fireEvent.click(within(dialog).getByRole('button', { name: /添\s*加/ }));
    await waitFor(() => expect(request).toHaveBeenCalledWith(
      '/api/workspaces/ws-manage/members',
      { method: 'POST', data: { userId: 'u-2', role: 'reporter', accessLevel: 'ReadOnly' } },
    ));
  });

  it('开发者仅能查看成员，显式角色优先于旧权限', async () => {
    const ws = { ...manageWorkspace, currentUserRole: 'developer' };
    (listWorkspaces as jest.Mock).mockResolvedValue([ws]);
    (getWorkspace as jest.Mock).mockResolvedValue(ws);
    (listWorkspaceMembersDirect as jest.Mock).mockResolvedValue([
      { id: 100, userId: 'u-member', username: 'bob', accessLevel: 'ReadOnly', role: 'qa' },
    ]);
    render(<WorkspaceDetailPage />);
    expect(await screen.findByText('测试 QA')).toBeTruthy();
    expect(screen.queryByRole('button', { name: '调整角色' })).toBeNull();
    expect((screen.getByRole('button', { name: /添加成员/ }) as HTMLButtonElement).disabled).toBe(true);
  });

  it('ReadOnly 成员可正常浏览详情与成员列表，但写操作和管理按钮呈只读禁用态', async () => {
    mockParamId = 'ws-ro';
    (listWorkspaces as jest.Mock).mockResolvedValue([readOnlyWorkspace]);
    (getWorkspace as jest.Mock).mockResolvedValue(readOnlyWorkspace);

    render(<WorkspaceDetailPage />);

    expect(
      await screen.findByTestId('workspace-detail-readonly-banner'),
    ).toBeTruthy();
    expect(
      (screen.getByRole('button', { name: /编辑设置/ }) as HTMLButtonElement)
        .disabled,
    ).toBe(true);
    expect(
      (screen.getByRole('button', { name: /MCP 共享/ }) as HTMLButtonElement)
        .disabled,
    ).toBe(true);
    expect(
      (screen.getByRole('button', { name: /添加成员/ }) as HTMLButtonElement)
        .disabled,
    ).toBe(true);
    expect(
      (screen.getByRole('button', { name: /移\s*除/ }) as HTMLButtonElement)
        .disabled,
    ).toBe(true);
  });

  it('详情未提供权限时按列表的 Write 允许写入并禁用成员管理', async () => {
    (listWorkspaces as jest.Mock).mockResolvedValue([{ ...manageWorkspace, currentUserAccessLevel: 'Write' }]);
    (getWorkspace as jest.Mock).mockResolvedValue({ ...manageWorkspace, currentUserAccessLevel: undefined });
    render(<WorkspaceDetailPage />);
    expect((await screen.findByRole('button', { name: /MCP 共享/ }) as HTMLButtonElement).disabled).toBe(false);
    expect((screen.getByRole('button', { name: /编辑设置/ }) as HTMLButtonElement).disabled).toBe(true);
    expect((screen.getByRole('button', { name: /添加成员/ }) as HTMLButtonElement).disabled).toBe(true);
  });

  it('权限被撤回时卸载成员，即使列表尚未更新也只显示其他可用空间', async () => {
    (listWorkspaces as jest.Mock).mockResolvedValue([manageWorkspace, readOnlyWorkspace]);
    (getWorkspace as jest.Mock).mockResolvedValue(manageWorkspace);
    render(<WorkspaceDetailPage />);
    expect(await screen.findByText('bob')).toBeTruthy();
    act(() => { emitWorkspaceAccessDenied({ workspaceId: 'ws-manage' }); });
    expect(await screen.findByTestId('workspace-access-denied')).toBeTruthy();
    expect(screen.queryByText('bob')).toBeNull();
    expect(screen.queryByTestId('accessible-workspace-card-ws-manage')).toBeNull();
    expect(screen.getByTestId('accessible-workspace-card-ws-ro')).toBeTruthy();
    expect(screen.queryByRole('button', { name: /添加成员/ })).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: /进入工作空间/ }));
    expect(history.push).toHaveBeenCalledWith('/workspace/ws-ro');
  });

  it('无权访问目标工作空间时展示 WorkspaceAccessGuard 引导页并支持一键切换', async () => {
    mockParamId = 'forbidden-ws';
    (listWorkspaces as jest.Mock).mockResolvedValue([manageWorkspace]);

    render(<WorkspaceDetailPage />);

    expect(await screen.findByTestId('workspace-access-denied')).toBeTruthy();
    expect(screen.getByText(/无权访问工作空间「forbidden-ws」/)).toBeTruthy();
    expect(screen.getByText('核心业务空间')).toBeTruthy();
    expect(getWorkspace).not.toHaveBeenCalled();

    fireEvent.click(screen.getByRole('button', { name: /进入工作空间/ }));
    await waitFor(() => {
      expect(history.push).toHaveBeenCalledWith('/workspace/ws-manage');
    });
  });
});
