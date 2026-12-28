import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import {
  getWorkspace,
  listWorkspaces,
  listWorkspaceMembersDirect,
  updateWorkspace,
  validateDirectory,
} from '@/services/platform/api';
import { history } from '@umijs/max';
import WorkspaceDetailPage from './index';

jest.mock('@umijs/max', () => ({
  history: { push: jest.fn() },
  useLocation: () => ({ search: '' }),
  useParams: () => ({ id: 'ws-1' }),
  useModel: () => ({ initialState: { currentUser: { userid: 'admin', access: 'admin' } } }),
  useAccess: () => ({ canAdmin: true }),
  request: jest.fn(),
}));

jest.mock('@/services/platform/api', () => ({
  ...jest.requireActual('@/services/platform/api'),
  getWorkspace: jest.fn(),
  listWorkspaces: jest.fn(),
  updateWorkspace: jest.fn(),
  listWorkspaceMembersDirect: jest.fn(),
  validateDirectory: jest.fn(),
  browseDirectories: jest.fn(),
}));

const mockGetWorkspace = getWorkspace as jest.Mock;
const mockUpdateWorkspace = updateWorkspace as jest.Mock;
const mockValidate = validateDirectory as jest.Mock;

const baseWorkspace = {
  id: 1,
  workspaceId: 'ws-1',
  slug: 'ws-1',
  teamId: 'team-1',
  teamName: 'Team',
  name: '项目工作区',
  description: '演示',
  userProfile: '偏好简洁',
  teamAccessPolicy: 'Write',
  companyAccessPolicy: 'None',
  isEnabled: true,
  isFrozen: false,
  memberCount: 1,
  createdAt: '2026-12-18T00:00:00Z',
  projectBasePath: 'D:\\Projects\\demo',
  effectiveWorkspaceRoot: 'D:\\Projects\\demo',
};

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

async function openEditModal() {
  fireEvent.click(await screen.findByRole('button', { name: /编辑设置/ }));
  return (await screen.findByLabelText('项目基路径')) as HTMLInputElement;
}

beforeEach(() => {
  jest.clearAllMocks();
  (listWorkspaces as jest.Mock).mockResolvedValue([baseWorkspace]);
  mockGetWorkspace.mockResolvedValue(baseWorkspace);
  mockUpdateWorkspace.mockResolvedValue(baseWorkspace);
  (listWorkspaceMembersDirect as jest.Mock).mockResolvedValue([]);
  mockValidate.mockResolvedValue(okValidation);
});

it('工作区详情直达当前工作区的全屏任务看板', async () => {
  render(<WorkspaceDetailPage />);
  fireEvent.click(await screen.findByRole('button', { name: /任务看板/ }));
  expect(history.push).toHaveBeenCalledWith('/workflows?workspace=ws-1', { taskEntry: 'board' });
  expect(screen.queryByRole('dialog')).toBeNull();
});

describe('工作区详情页：项目基路径', () => {
  it('概览展示项目基路径；未设置时提示使用系统默认目录', async () => {
    const { unmount } = render(<WorkspaceDetailPage />);
    expect(await screen.findByText('D:\\Projects\\demo')).toBeTruthy();
    unmount();

    mockGetWorkspace.mockResolvedValue({
      ...baseWorkspace,
      projectBasePath: null,
      effectiveWorkspaceRoot: 'D:\\Data\\workspaces\\ws-1',
    });
    render(<WorkspaceDetailPage />);
    expect(await screen.findByText(/未设置，使用系统默认工作区目录/)).toBeTruthy();
  });

  it('编辑表单回填 projectBasePath；未改动保存时原值随请求带回，不会被清空', async () => {
    render(<WorkspaceDetailPage />);
    const input = await openEditModal();
    expect(input.value).toBe('D:\\Projects\\demo');

    fireEvent.click(screen.getByRole('button', { name: /保\s*存/ }));
    await waitFor(() => expect(mockUpdateWorkspace).toHaveBeenCalledTimes(1));
    const [id, req] = mockUpdateWorkspace.mock.calls[0];
    expect(id).toBe('ws-1');
    expect(req.projectBasePath).toBe('D:\\Projects\\demo');
    expect(req.createDirectoryIfMissing).toBe(false);
    expect(req.name).toBe('项目工作区');
  });

  it('用户显式清空路径才发送 null（恢复系统默认目录）', async () => {
    render(<WorkspaceDetailPage />);
    const input = await openEditModal();
    fireEvent.change(input, { target: { value: '' } });
    fireEvent.click(screen.getByRole('button', { name: /保\s*存/ }));
    await waitFor(() => expect(mockUpdateWorkspace).toHaveBeenCalledTimes(1));
    expect(mockUpdateWorkspace.mock.calls[0][1].projectBasePath).toBeNull();
  });

  it('修改为新路径时提交新路径（trim）', async () => {
    mockValidate.mockResolvedValue({ ...okValidation, normalizedPath: 'E:\\work\\next' });
    render(<WorkspaceDetailPage />);
    const input = await openEditModal();
    fireEvent.change(input, { target: { value: '  E:\\work\\next  ' } });
    fireEvent.click(screen.getByRole('button', { name: /保\s*存/ }));
    await waitFor(() => expect(mockUpdateWorkspace).toHaveBeenCalledTimes(1));
    expect(mockUpdateWorkspace.mock.calls[0][1].projectBasePath).toBe('E:\\work\\next');
  });

  it('路径被服务端判定非法时不提交更新', async () => {
    mockValidate.mockResolvedValue({
      ...okValidation,
      isValid: false,
      canCreate: false,
      message: '禁止绑定系统目录',
    });
    render(<WorkspaceDetailPage />);
    const input = await openEditModal();
    fireEvent.change(input, { target: { value: 'C:\\Windows' } });
    fireEvent.click(screen.getByRole('button', { name: /保\s*存/ }));
    await waitFor(() => expect(screen.getAllByText('禁止绑定系统目录').length).toBeGreaterThan(0));
    expect(mockUpdateWorkspace).not.toHaveBeenCalled();
  });
});
