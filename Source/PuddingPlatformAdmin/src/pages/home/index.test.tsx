import * as React from 'react';
import {
  act,
  fireEvent,
  render,
  screen,
  waitFor,
} from '@testing-library/react';
import { history } from '@umijs/max';
import { listTaskCatalog, listWorkspaces } from '@/services/platform/api';
import Home from './index';

jest.mock('@umijs/max', () => ({
  Helmet: () => null,
  history: { push: jest.fn(), replace: jest.fn() },
  useLocation: () => ({ search: globalThis.location.search }),
  useModel: () => ({ initialState: {} }),
}));
jest.mock('@/services/platform/api', () => ({
  listWorkspaces: jest.fn(),
  listTaskCatalog: jest.fn(),
}));
jest.mock('@/components/RecoveryMessage', () => ({
  errorContent: () => '读取失败',
}));

const originalFetch = global.fetch;
const probe = jest.fn();
const reply = (status: number, value: string) => ({
  status,
  json: async () => ({ status: value }),
});
const workspace = {
  workspaceId: 'team/a',
  name: '协作组',
  isEnabled: true,
  isFrozen: false,
};

beforeEach(() => {
  jest.clearAllMocks();
  global.fetch = probe.mockReset().mockResolvedValue(reply(200, 'ready'));
  (listWorkspaces as jest.Mock).mockResolvedValue([
    { ...workspace, workspaceId: 'default', isFrozen: true },
    workspace,
  ]);
  (listTaskCatalog as jest.Mock).mockImplementation(async (_, params) => {
    const count = params.onlyPendingForMe ? 3 : 2;
    return {
      isComplete: true,
      items: [{ executionView: { isComplete: true } }],
      nextCursor: 'next',
      counts: {
        all: count,
        active: count,
        ended: 0,
        board: {
          waiting: params.onlyPendingForMe ? count : 0,
          running: params.boardBucket ? count : 0,
          attention: 0,
          ready: 0,
        },
      },
    };
  });
});
afterEach(() => {
  global.fetch = originalFetch;
  jest.restoreAllMocks();
  jest.useRealTimers();
});

test('手机概览保留三个业务指标，横屏后恢复状态卡且不重新请求', async () => {
  const width = jest.replaceProperty(window, 'innerWidth', 375);
  render(<Home />);
  await screen.findByText('Pudding Core · 就绪');
  const overview = screen.getByLabelText('工作台概览');
  expect(overview.children).toHaveLength(3);
  expect(overview.textContent).toMatch(/工作区.*可用工作区.*协作团队/);
  expect(screen.queryByText('Core 状态')).toBeNull();
  width.replaceValue(768);
  fireEvent(window, new Event('resize'));
  expect(overview.children).toHaveLength(4);
  expect(screen.getByText('Core 状态')).toBeTruthy();
  expect(probe).toHaveBeenCalledTimes(1);
  expect(listWorkspaces).toHaveBeenCalledTimes(1);
});

test('首次检查不显示成功，明确就绪后才同步更新状态面板和统计卡', async () => {
  render(<Home />);
  expect(screen.getByText('Pudding Core · 检查中')).toBeTruthy();
  expect(screen.queryByText('就绪')).toBeNull();
  expect(probe).toHaveBeenCalledWith(
    '/health/ready',
    expect.objectContaining({ cache: 'no-store' }),
  );
  expect(await screen.findByText('Pudding Core · 就绪')).toBeTruthy();
  expect(screen.getByText('就绪')).toBeTruthy();
});

test.each([
  [503, 'not_ready', '未就绪'],
  [503, 'ready', '无法确认'],
  [200, 'not_ready', '未就绪'],
  [200, 'unexpected', '无法确认'],
] as const)('响应 %s / %s 时两处均降级，可独立重试', async (status, value, expected) => {
  probe.mockResolvedValueOnce(reply(status, value));
  render(<Home />);
  expect(await screen.findByText('Pudding Core · ' + expected)).toBeTruthy();
  expect(screen.getByText(expected)).toBeTruthy();
  expect(screen.queryByText('就绪')).toBeNull();
  expect(screen.queryByText(/已连接/)).toBeNull();
  fireEvent.click(screen.getByLabelText('重新检查 Core 状态'));
  await screen.findByText('Pudding Core · 就绪');
  expect(listWorkspaces).toHaveBeenCalledTimes(1);
});

test('网络中断、非 JSON 和工作区读取失败时，健康状态分别反映真实结果', async () => {
  probe.mockRejectedValueOnce(new Error('offline')).mockResolvedValueOnce({
    status: 200,
    json: async () => {
      throw new Error('html');
    },
  });
  (listWorkspaces as jest.Mock).mockRejectedValueOnce(new Error('unavailable'));
  render(<Home />);
  await screen.findByText('无法确认');
  expect(screen.getByText('部分首页信息暂时不可用')).toBeTruthy();
  fireEvent.click(screen.getByLabelText('重新检查 Core 状态'));
  await screen.findByText('无法确认');
  fireEvent.click(screen.getByLabelText('重新检查 Core 状态'));
  await screen.findByText('就绪');
  expect(listTaskCatalog).not.toHaveBeenCalled();
});

test('超时中止请求，旧响应不能覆盖降级状态', async () => {
  jest.useFakeTimers();
  let finish!: (response: ReturnType<typeof reply>) => void;
  probe.mockReturnValueOnce(
    new Promise((resolve) => {
      finish = resolve;
    }),
  );
  render(<Home />);
  await act(async () => {
    jest.advanceTimersByTime(5000);
  });
  expect(probe.mock.calls[0][1].signal.aborted).toBe(true);
  await act(async () => {
    finish(reply(200, 'ready'));
  });
  expect(screen.getByText('无法确认')).toBeTruthy();
});

test('页面可见时定期复查，服务降级后不保留上一次成功状态', async () => {
  jest.useFakeTimers();
  const hidden = jest.spyOn(document, 'hidden', 'get').mockReturnValue(false);
  try {
    probe
      .mockResolvedValueOnce(reply(200, 'ready'))
      .mockResolvedValueOnce(reply(503, 'not_ready'));
    const view = render(<Home />);
    await act(async () => {});
    expect(screen.getByText('就绪')).toBeTruthy();
    hidden.mockReturnValue(true);
    await act(async () => {
      jest.advanceTimersByTime(60000);
    });
    expect(probe).toHaveBeenCalledTimes(1);
    hidden.mockReturnValue(false);
    await act(async () => {
      jest.advanceTimersByTime(60000);
    });
    expect(screen.getByText('未就绪')).toBeTruthy();
    expect(screen.queryByText('就绪')).toBeNull();
    view.unmount();
    expect(probe.mock.calls[1][1].signal.aborted).toBe(true);
  } finally {
    hidden.mockRestore();
  }
});

test('两个任务入口均使用可用工作区、服务端总数和独立的初始筛选', async () => {
  render(<Home />);
  // Let the workspace resolve before computing accessible names for the full page.
  await screen.findByText('待我处理');
  fireEvent.click(await screen.findByRole('button', { name: /待我处理\s*3/ }));
  fireEvent.click(await screen.findByRole('button', { name: /执行中\s*2/ }));
  expect(history.push).toHaveBeenNthCalledWith(
    1,
    '/workflows?workspace=team%2Fa',
    { taskEntry: 'pending' },
  );
  expect(history.push).toHaveBeenNthCalledWith(
    2,
    '/workflows?workspace=team%2Fa',
    { taskEntry: 'running' },
  );
  expect(listTaskCatalog).toHaveBeenCalledWith('team/a', {
    scope: 'active',
    onlyPendingForMe: true,
    limit: 1,
  });
  expect(listTaskCatalog).toHaveBeenCalledWith('team/a', {
    scope: 'active',
    boardBucket: 'running',
    limit: 1,
  });
});

test('计数失败和不完整时保留入口，不显示假零', async () => {
  (listTaskCatalog as jest.Mock)
    .mockRejectedValueOnce(new Error('offline'))
    .mockResolvedValueOnce({ isComplete: false, counts: { active: 0 } });
  render(<Home />);
  await waitFor(() => expect(screen.getAllByText('暂不可用')).toHaveLength(2));
  fireEvent.click(screen.getByText('待我处理'));
  expect(history.push).toHaveBeenCalledWith('/workflows?workspace=team%2Fa', {
    taskEntry: 'pending',
  });
});

test('账号没有工作区时可刷新权限，成功后收起空态', async () => {
  (listWorkspaces as jest.Mock).mockResolvedValueOnce([]);
  render(<Home />);
  const empty = await screen.findByTestId('home-zero-workspace-empty');
  expect(empty.textContent).toContain('还没有可用的工作区');
  expect(screen.queryByRole('alert')).toBeNull();
  fireEvent.click(screen.getByText('刷新权限'));
  await screen.findByText('待我处理');
  expect(screen.queryByTestId('home-zero-workspace-empty')).toBeNull();
  expect(listWorkspaces).toHaveBeenCalledTimes(2);
});

test('没有可用工作区时不向冻结工作区发请求', async () => {
  (listWorkspaces as jest.Mock).mockResolvedValue([
    { ...workspace, isFrozen: true },
  ]);
  render(<Home />);
  fireEvent.click(await screen.findByText('选择可用工作区查看任务'));
  expect(history.push).toHaveBeenCalledWith('/workspace');
  expect(listTaskCatalog).not.toHaveBeenCalled();
});

it('首页带工作区参数时先走权限入口，不加载默认工作区', () => {
  window.history.replaceState({}, '', '/?workspaceId=team%2Fa');
  try {
    render(<Home />);
    expect(history.replace).toHaveBeenCalledWith('/welcome?workspaceId=team%2Fa');
    expect(listWorkspaces).not.toHaveBeenCalled();
  } finally {
    window.history.replaceState({}, '', '/');
  }
});
