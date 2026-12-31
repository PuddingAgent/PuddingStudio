import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { request } from '@umijs/max';
import * as React from 'react';
import { getWorkspace } from '@/services/domains/workspaces';
import ProjectContextDrawer from './ProjectContextDrawer';

jest.mock('@umijs/max', () => ({ request: jest.fn() }));
jest.mock('@/services/domains/workspaces', () => ({ getWorkspace: jest.fn() }));
jest.mock('@/components/GlobalSearch/workspaceSearch', () => ({ findFiles: jest.fn() }));

const data = {
  profile: { version: 4, introduction: '工具项目', sources: [{ path: 'README.md', archived: false }] },
  documents: [{ path: 'README.md', revision: 'sha1', summary: '说明', state: 'active' }],
};

beforeEach(() => {
  jest.clearAllMocks();
  (request as jest.Mock).mockResolvedValue(data);
  (getWorkspace as jest.Mock).mockResolvedValue({ currentUserAccessLevel: 'Manage' });
});

it('passes the current version and archives a binding without deleting it', async () => {
  render(<ProjectContextDrawer workspaceId="team/a" onClose={() => {}} />);
  fireEvent.change(await screen.findByLabelText('当前阶段目标'), { target: { value: '复测' } });
  fireEvent.click(screen.getByRole('button', { name: /归\s*档/ }));
  fireEvent.click(screen.getByText('保存项目资料'));
  await waitFor(() => expect(request).toHaveBeenCalledWith('/api/workspaces/team%2Fa/project-context',
    expect.objectContaining({ method: 'PUT', data: expect.objectContaining({ version: 4, milestone: '复测',
      sources: [{ path: 'README.md', archived: true }] }) })));
  expect(await screen.findByText(/已保存/)).toBeTruthy();
});

it('leaves the editable draft intact on a conflicting update', async () => {
  render(<ProjectContextDrawer workspaceId="ws" onClose={() => {}} />);
  fireEvent.change(await screen.findByLabelText('项目红线'), { target: { value: '禁止推送' } });
  (request as jest.Mock).mockRejectedValueOnce({ response: { status: 409 } });
  fireEvent.click(screen.getByText('保存项目资料'));
  expect(await screen.findByText(/其他人已更新/)).toBeTruthy();
  expect(screen.getByDisplayValue('禁止推送')).toBeTruthy();
});

it('shows the source version but no editing actions to readers', async () => {
  (getWorkspace as jest.Mock).mockResolvedValue({ currentUserAccessLevel: 'ReadOnly' });
  render(<ProjectContextDrawer workspaceId="ws" onClose={() => {}} />);
  expect(await screen.findByText('sha1')).toBeTruthy();
  expect(screen.queryByText('保存项目资料')).toBeNull();
  expect(screen.queryByText('添加文档')).toBeNull();
});
