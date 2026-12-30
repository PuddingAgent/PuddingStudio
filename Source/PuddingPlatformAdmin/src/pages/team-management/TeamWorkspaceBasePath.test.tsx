import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import * as React from 'react';
import { history } from '@umijs/max';
import {
  createTeamWorkspace,
  getTeam,
  listTeams,
  updateWorkspacePerm,
  validateDirectory,
} from '@/services/platform/api';
import TeamManagementPage from './index';

jest.mock('@umijs/max', () => ({
  history: { push: jest.fn() },
  useAccess: () => ({ canAdmin: true }),
  request: jest.fn(),
}));

jest.mock('@/services/platform/api', () => ({
  ...jest.requireActual('@/services/platform/api'),
  listTeams: jest.fn(),
  getTeam: jest.fn(),
  createTeamWorkspace: jest.fn(),
  updateWorkspacePerm: jest.fn(),
  validateDirectory: jest.fn(),
  browseDirectories: jest.fn(),
}));

const workspace = {
  id: 1,
  workspaceId: 'ws-a',
  slug: 'ws-a',
  teamId: 'team-1',
  teamName: '研发组',
  name: '项目 A',
  description: '演示',
  userProfile: '偏好简洁',
  teamAccessPolicy: 'ReadOnly',
  companyAccessPolicy: 'None',
  isEnabled: true,
  isFrozen: false,
  memberCount: 0,
  createdAt: '2026-12-18T00:00:00Z',
  projectBasePath: 'D:\\Projects\\a',
  effectiveWorkspaceRoot: 'D:\\Projects\\a',
};

const okValidation = {
  isValid: true,
  normalizedPath: 'D:\\Projects\\a',
  exists: true,
  created: false,
  canCreate: false,
  isGitRepo: false,
  isWritable: true,
  errorCode: null,
  message: null,
  boundWorkspaceIds: [],
};

async function openWorkspaceTab() {
  fireEvent.click(await screen.findByRole('button', { name: /详\s*情/ }));
  fireEvent.click(await screen.findByRole('tab', { name: /工作区（1）/ }));
}

beforeEach(() => {
  jest.clearAllMocks();
  (listTeams as jest.Mock).mockResolvedValue([
    { teamId: 'team-1', name: '研发组', description: '', isEnabled: true, memberCount: 0, workspaceCount: 1 },
  ]);
  (getTeam as jest.Mock).mockResolvedValue({
    teamId: 'team-1',
    name: '研发组',
    description: '',
    isEnabled: true,
    members: [],
    workspaces: [workspace],
  });
  (updateWorkspacePerm as jest.Mock).mockResolvedValue(workspace);
  (createTeamWorkspace as jest.Mock).mockResolvedValue(workspace);
  (validateDirectory as jest.Mock).mockResolvedValue(okValidation);
});

describe('团队管理 · 工作区抽屉：项目基路径', () => {
  it('成员入口打开工作区的统一角色管理页签', async () => {
    render(<TeamManagementPage />);
    await openWorkspaceTab();
    fireEvent.click(screen.getByRole('button', { name: /^成\s*员$/ }));
    expect(history.push).toHaveBeenCalledWith('/workspace/ws-a?tab=members');
  });

  it('编辑：回填 projectBasePath，未改动保存时随请求带回（并保留 userProfile），不会被清空', async () => {
    render(<TeamManagementPage />);
    await openWorkspaceTab();
    const detail = document.querySelector('.ant-drawer-content-wrapper') as HTMLElement;
    fireEvent.click(within(detail).getByRole('button', { name: /^编\s*辑$/ }));

    const input = (await screen.findByLabelText('项目基路径')) as HTMLInputElement;
    expect(input.value).toBe('D:\\Projects\\a');

    fireEvent.click(screen.getByRole('button', { name: /保\s*存/ }));
    await waitFor(() => expect(updateWorkspacePerm).toHaveBeenCalledTimes(1));
    const [id, req] = (updateWorkspacePerm as jest.Mock).mock.calls[0];
    expect(id).toBe('ws-a');
    expect(req.projectBasePath).toBe('D:\\Projects\\a');
    expect(req.userProfile).toBe('偏好简洁');
    expect(req.name).toBe('项目 A');
  });

  it('新建：填写路径并勾选自动创建 → 请求携带 projectBasePath 与 createDirectoryIfMissing', async () => {
    (validateDirectory as jest.Mock).mockResolvedValue({ ...okValidation, isValid: false, exists: false, canCreate: true });
    render(<TeamManagementPage />);
    await openWorkspaceTab();
    fireEvent.click(screen.getByRole('button', { name: /新建工作区/ }));

    const slug = await screen.findByPlaceholderText('e.g. my-workspace');
    fireEvent.change(slug, { target: { value: 'ws-new' } });
    const nameInput = document.querySelector('input#name') as HTMLInputElement;
    fireEvent.change(nameInput, { target: { value: '新工作区' } });
    fireEvent.change(screen.getByLabelText('项目基路径'), { target: { value: 'D:\\Projects\\new' } });
    fireEvent.click(await screen.findByRole('checkbox', { name: '目录不存在时自动创建' }));

    fireEvent.click(screen.getByRole('button', { name: /保\s*存/ }));
    await waitFor(() => expect(createTeamWorkspace).toHaveBeenCalledTimes(1));
    const [teamId, req] = (createTeamWorkspace as jest.Mock).mock.calls[0];
    expect(teamId).toBe('team-1');
    expect(req).toMatchObject({
      workspaceId: 'ws-new',
      name: '新工作区',
      projectBasePath: 'D:\\Projects\\new',
      createDirectoryIfMissing: true,
    });
  });

  it('新建：留空路径时请求不带 projectBasePath', async () => {
    render(<TeamManagementPage />);
    await openWorkspaceTab();
    fireEvent.click(screen.getByRole('button', { name: /新建工作区/ }));
    fireEvent.change(await screen.findByPlaceholderText('e.g. my-workspace'), { target: { value: 'ws-plain' } });
    fireEvent.change(document.querySelector('input#name') as HTMLInputElement, { target: { value: '普通' } });
    fireEvent.click(screen.getByRole('button', { name: /保\s*存/ }));
    await waitFor(() => expect(createTeamWorkspace).toHaveBeenCalledTimes(1));
    const req = (createTeamWorkspace as jest.Mock).mock.calls[0][1];
    expect(req.projectBasePath).toBeUndefined();
    expect(req.createDirectoryIfMissing).toBeUndefined();
  });
});
