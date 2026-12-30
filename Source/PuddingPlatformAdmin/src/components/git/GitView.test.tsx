import {
  act,
  fireEvent,
  render,
  screen,
  waitFor,
} from '@testing-library/react';
import { request } from '@umijs/max';
import * as React from 'react';
import { GitButton } from './GitButton';
import { GitRead } from './GitRead';
import GitView from './GitView';
import { gitUrl } from './gitApi';
import { filePatches, fragments } from './patch';
import { Branches } from './WorkingTree';
import { HistoryList } from './HistoryList';
import GitDiffTabView from './GitDiffTabView';
type GitDiffPageRequest = import('./gitApi').GitDiffPageRequest;
type Status = import('./gitApi').Status;
type ConsoleMemory = import('./GitNavigation').ConsoleMemory;

jest.mock('@umijs/max', () => ({ request: jest.fn() }));
jest.mock('@monaco-editor/loader', () => ({
  config: jest.fn(),
  init: jest.fn(),
}));

import loader from '@monaco-editor/loader';

const api = request as jest.Mock;
const pane = () => ({
  updateOptions: jest.fn(),
  hasTextFocus: () => true,
  getSelection: () => ({ startLineNumber: 2, endLineNumber: 3, endColumn: 1 }),
  onDidChangeCursorSelection: jest.fn(() => ({ dispose: jest.fn() })),
  onMouseUp: jest.fn((_callback: () => void) => ({ dispose: jest.fn() })),
});
const left = pane(),
  right = pane();
const editor = {
  createModel: jest.fn((value: string) => ({ value, dispose: jest.fn() })),
  createDiffEditor: jest.fn(() => ({
    dispose: jest.fn(),
    setModel: jest.fn(),
    getOriginalEditor: () => left,
    getModifiedEditor: () => right,
  })),
};

const scope = { workspaceId: 'ws', rootId: 'r', worktreeId: 'w' };
const task = {
  taskId: 't',
  title: '测试任务',
  currentGateRunId: 'g2',
  deliveryRevision: 2,
};
const tree = {
  worktreeId: 'w',
  taskId: 't',
  title: '任务一',
  branch: 'feature',
  head: '1234567890',
  occupied: true,
  agentId: '小雨',
  locked: true,
};
const path = 'src/测试 A#.ts';
const patch =
  'diff --git a/test b/test\n--- a/test\n+++ b/test\n@@ -41,3 +62,3 @@\n context\n-old\n+new\n end\n';
const delivery = (revision: number) => ({
  deliveryId: 'g' + revision,
  revision,
  headCommit: 'commit' + revision,
  baseCommit: 'base',
  frozenAt: '2026-12-28T11:00:00Z',
});
const frozen = {
  kind: 'delivery',
  headCommit: 'commit2',
  baseCommit: 'base',
  files: [path],
  patch,
  truncated: false,
};
const wrap = (data: unknown, worktreeId?: string) => ({
  isRepository: true,
  rootId: 'r',
  worktreeId,
  data,
});
const urls = () => api.mock.calls.map((c) => c[0]);
beforeEach(() => {
  jest.clearAllMocks();
  api.mockReset();
  (loader.init as jest.Mock).mockResolvedValue({ editor });
});

it('卡片点击锁定当次交付，重绘不追随新一轮。跨轮对比仅发冻结编号', async () => {
  api.mockImplementation(async (url: string) => {
    if (url.endsWith('/discussion')) return { items: [] };
    if (url.endsWith('/deliveries')) return wrap([3, 2, 1].map(delivery));
    if (url.endsWith('previousDeliveryId=g1'))
      return wrap({
        ...frozen,
        kind: 'delivery-comparison',
        baseCommit: 'commit1',
      });
    return wrap(frozen);
  });
  const open = jest.fn();
  const ui = (id: string) => (
    <div onClick={open}>
      <GitButton workspaceId="ws" task={{ ...task, currentGateRunId: id }} />
    </div>
  );
  const { rerender, unmount } = render(ui('g2'));
  expect(api).not.toHaveBeenCalled();
  fireEvent.click(screen.getByRole('button', { name: '查看改动' }));
  rerender(ui('g3'));
  await waitFor(() => expect(editor.createDiffEditor).toHaveBeenCalledTimes(1));
  expect(urls().slice(0, 2)).toEqual([
    '/api/workspaces/ws/git/tasks/t/deliveries',
    '/api/workspaces/ws/git/tasks/t/deliveries/g2/diff?rootId=r',
  ]);
  expect(editor.createDiffEditor).toHaveBeenCalledWith(
    expect.anything(),
    expect.objectContaining({
      readOnly: true,
      originalEditable: false,
      renderSideBySide: true,
      useInlineViewWhenSpaceIsLimited: true,
      renderSideBySideInlineBreakpoint: 759,
      hideUnchangedRegions: { enabled: true, contextLineCount: 3 },
    }),
  );
  expect(editor.createModel.mock.calls.map((c) => c[0])).toEqual([
    'context\nold\nend',
    'context\nnew\nend',
  ]);
  expect(left.updateOptions.mock.calls[0][0].lineNumbers(2)).toBe('42');
  expect(right.updateOptions.mock.calls[0][0].lineNumbers(2)).toBe('63');
  fireEvent.click(screen.getByText('与上一版对比'));
  await waitFor(() =>
    expect(urls()).toContain(
      '/api/workspaces/ws/git/tasks/t/deliveries/g2/diff?rootId=r&previousDeliveryId=g1',
    ),
  );
  expect(open).not.toHaveBeenCalled();
  expect(
    urls().some((url) => url.includes('worktreeId') || url.includes('status')),
  ).toBe(false);
  unmount();
  expect(
    editor.createDiffEditor.mock.results[0].value.dispose,
  ).toHaveBeenCalled();
  expect(editor.createModel.mock.results[0].value.dispose).toHaveBeenCalled();
});

it('批注保留交付编号、相对路径与旧侧行号。可重读，不带物理路径、派单或提及', async () => {
  const posts: { content: string; commentId: string }[] = [];
  api.mockImplementation(async (url: string, opts) => {
    if (url.endsWith('/deliveries')) return wrap([2, 1].map(delivery));
    if (url.includes('/diff'))
      return wrap({ ...frozen, physicalPaths: ['D:/work/' + path] });
    if (opts.method === 'POST') {
      expect(url).toEqual('/api/workspaces/ws/tasks/t/discussion');
      expect([...opts.data.keys()]).toEqual(['content']);
      const post = { content: opts.data.get('content'), commentId: 'note' };
      posts.push(post);
      return post;
    }
    return { items: posts };
  });
  const view = <GitView workspaceId="ws" task={task} />;
  const { unmount } = render(view);
  await waitFor(() => expect(left.onMouseUp).toHaveBeenCalled());
  expect(screen.getByText('D:/work/' + path)).toBeTruthy();
  act(() => left.onMouseUp.mock.calls[0][0]());
  fireEvent.change(screen.getByLabelText('行级批注'), {
    target: { value: '补测异常' },
  });
  fireEvent.click(screen.getByText('保存到任务讨论'));
  await waitFor(() => expect(posts).toHaveLength(1));
  expect(posts[0].content).toBe(
    '代码批注 · 第 2 轮交付 · ' +
      path +
      '\n交付编号 g2\n基线 第 42 行\n\n补测异常',
  );
  unmount();
  render(<GitView workspaceId="ws" task={task} readOnly />);
  await screen.findByText(/补测异常/);
  expect(screen.queryByLabelText('行级批注')).toBeNull();
});

it('指定快照缺失时不选最近轮次、不读实时内容，显式切换才选择任务工作树', async () => {
  api
    .mockResolvedValueOnce(wrap([delivery(3)]))
    .mockResolvedValueOnce(wrap({ items: [tree] }))
    .mockResolvedValueOnce(wrap({ changes: [] }, 'w'))
    .mockResolvedValueOnce({ rootId: 'r', installed: false });
  render(<GitView workspaceId="ws" task={task} readOnly />);
  await screen.findByText(/本轮暂无/);
  expect(api).toHaveBeenCalledTimes(1);
  fireEvent.click(screen.getByText('查看工作中改动'));
  await screen.findByText(/工作区干净/);
  expect(urls().slice(2)).toEqual([
    '/api/workspaces/ws/git/status?rootId=r&worktreeId=w',
    '/api/workspaces/ws/github/status?rootId=r',
  ]);
  expect(
    screen.getAllByText(/feature · 小雨 · 占用中 · Git 已锁定/).length,
  ).toBeGreaterThan(0);
  expect(document.querySelector('.ant-typography-copy')).toBeNull();
});

it('交付提交不匹配时拒绝展示补丁和批注', async () => {
  api
    .mockResolvedValueOnce(wrap([delivery(2)]))
    .mockResolvedValueOnce(wrap({ ...frozen, headCommit: 'other' }));
  render(<GitView workspaceId="ws" task={task} />);
  await screen.findByText(/无法核对本轮交付版本/);
  expect(editor.createModel).not.toHaveBeenCalled();
  expect(api).toHaveBeenCalledTimes(2);
});

it('项目和变更项只复制授权字段，未跟踪项使用单独的逐文件比较', async () => {
  api
    .mockResolvedValueOnce({
      ...wrap({ items: [] }),
      projectPath: 'D:/project',
    })
    .mockResolvedValueOnce(
      wrap({
        changes: [
          {
            path,
            index: '?',
            workingTree: '?',
            physicalPath: 'D:/project/' + path,
          },
        ],
      }),
    )
    .mockImplementation(async (url: string) =>
      url.includes('/github/status')
        ? { rootId: 'r', installed: false }
        : wrap({
            ...frozen,
            kind: 'untracked',
            physicalPaths: ['D:/project/' + path],
          }),
    );
  function Studio() {
    const [target, open] = React.useState<GitDiffPageRequest>();
    return (
      <>
        <GitView workspaceId="ws" readOnly onOpen={open} />
        {target && <GitDiffTabView target={target} onOpen={open} />}
      </>
    );
  }
  render(<Studio />);
  fireEvent.click(await screen.findByText('测试 A#.ts'));
  await screen.findByText('D:/project/' + path);
  expect(document.querySelectorAll('.ant-typography-copy')).toHaveLength(2);
  expect(urls().at(-1)).toBe(
    '/api/workspaces/ws/git/diff?rootId=r&kind=untracked&path=src%2F%E6%B5%8B%E8%AF%95+A%23.ts',
  );
});

it('跟踪文件按暂存状态切换，路径和工作树始终绑定', async () => {
  api.mockImplementation(async (url: string) =>
    url.includes('/status')
      ? wrap({ changes: [{ path, index: 'M', workingTree: 'M' }] }, 'w')
      : wrap(
          {
            ...frozen,
            kind: new URL(url, location.href).searchParams.get('kind'),
          },
          'w',
        ),
  );
  function Reader() {
    const [target, open] = React.useState<GitDiffPageRequest>({
      ...scope,
      path,
      mode: 'working-tree',
    });
    return <GitDiffTabView target={target} onOpen={open} />;
  }
  render(<Reader />);
  fireEvent.click(await screen.findByLabelText('更多操作'));
  await screen.findByText('全部改动');
  expect(urls().at(-1)).toBe(
    gitUrl(scope, 'diff', { kind: 'working-tree', path }),
  );
  fireEvent.click(screen.getByText('已暂存'));
  await waitFor(() =>
    expect(urls().at(-1)).toBe(gitUrl(scope, 'diff', { kind: 'staged', path })),
  );
  fireEvent.click(await screen.findByLabelText('更多操作'));
  fireEvent.click(await screen.findByText('未暂存'));
  await waitFor(() =>
    expect(urls().at(-1)).toBe(
      gitUrl(scope, 'diff', { kind: 'unstaged', path }),
    ),
  );
});

it('切换范围时延迟响应无法覆盖当前工作树', async () => {
  let finish: (data: unknown) => void = () => {};
  api
    .mockImplementationOnce(
      () =>
        new Promise((resolve) => {
          finish = resolve;
        }),
    )
    .mockResolvedValueOnce(wrap({ changes: [], branch: '新范围' }, 'other'));
  const status = (worktreeId: string) => (
    <GitRead<Status> url={gitUrl({ ...scope, worktreeId }, 'status')}>
      {({ data }) => <span>{data.branch}</span>}
    </GitRead>
  );
  const { rerender } = render(status('w'));
  const signal = api.mock.calls[0][1].signal;
  rerender(status('other'));
  await screen.findByText(/新范围/);
  expect(signal.aborted).toBe(true);
  await act(async () => finish(wrap({ changes: [], branch: '旧范围' }, 'w')));
  expect(screen.queryByText(/旧范围/)).toBeNull();
});

it('历史翻页固定首个提交，单提交和分支对比使用完整提交编号', async () => {
  const first = 'a'.repeat(40),
    last = 'b'.repeat(40);
  const items = Array.from({ length: 20 }, (_, i) => ({
    commit: i ? String(i) : first,
    subject: '更新',
    author: '小雨',
    date: '2026-12-28',
  }));
  api.mockImplementation(async (url: string) => {
    if (url.includes('/branches'))
      return wrap(
        {
          items: [
            { name: 'a', commit: first },
            { name: 'b', commit: last, current: true },
          ],
        },
        'w',
      );
    if (url.includes('/history'))
      return wrap(
        url.includes('offset=20')
          ? { items: [{ ...items[0], commit: last, subject: '第二批' }] }
          : { items, hasMore: true },
        'w',
      );
    if (url.includes('/diff/files'))
      return wrap({ items: [{ path, status: 'M' }] }, 'w');
    return wrap({ ...frozen, kind: 'commit', headCommit: last }, 'w');
  });
  function List({ branches = false }: { branches?: boolean }) {
    const [memory, set] = React.useState<ConsoleMemory>({});
    const [target, open] = React.useState<GitDiffPageRequest>();
    const Component = branches ? Branches : HistoryList;
    return (
      <>
        <Component
          key={target?.path}
          scope={scope}
          memory={memory}
          open={open}
          update={(change) => set((old) => ({ ...old, ...change }))}
        />
        {target && <GitDiffTabView target={target} onOpen={open} />}
      </>
    );
  }
  const { unmount } = render(<List />);
  fireEvent.click(await screen.findByText(/加载更多提交/));
  fireEvent.click(await screen.findByText('第二批'));
  fireEvent.click(await screen.findByText('测试 A#.ts'));
  await waitFor(() =>
    expect(urls()).toContain(
      gitUrl(scope, 'diff', { kind: 'commit', to: last, path }),
    ),
  );
  expect(urls()).toContain(
    gitUrl(scope, 'history', { offset: 20, limit: 20, from: first }),
  );
  // Returning to the list after opening a file keeps the original history head.
  await waitFor(() =>
    expect(urls()).toContain(
      gitUrl(scope, 'history', { offset: 0, limit: 20, from: first }),
    ),
  );
  await screen.findByText('第二批');
  fireEvent.click(screen.getAllByText('更新')[0]);
  await waitFor(() =>
    expect(urls()).toContain(
      gitUrl(scope, 'diff/files', {
        kind: 'commit',
        to: first,
        offset: 0,
        limit: 200,
      }),
    ),
  );
  unmount();
  render(<List branches />);
  fireEvent.click(await screen.findByText('测试 A#.ts'));
  await waitFor(() =>
    expect(urls()).toContain(
      gitUrl(scope, 'diff', { kind: 'range', from: first, to: last, path }),
    ),
  );
});

it('无权限、非仓库以及错误工作树均不显示路径，可重试', async () => {
  api
    .mockRejectedValueOnce({ response: { status: 403 }, message: 'D:/secret' })
    .mockResolvedValueOnce({
      isRepository: false,
      rootId: 'r',
      projectPath: 'D:/secret',
    })
    .mockResolvedValueOnce({ ...wrap([], 'other'), projectPath: 'D:/secret' });
  render(
    <GitRead url={gitUrl(scope, 'status')}>
      {(result) => <span>{result.projectPath}</span>}
    </GitRead>,
  );
  await screen.findByText(/当前账号无法查看仓库/);
  fireEvent.click(screen.getByRole('button', { name: /重\s*试/ }));
  await screen.findByText(/当前项目目录没有/);
  expect(screen.queryByRole('alert')).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: '重新检查' }));
  await screen.findByText(/暂时无法读取仓库/);
  expect(document.body.innerHTML).not.toContain('D:/secret');
});

it('按文件和片段保留真实行号，二进制、截断、行末标记不会伪造行', () => {
  const binary = 'diff --git a/b b/b\nBinary files a/b and b/b differ\n';
  const multi =
    patch + '@@ -123,0 +145,1 @@\n+new\n\\ No newline at end of file\n';
  expect(
    filePatches({ ...frozen, files: ['b', 'test'], patch: binary + multi }),
  ).toEqual([binary, multi]);
  expect(fragments(multi)[1].modified).toEqual({ start: 145, lines: ['new'] });
  expect(fragments(binary)).toEqual([]);
  expect(fragments(patch.slice(0, -10))).toEqual([]);
  expect(
    fragments('--- /dev/null\n+++ b/foo\n@@ -0,0 +1,1 @@\n+one\n')[0].modified
      .lines,
  ).toEqual(['one']);
});
