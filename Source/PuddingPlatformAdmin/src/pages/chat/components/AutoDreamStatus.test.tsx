import * as React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { request, useModel } from '@umijs/max';
import AutoDreamStatus, { DreamPanel } from './AutoDreamStatus';
jest.mock('@umijs/max', () => ({ request: jest.fn(), useModel: jest.fn() }));
beforeEach(() => {
  (request as jest.Mock).mockReset().mockImplementation(async (url: string) => {
    if (url.endsWith('/status'))
      return { state: 'idle', runCount: 3, waiting: 0, applied: 1 };
    if (url.includes('/runs?'))
      return {
        queue: [
          { jobId: 'job-1', status: 'succeeded', createdAt: 10, retryCount: 1 },
        ],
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
          {
            id: 'run-2',
            trigger: 'periodic',
            mode: 'maintenance',
            state: 'failed',
            startedAt: 5,
            updatedAt: 6,
            scanned: 0,
            applied: 0,
            skipped: 0,
            duplicateCount: 0,
            steps: [{ at: 6, stage: '中断', detail: '模型未及时响应' }],
          },
          {
            id: 'run-3',
            mode: 'catalog',
            state: 'completed',
            startedAt: 1,
            updatedAt: 2,
            scanned: 64,
            applied: 0,
            skipped: 0,
            duplicateCount: 0,
            steps: [],
          },
        ],
      };
    if (url.includes('/plans?'))
      return [{ id: 'plan-1', mode: 'deep', createdAt: 10, changes: [] }];
    if (url.includes('/plans/'))
      return {
        scanned: 42,
        rejected: 0,
        durationMs: 40,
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
  const row = await screen.findByRole('button', { name: /整理已有记忆.*扫描/ });
  expect(screen.queryByText('运行轨迹')).toBeNull();
  fireEvent.click(row);
  expect(await screen.findByText('核对重复')).toBeTruthy();
  expect(await screen.findByText(/已自动写入/)).toBeTruthy();
  expect(screen.queryByText(/待确认|应用建议/)).toBeNull();
  expect(request).toHaveBeenCalledWith(
    '/api/admin/auto-dream/a%20b/me/plans/plan-1',
    expect.anything(),
  );
  fireEvent.click(row);
  expect(screen.queryByText('运行轨迹')).toBeNull();
});
test('筛选时只展示对应记录，并区分编目与日常整理', async () => {
  render(<DreamPanel workspaceId="ws" agentId="me" inline />);
  expect(
    await screen.findByRole('button', {
      name: /图书馆编目.*原文归档 64.*提取结论 0/,
    }),
  ).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: '失败 1' }));
  expect(screen.queryByText('图书馆编目')).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: /日常整理/ }));
  expect(screen.getByText('模型未及时响应')).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: '有写入 1' }));
  expect(screen.queryByText('模型未及时响应')).toBeNull();
  expect(
    screen.getByRole('button', { name: /整理已有记忆.*扫描/ }),
  ).toBeTruthy();
  expect(screen.queryByText('日常整理')).toBeNull();
});
test('宽屏默认显示最近一条，切换和刷新时保留选中记录', async () => {
  const previous = window.ResizeObserver;
  window.ResizeObserver = class {
    constructor(private cb: ResizeObserverCallback) {}
    observe() {
      this.cb([{ contentRect: { width: 1200 } } as ResizeObserverEntry], this);
    }
    unobserve() {}
    disconnect() {}
  };
  try {
    render(<DreamPanel workspaceId="a" agentId="b" inline />);
    expect(await screen.findByText('找到一条同源记录')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: /日常整理/ }));
    expect(screen.queryByText('找到一条同源记录')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: '刷新记录' }));
    await waitFor(() => expect(request).toHaveBeenCalledTimes(5));
    expect(screen.getByText('模型未及时响应')).toBeTruthy();
    expect(screen.getAllByText('运行轨迹')).toHaveLength(1);
  } finally {
    window.ResizeObserver = previous;
  }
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
test('查看变更与重试记录不提交整理任务', async () => {
  render(<DreamPanel workspaceId="ws" agentId="me" inline />);
  fireEvent.click(await screen.findByText('变更记录'));
  expect(await screen.findByText('无变更')).toBeTruthy();
  fireEvent.click(screen.getByText('任务队列'));
  expect(await screen.findByText('重试 1 次')).toBeTruthy();
  expect(screen.queryByText('无变更')).toBeNull();
  expect(request).not.toHaveBeenCalledWith(
    expect.stringMatching(/preview$/),
    expect.anything(),
  );
});
test('列表读取失败后可重试，不把连接异常误报为整理失败', async () => {
  (request as jest.Mock).mockRejectedValueOnce(new Error('offline'));
  render(<DreamPanel workspaceId="ws" agentId="me" inline />);
  expect(await screen.findByText('连接异常')).toBeTruthy();
  expect(screen.queryByText('整理失败')).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: /重\s*试/ }));
  expect(await screen.findByText('空闲')).toBeTruthy();
  expect(screen.getByText('图书馆编目')).toBeTruthy();
});
test('普通用户不展示管理按钮也不读取记录', () => {
  (useModel as jest.Mock).mockReturnValue({
    initialState: { currentUser: { access: 'user' } },
  });
  render(<AutoDreamStatus workspaceId="ws" agentId="me" />);
  expect(screen.queryByRole('button')).toBeNull();
  expect(request).not.toHaveBeenCalled();
});
