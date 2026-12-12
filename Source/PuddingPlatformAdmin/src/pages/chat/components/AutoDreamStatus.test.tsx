import * as React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { request, useModel } from '@umijs/max';
import AutoDreamStatus, { DreamPanel } from './AutoDreamStatus';

jest.mock('@umijs/max', () => ({ request: jest.fn(), useModel: jest.fn() }));

const summary = { state: 'review', pending: 1, applied: 0, waiting: 0 };
const plan = {
  id: 'plan',
  mode: 'session',
  trigger: 'SessionSwitched',
  createdAt: 1000,
  durationMs: 320,
  scanned: 3,
  rejected: 0,
};
const item = {
  id: 'change',
  kind: 'supersede',
  before: '原先采用 WPF',
  after: '更新为 WinUI',
  title: '桌面技术',
  reason: '用户更正',
  evidence: '已改用 WinUI',
};

beforeEach(() => {
  (request as jest.Mock).mockReset();
});

test('显示状态与原文，确认与撤销都引用同一个计划和条目', async () => {
  const decisions: unknown[] = [];
  (request as jest.Mock).mockImplementation(
    async (url: string, opts: { data?: { action: string } }) => {
      if (url.endsWith('/status')) return summary;
      if (url.includes('plans?'))
        return [{ ...plan, changes: [{ ...item, decisions: [...decisions] }] }];
      decisions.push({ action: opts.data?.action, createdAt: 123 });
      return { result: 'ok' };
    },
  );
  render(<DreamPanel workspaceId="a b" agentId="me" />);
  fireEvent.click(await screen.findByRole('button', { name: /1 条待确认/ }));
  expect(await screen.findByText('原先采用 WPF')).toBeTruthy();
  expect(screen.getByText('更新为 WinUI')).toBeTruthy();
  fireEvent.click(screen.getByText('应用建议'));
  fireEvent.click(await screen.findByRole('button', { name: /撤\s*销/ }));
  await waitFor(() => expect(decisions.length).toBe(2));
  for (const action of ['apply', 'undo']) {
    expect(request).toHaveBeenCalledWith(
      '/api/admin/auto-dream/a%20b/me/plans/plan/changes/change',
      expect.objectContaining({ method: 'POST', data: { action } }),
    );
  }
});

test('切换会话后手动整理只发送所选会话编号', async () => {
  (request as jest.Mock).mockImplementation(async (url: string) =>
    url.endsWith('/status') ? { ...summary, state: 'idle', pending: 0 } : [],
  );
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

test('应用发生冲突时保留原文且允许刷新', async () => {
  (request as jest.Mock).mockImplementation(async (url: string) => {
    if (url.endsWith('/status')) return summary;
    if (url.includes('plans?'))
      return [{ ...plan, changes: [{ ...item, decisions: [] }] }];
    throw { response: { status: 409 } };
  });
  render(<DreamPanel workspaceId="ws" agentId="me" />);
  fireEvent.click(await screen.findByRole('button', { name: /1 条待确认/ }));
  fireEvent.click(await screen.findByText('应用建议'));
  expect(await screen.findByText(/原文已保留/)).toBeTruthy();
  expect(screen.getByText('原先采用 WPF')).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: '刷新整理记录' }));
  await waitFor(() => expect(screen.queryByText(/原文已保留/)).toBeNull());
});

test('后台页面直接显示记录，不需要点击状态栏，也不读取当前会话', async () => {
  (request as jest.Mock).mockImplementation(async (url: string) =>
    url.endsWith('/status')
      ? summary
      : [{ ...plan, changes: [{ ...item, decisions: [] }] }],
  );
  render(<DreamPanel inline workspaceId="ws" agentId="agent" />);
  expect(await screen.findByText('应用建议')).toBeTruthy();
  expect(screen.getByText('更新为 WinUI')).toBeTruthy();
  expect(screen.queryByText('整理当前会话')).toBeNull();
  expect(request).toHaveBeenCalledWith(
    '/api/admin/auto-dream/ws/agent/plans?offset=0',
    expect.anything(),
  );
});
