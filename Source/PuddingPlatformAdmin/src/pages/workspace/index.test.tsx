import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import { createWorkspace, listTeams, validateDirectory } from '@/services/platform/api';
import WorkspacePage from './index';

const mockHistoryPush = jest.fn();
const mockListWorkspaces = jest.fn();
const mockListWorkspaceAgents = jest.fn();

jest.mock('@umijs/max', () => ({
  useModel: () => ({ initialState: { currentUser: { userid: 'admin', access: 'admin' } } }),
  history: {
    push: (...args: unknown[]) => mockHistoryPush(...args),
  },
}));

jest.mock('@/services/platform/api', () => ({
  createWorkspace: jest.fn(),
  deleteWorkspace: jest.fn(),
  listTeams: jest.fn(),
  listWorkspaceAgents: (...args: unknown[]) => mockListWorkspaceAgents(...args),
  listWorkspaces: (...args: unknown[]) => mockListWorkspaces(...args),
  validateDirectory: jest.fn(),
  browseDirectories: jest.fn(),
}));

jest.mock('@/components', () => {
  const actual = jest.requireActual('@/components');
  return {
    ...actual,
    WorkspaceNavigationHeader: () => {
      throw new Error('WorkspacePage must not render WorkspaceNavigationHeader inside AdminLayout');
    },
  };
});

describe('WorkspacePage inside AdminLayout', () => {
  beforeEach(() => {
    mockHistoryPush.mockReset();
    mockListWorkspaces.mockReset();
    mockListWorkspaceAgents.mockReset();

    Object.defineProperty(window, 'matchMedia', {
      writable: true,
      value: jest.fn().mockImplementation((query: string) => ({
        matches: false,
        media: query,
        onchange: null,
        addListener: jest.fn(),
        removeListener: jest.fn(),
        addEventListener: jest.fn(),
        removeEventListener: jest.fn(),
        dispatchEvent: jest.fn(),
      })),
    });

    mockListWorkspaces.mockResolvedValue([
      {
        workspaceId: 'default',
        teamId: 'default-team',
        slug: 'default',
        name: '默认工作区',
        description: '内置工作区',
        isEnabled: true,
        isFrozen: false,
        teamAccessPolicy: 'Write',
        companyAccessPolicy: 'None',
        memberCount: 1,
        createdAt: '2026-12-18T00:00:00Z',
      },
    ]);
    mockListWorkspaceAgents.mockResolvedValue([{ agentId: 'a1' }]);
  });

  it('工作区列表直接标明全公司开放级别及当前账号权限', async () => {
    mockListWorkspaces.mockResolvedValue([{
      workspaceId: 'shared', name: '公共资料', isEnabled: true, teamAccessPolicy: 'Write',
      companyAccessPolicy: 'ReadOnly', companySharingEnabled: true, currentUserAccessLevel: 'Manage',
    }]);
    render(<WorkspacePage />);
    expect(await screen.findByText(/全公司开放 · 只读/)).toBeTruthy();
    expect(screen.getByText(/我的权限 · 可管理/)).toBeTruthy();
    expect(screen.getByText(/团队默认权限为可读写/)).toBeTruthy();
  });

  it('inherits AdminFrame without standalone WorkspaceNavigationHeader or 100vh shell and uses unified workspace terminology', async () => {
    const { container } = render(<WorkspacePage />);

    await waitFor(() => {
      expect(screen.getByText('默认工作区')).toBeTruthy();
    });

    expect(screen.queryByRole('banner')).toBeNull();
    const root = container.querySelector('.pa-workspaces') as HTMLElement | null;
    expect(root).not.toBeNull();
    expect(root?.style.minHeight).not.toBe('100vh');

    expect(screen.getByRole('heading', { name: '工作区' })).toBeTruthy();
    expect(screen.getByRole('button', { name: /新建工作区/ })).toBeTruthy();
    expect(container.textContent).not.toContain('场景');

    fireEvent.click(screen.getByRole('button', { name: '设置 默认工作区' }));
    expect(mockHistoryPush).toHaveBeenCalledWith('/workspace/default');

    fireEvent.click(screen.getByRole('button', { name: '进入 默认工作区 对话' }));
    expect(mockHistoryPush).toHaveBeenCalledWith('/chat?workspaceId=default');
  });
});

describe('WorkspacePage 项目基路径', () => {
  const okValidation = {
    isValid: true,
    normalizedPath: 'D:\\Projects\\demo',
    exists: true,
    created: false,
    canCreate: false,
    isGitRepo: false,
    isWritable: true,
    errorCode: null,
    message: null,
    boundWorkspaceIds: [],
  };

  beforeEach(() => {
    mockHistoryPush.mockReset();
    mockListWorkspaces.mockReset();
    mockListWorkspaceAgents.mockReset();
    (createWorkspace as jest.Mock).mockReset();
    (listTeams as jest.Mock).mockReset();
    (validateDirectory as jest.Mock).mockReset();
    Object.defineProperty(window, 'matchMedia', {
      writable: true,
      value: jest.fn().mockImplementation((query: string) => ({
        matches: false,
        media: query,
        onchange: null,
        addListener: jest.fn(),
        removeListener: jest.fn(),
        addEventListener: jest.fn(),
        removeEventListener: jest.fn(),
        dispatchEvent: jest.fn(),
      })),
    });
    mockListWorkspaces.mockResolvedValue([
      {
        workspaceId: 'default',
        teamId: 'default-team',
        slug: 'default',
        name: '默认工作区',
        isEnabled: true,
        isFrozen: false,
        teamAccessPolicy: 'Write',
        companyAccessPolicy: 'None',
        memberCount: 1,
        createdAt: '2026-12-18T00:00:00Z',
      },
      {
        workspaceId: 'demo',
        teamId: 'default-team',
        slug: 'demo',
        name: '演示项目',
        isEnabled: true,
        isFrozen: false,
        teamAccessPolicy: 'Write',
        companyAccessPolicy: 'None',
        memberCount: 1,
        createdAt: '2026-12-18T00:00:00Z',
        projectBasePath: 'D:\\Projects\\demo',
      },
    ]);
    mockListWorkspaceAgents.mockResolvedValue([]);
    (listTeams as jest.Mock).mockResolvedValue([{ teamId: 'team-1' }]);
    (createWorkspace as jest.Mock).mockResolvedValue({});
    (validateDirectory as jest.Mock).mockResolvedValue(okValidation);
  });

  it('列表展示项目基路径，未配置时显示默认（系统目录）', async () => {
    render(<WorkspacePage />);
    expect(await screen.findByText('D:\\Projects\\demo')).toBeTruthy();
    expect(screen.getByText('默认（系统目录）')).toBeTruthy();
  });

  it('新建弹窗填写路径后提交携带 projectBasePath', async () => {
    render(<WorkspacePage />);
    await screen.findByText('演示项目');
    fireEvent.click(screen.getByRole('button', { name: /新建工作区/ }));
    fireEvent.change(await screen.findByPlaceholderText('例如：默认工作区'), { target: { value: '新项目' } });
    fireEvent.change(screen.getByLabelText('项目基路径'), { target: { value: 'D:\\Projects\\demo' } });
    fireEvent.click(screen.getByRole('button', { name: /创\s*建/ }));
    await waitFor(() => expect(createWorkspace).toHaveBeenCalledTimes(1));
    expect((createWorkspace as jest.Mock).mock.calls[0][0]).toMatchObject({
      name: '新项目',
      projectBasePath: 'D:\\Projects\\demo',
      createDirectoryIfMissing: false,
    });
  });

  it('新建弹窗留空路径时不带 projectBasePath（沿用系统默认目录）', async () => {
    render(<WorkspacePage />);
    await screen.findByText('演示项目');
    fireEvent.click(screen.getByRole('button', { name: /新建工作区/ }));
    fireEvent.change(await screen.findByPlaceholderText('例如：默认工作区'), { target: { value: '普通项目' } });
    fireEvent.click(screen.getByRole('button', { name: /创\s*建/ }));
    await waitFor(() => expect(createWorkspace).toHaveBeenCalledTimes(1));
    const req = (createWorkspace as jest.Mock).mock.calls[0][0];
    expect(req.name).toBe('普通项目');
    expect(req.projectBasePath).toBeUndefined();
    expect(req.createDirectoryIfMissing).toBeUndefined();
    expect(validateDirectory).not.toHaveBeenCalled();
  });
});