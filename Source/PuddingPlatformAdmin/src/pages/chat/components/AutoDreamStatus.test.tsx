import * as React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { request, useModel } from '@umijs/max';
import AutoDreamStatus, { DreamPanel } from './AutoDreamStatus';
jest.mock('@umijs/max', () => ({ request: jest.fn(), useModel: jest.fn() }));
beforeEach(() => {
  (request as jest.Mock).mockReset().mockImplementation(async (url: string) => {
    if (url.endsWith('/status'))
      return { state: 'idle', runCount: 1, waiting: 0, applied: 1 };
    if (url.includes('/runs?'))
      return {
        queue: [],
        runs: [
          {
            id: 'run-1',
            planId: 'plan-1',
            trigger: 'idle',
            mode: 'deep',
            state: 'completed',
            startedAt: 10,
            updatedAt: 50,
            scanned: 42,
            applied: 1,
            duplicateCount: 0,
            skipped: 0,
            steps: [{ at: 22, stage: '核对重复', detail: '找到一条同源记录' }],
          },
        ],
      };
    if (url.includes('/plans/'))
      return {
        changes: [
          {
            id: '1',
            kind: 'create',
            title: '桌面技术',
            after: '采用 WinUI',
            decisions: [{ action: 'apply' }],
          },
        ],
      };
    return {};
  });
});
test('整理记录展示轨迹和自动写入结果，没有审批操作', async () => {
  render(<DreamPanel workspaceId="a b" agentId="me" inline />);
  const link = await screen.findByText('查看轨迹');
  fireEvent.click(link.closest('summary')!);
  expect(await screen.findByText('核对重复')).toBeTruthy();
  expect(await screen.findByText(/已自动写入/)).toBeTruthy();
  expect(screen.queryByText(/待确认|应用建议/)).toBeNull();
  expect(request).toHaveBeenCalledWith(
    '/api/admin/auto-dream/a%20b/me/plans/plan-1',
    expect.anything(),
  );
});
test('管理员能在状态栏选择当前会话整理', async () => {
  render(<DreamPanel workspaceId="ws" agentId="me" sessionId="s2" />);
  fireEvent.click(screen.getByRole('button', { name: /自动整理记忆/ }));
  fireEvent.click(await screen.findByText('整理当前会话'));
  await waitFor(() =>
    expect(request).toHaveBeenCalledWith(
      '/api/admin/auto-dream/ws/me/preview',
      expect.objectContaining({ method: 'POST', data: { sessionId: 's2' } }),
    ),
  );
});
test('普通用户不展示管理按钮也不读取记录', () => {
  (useModel as jest.Mock).mockReturnValue({
    initialState: { currentUser: { access: 'user' } },
  });
  render(<AutoDreamStatus workspaceId="ws" agentId="me" />);
  expect(screen.queryByRole('button')).toBeNull();
  expect(request).not.toHaveBeenCalled();
});
