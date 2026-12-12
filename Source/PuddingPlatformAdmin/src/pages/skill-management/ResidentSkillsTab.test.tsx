import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import { request } from '@umijs/max';
import ResidentSkillsTab from './ResidentSkillsTab';

jest.mock('@umijs/max', () => ({ request: jest.fn() }));
jest.mock('@/services/platform/api', () => ({
  listWorkspaces: async () => [{ workspaceId: 'space 1', name: '工作区' }],
  listWorkspaceAgents: async () => [{ agentId: 'a', name: '助手' }],
}));

test('星标限定工作区和智能体，保存后能撤销，达到上限后提示', async () => {
  const call = request as jest.Mock;
  call.mockResolvedValueOnce({ limit: 1, skills: [
    { skillId: 'note', name: '笔记', summary: '整理笔记', enabled: true, starred: false },
    { skillId: 'other', name: '归档', summary: '存档', enabled: true, starred: false },
  ] }).mockResolvedValueOnce({ starred: true }).mockResolvedValueOnce({ starred: false });
  render(React.createElement(ResidentSkillsTab));
  fireEvent.click(await screen.findByRole('button', { name: '加星 笔记' }));
  const undo = await screen.findByRole('button', { name: '取消星标 笔记' });
  expect(call).toHaveBeenLastCalledWith('/api/admin/resident-skills/space%201/a/note',
    expect.objectContaining({ method: 'PUT', data: { starred: true } }));
  expect(screen.getByRole('button', { name: '加星 归档' }).hasAttribute('disabled')).toBe(true);
  await waitFor(() => expect(undo.hasAttribute('disabled') || undo.classList.contains('ant-btn-loading')).toBe(false));
  fireEvent.click(undo);
  expect(call).toHaveBeenLastCalledWith('/api/admin/resident-skills/space%201/a/note',
    expect.objectContaining({ method: 'PUT', data: { starred: false } }));
  await waitFor(() => expect(screen.getByRole('button', { name: '加星 归档' }).hasAttribute('disabled')).toBe(false));
});
