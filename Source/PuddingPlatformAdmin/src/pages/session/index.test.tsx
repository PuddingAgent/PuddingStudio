import * as React from 'react';
import { render, fireEvent, screen, waitFor } from '@testing-library/react';
import { history } from '@umijs/max';
import { listSessions } from '@/services/platform/api';
import SessionPage from './index';

const mockOpen = jest.fn();
jest.mock('@/components/GlobalSearch', () => ({
  useSearchScope: () => mockOpen,
}));
jest.mock('@umijs/max', () => ({
  history: { push: jest.fn() },
  useLocation: () => ({ search: '?workspaceId=ws' }),
}));
jest.mock('@/services/platform/api', () => ({
  listWorkspaces: async () => [{ workspaceId: 'ws', name: '设计' }],
  listSessions: jest.fn(),
  listWorkspaceAgents: async () => [{ agentId: 'a', name: '小布' }],
}));
beforeEach(() => {
  (listSessions as jest.Mock).mockReset().mockResolvedValue([
    {
      workspaceId: 'ws',
      sessionId: 's',
      title: '发布检查',
      agentInstanceId: 'a',
      status: 0,
      sessionType: 0,
      lastActiveAt: '2026-12-01T08:00:00Z',
    },
  ]);
});
it('loads the chosen workspace, renders numeric states and opens a conversation', async () => {
  render(<SessionPage />);
  fireEvent.click(await screen.findByRole('button', { name: '发布检查' }));
  expect(listSessions).toHaveBeenCalledWith('ws', expect.anything());
  expect(listSessions).toHaveBeenCalledTimes(1);
  expect(screen.getByText('活跃')).toBeTruthy();
  expect(history.push).toHaveBeenCalledWith(
    '/chat?workspaceId=ws&agentId=a&sessionId=s',
  );
  fireEvent.click(screen.getByText(/搜索消息正文/));
  expect(mockOpen).toHaveBeenCalledWith('history');
  fireEvent.change(screen.getByLabelText('筛选会话'), {
    target: { value: '不存在' },
  });
  fireEvent.click(screen.getByText('清除筛选'));
  await waitFor(() => expect(screen.getByText('发布检查')).toBeTruthy());
  expect(listSessions).toHaveBeenCalledTimes(1);
});
it('offers a retry after a failed request', async () => {
  (listSessions as jest.Mock).mockRejectedValueOnce(new Error('500'));
  render(<SessionPage />);
  fireEvent.click(await screen.findByRole('button', { name: /重\s*试/ }));
  expect(await screen.findByText('发布检查')).toBeTruthy();
});
