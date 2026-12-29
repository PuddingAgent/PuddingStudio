import {
  act,
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from '@testing-library/react';
import { request } from '@umijs/max';
import * as React from 'react';
import GitView from './GitView';
import { groupChanges } from './ChangesList';
import { anchorFor, patchModel, fragments } from './patch';
import { languageFromPath } from './MonacoDiff';

jest.mock('@umijs/max', () => ({ request: jest.fn() }));
jest.mock('@monaco-editor/loader', () => ({
  config: jest.fn(),
  init: jest.fn(),
}));
const api = request as jest.Mock;
const wrap = (data: unknown) => ({ rootId: 'r', isRepository: true, data });
const changes = [
  { index: 'M', workingTree: 'M', path: 'src/app.tsx' },
  { index: '.', workingTree: 'D', path: 'src/work/file.cs' },
  { index: '?', workingTree: '?', path: 'docs/new.md' },
];
const sha = 'c'.repeat(40);
function setup(
  options: { write?: boolean; clean?: boolean; github?: () => unknown } = {},
) {
  api.mockImplementation(async (url: string) => {
    if (url.includes('/github/status'))
      return options.github?.() ?? { rootId: 'r', installed: false };
    if (url.includes('/github/issues'))
      return { rootId: 'r', repository: 'org/repo', items: [] };
    if (url.includes('/worktrees'))
      return { ...wrap({ items: [] }), projectPath: 'C:/work/project' };
    if (url.includes('/capabilities')) return wrap({ canWrite: options.write });
    if (url.includes('/status'))
      return wrap({ changes: options.clean ? [] : changes, branch: 'main' });
    if (url.includes('/branches'))
      return wrap({
        items: [
          { name: 'fix/sidebar' },
          { name: 'main', current: true },
          { name: 'fix/search' },
        ],
      });
    if (url.includes('/history'))
      return wrap({
        items: [
          {
            date: '2026-12-01',
            subject: '历史提交',
            commit: sha,
            author: '小雨',
          },
        ],
      });
    if (url.includes('/diff/files'))
      return wrap(
        url.includes('offset=200')
          ? { items: [{ path: 'lib/b.cs', status: 'R' }], truncated: true }
          : { items: [{ path: 'a.ts', status: 'M' }], hasMore: true },
      );
    return wrap({ files: ['src/app.tsx'], kind: 'staged', binary: true });
  });
}
let width = 320;
const measure = () =>
  jest
    .spyOn(HTMLElement.prototype, 'getBoundingClientRect')
    .mockImplementation(() => ({ width, height: 680 }) as DOMRect);
beforeEach(() => {
  width = 320;
  measure();
  api.mockReset();
  setup();
});
afterEach(() => jest.restoreAllMocks());

const online = {
  rootId: 'r',
  installed: true,
  authenticated: true,
  available: true,
  account: 'octo',
  repository: 'org/repo',
};

it('GitHub 微点与列表共用 15 秒状态，超时后按导航重新检测，失败可重试', async () => {
  const now = Date.now();
  const clock = jest.spyOn(Date, 'now').mockReturnValue(now);
  const github = jest.fn().mockResolvedValue(online);
  setup({ github });
  render(<GitView workspaceId="ws" readOnly />);
  const nav = await screen.findByTitle('GitHub · 在线');
  expect(nav.querySelector('[data-online="true"]')).toBeTruthy();
  expect(api.mock.calls.map(([url]) => url)).toEqual([
    '/api/workspaces/ws/git/worktrees',
    '/api/workspaces/ws/git/status?rootId=r',
    '/api/workspaces/ws/github/status?rootId=r',
  ]);
  fireEvent.click(nav);
  expect(await screen.findByText('@octo')).toBeTruthy();
  fireEvent.click(screen.getByLabelText('变更'));
  clock.mockReturnValue(now + 14_999);
  fireEvent.click(nav);
  expect(await screen.findByText('@octo')).toBeTruthy();
  expect(github).toHaveBeenCalledTimes(1);

  github.mockRejectedValueOnce({ response: { status: 403 } });
  clock.mockReturnValue(now + 15_000);
  fireEvent.click(screen.getByLabelText('变更'));
  const offline = await screen.findByTitle('GitHub · 未连接');
  expect(offline.querySelector('[data-online="false"]')).toBeTruthy();
  expect(screen.queryByRole('alert')).toBeNull();
  expect(screen.getByText('file.cs')).toBeTruthy();
  fireEvent.click(offline);
  expect(github).toHaveBeenCalledTimes(2);
  fireEvent.click(await screen.findByText('重新检测'));
  expect(await screen.findByText('@octo')).toBeTruthy();
  expect(screen.getByTitle('GitHub · 在线')).toBeTruthy();
  expect(github).toHaveBeenCalledTimes(3);
});

it('切换工作区会取消旧探测，迟到的在线结果不覆盖新仓库', async () => {
  let finish!: (value: typeof online) => void;
  const github = jest
    .fn()
    .mockReturnValueOnce(
      new Promise((resolve) => {
        finish = resolve;
      }),
    )
    .mockResolvedValue({ ...online, authenticated: false, available: false });
  setup({ github });
  const { rerender } = render(<GitView workspaceId="ws" readOnly />);
  fireEvent.click(await screen.findByTitle('GitHub · 正在检测'));
  expect(github).toHaveBeenCalledTimes(1);
  const first = api.mock.calls.find(([url]) => url.includes('/github/status'));
  rerender(<GitView workspaceId="other" readOnly />);
  await screen.findByTitle('GitHub · 未连接');
  expect(first?.[1].signal.aborted).toBe(true);
  expect(github).toHaveBeenCalledTimes(2);
  await act(async () => finish(online));
  expect(screen.getByTitle('GitHub · 未连接')).toBeTruthy();
  expect(screen.queryByText('@octo')).toBeNull();
});

it.each([
  'light',
  'dark',
])('%s 320px 仅列表、五个导航和一个刷新，支持分组、树视图与预览固定', async (theme) => {
  const open = jest.fn();
  render(
    <div data-pudding-theme={theme} style={{ width: 320 }}>
      <GitView workspaceId="ws" onOpen={open} />
    </div>,
  );
  const nav = await screen.findByRole('navigation', { name: '仓库导航' });
  expect(within(nav).getAllByRole('button')).toHaveLength(5);
  expect(screen.getAllByRole('button', { name: /刷新/ })).toHaveLength(1);
  expect(document.querySelectorAll('.git-group')).toHaveLength(3);
  expect(
    document.querySelector('.git-detail,.ant-select,.ant-spin'),
  ).toBeNull();
  fireEvent.click(screen.getByLabelText('切换到目录树'));
  expect(screen.getByText('work')).toBeTruthy();
  fireEvent.click(screen.getByText('file.cs'));
  expect(open).toHaveBeenCalledWith(
    expect.objectContaining({
      path: 'src/work/file.cs',
      fileStatus: 'D',
      mode: 'unstaged',
      preview: true,
    }),
  );
  fireEvent.doubleClick(screen.getByText('file.cs'));
  expect(open).toHaveBeenLastCalledWith(
    expect.objectContaining({ preview: false }),
  );
  expect(api.mock.calls.some(([url]) => url.includes('/diff'))).toBe(false);
  fireEvent.click(screen.getByText('已暂存的更改'));
  expect(screen.getAllByText('app.tsx')).toHaveLength(1);
  expect(screen.queryByLabelText('提交说明')).toBeNull();
});

it('正常空态不触发告警，提供历史与工作树入口', async () => {
  setup({ clean: true });
  render(<GitView workspaceId="ws" onOpen={jest.fn()} />);
  await screen.findByText(/工作区干净/);
  expect(screen.queryByRole('alert')).toBeNull();
  expect(screen.queryByText(/重试/)).toBeNull();
  expect(screen.getByText('切换工作树')).toBeTruthy();
  fireEvent.click(screen.getByText('查看提交历史'));
  expect(await screen.findByText('历史提交')).toBeTruthy();
});

it('历史分支显示真实名称，弹层脱离窄栏，置顶当前分支并在本地搜索', async () => {
  width = 300;
  const { container } = render(<GitView workspaceId="ws" />);
  fireEvent.click(await screen.findByLabelText('历史'));
  const button = await screen.findByLabelText('筛选历史分支');
  expect(button.textContent).toBe('main');
  expect(button.title).toBe('main');
  fireEvent.click(button);
  const search = await screen.findByRole('combobox', { name: '搜索分支' });
  expect(container.contains(search)).toBe(false);
  expect(document.activeElement).toBe(search);
  const options = () => screen.getAllByRole('option').map((el) => el.title);
  expect(options()).toEqual(['main', 'fix/sidebar', 'fix/search']);
  expect(screen.getByRole('option', { selected: true }).title).toBe('main');
  fireEvent.change(search, { target: { value: ' FIX/SE ' } });
  expect(options()).toEqual(['fix/search']);
  fireEvent.change(search, { target: { value: 'xyz' } });
  expect(screen.queryAllByRole('option')).toHaveLength(0);
  expect(screen.getByText('没有匹配的分支')).toBeTruthy();
  fireEvent.click(screen.getByText('清空搜索'));
  expect(options()).toHaveLength(3);
  expect(document.activeElement).toBe(search);
  fireEvent.keyDown(search, { key: 'Escape' });
  expect(button.getAttribute('aria-expanded')).toBe('false');
  expect(document.activeElement).toBe(button);
  expect(
    api.mock.calls.filter(([url]) => url.includes('/branches')),
  ).toHaveLength(1);
});

it('键盘切换历史分支后清除展开、选中文件、分页锚点和滚动，选回当前分支跟随检出状态', async () => {
  const memory = { current: {} };
  render(<GitView workspaceId="ws" memory={memory} onOpen={jest.fn()} />);
  fireEvent.click(await screen.findByLabelText('历史'));
  fireEvent.click(await screen.findByText('历史提交'));
  fireEvent.click(await screen.findByText('a.ts'));
  const trigger = () => screen.findByLabelText('筛选历史分支');
  const list = (await trigger()).closest('.git-list') as HTMLElement;
  fireEvent.scroll(list, { target: { scrollTop: 24 } });
  expect(memory.current).toMatchObject({
    selected: { path: 'a.ts' },
    expanded: sha,
    historyFrom: sha,
    scroll: 24,
  });
  fireEvent.click(await trigger());
  const search = await screen.findByLabelText('搜索分支');
  fireEvent.keyDown(search, { key: 'ArrowUp' });
  expect(search.getAttribute('aria-activedescendant')).toBe(
    screen.getByTitle('fix/search').id,
  );
  fireEvent.keyDown(search, { key: 'ArrowDown' });
  fireEvent.keyDown(search, { key: 'ArrowDown' });
  fireEvent.keyDown(search, { key: 'Enter' });
  expect((await trigger()).title).toBe('fix/sidebar');
  expect(memory.current).toMatchObject({
    historyBranch: 'fix/sidebar',
    selected: undefined,
    expanded: undefined,
    historyFrom: undefined,
    historyCount: 0,
    manifestCount: 0,
    scroll: 0,
  });
  expect(list.scrollTop).toBe(0);
  expect(screen.queryByText('a.ts')).toBeNull();
  expect(api.mock.calls.map(([url]) => url)).toContain(
    '/api/workspaces/ws/git/history?rootId=r&offset=0&limit=20&branch=fix%2Fsidebar',
  );
  fireEvent.click(await trigger());
  fireEvent.click(await screen.findByRole('option', { name: /main/ }));
  expect((await trigger()).title).toBe('main');
  expect(memory.current).toMatchObject({ historyBranch: undefined });
});

it('历史按需加载文件清单，过滤后的短页按 200 递进，返回时恢复展开与搜索', async () => {
  const memory = { current: {} };
  const open = jest.fn();
  const ui = <GitView workspaceId="ws" onOpen={open} memory={memory} />;
  const { unmount } = render(ui);
  fireEvent.click(await screen.findByLabelText('历史'));
  fireEvent.change(await screen.findByLabelText('搜索提交'), {
    target: { value: '历史' },
  });
  fireEvent.click(await screen.findByText('历史提交'));
  fireEvent.click(await screen.findByText(/加载更多文件/));
  fireEvent.click(await screen.findByText('b.cs'));
  expect(api.mock.calls.at(-1)?.[0]).toBe(
    '/api/workspaces/ws/git/diff/files?rootId=r&kind=commit&to=' +
      sha +
      '&offset=200&limit=200',
  );
  expect(open).toHaveBeenCalledWith(
    expect.objectContaining({
      headCommit: sha,
      path: 'lib/b.cs',
      mode: 'commit',
    }),
  );
  expect(screen.getByText(/文件清单已截断/)).toBeTruthy();
  expect(document.querySelector('.git-detail')).toBeNull();
  unmount();
  render(ui);
  await screen.findByText('b.cs');
  expect((screen.getByLabelText('搜索提交') as HTMLInputElement).value).toBe(
    '历史',
  );
});

it('达到 680px 时在右侧展开，缩窄后移除编辑区', async () => {
  const open = jest.fn();
  let resize = () => {};
  const original = window.ResizeObserver;
  window.ResizeObserver = class {
    constructor(private fn: () => void) {}
    observe(el: HTMLElement) {
      if (el.classList.contains('git-console')) resize = this.fn;
    }
    disconnect() {}
    unobserve() {}
  } as unknown as typeof ResizeObserver;
  try {
    const { unmount } = render(<GitView workspaceId="ws" onOpen={open} />);
    await screen.findAllByText('app.tsx');
    width = 680;
    act(() => resize());
    fireEvent.click(screen.getAllByText('app.tsx')[0]);
    await screen.findByText(/二进制文件/);
    expect(open).not.toHaveBeenCalled();
    fireEvent.click(screen.getByLabelText('在标签页展开'));
    expect(open).toHaveBeenCalledWith(
      expect.objectContaining({ preview: false }),
    );
    width = 679;
    act(() => resize());
    expect(document.querySelector('.git-detail')).toBeNull();
    unmount();
  } finally {
    window.ResizeObserver = original;
  }
});

it('具备写权限才可暂存，变更范围写入请求体', async () => {
  setup({ write: true });
  render(<GitView workspaceId="ws" onOpen={jest.fn()} />);
  fireEvent.click(await screen.findByLabelText('暂存 docs/new.md'));
  await waitFor(() =>
    expect(api).toHaveBeenCalledWith(
      '/api/workspaces/ws/git/stage',
      expect.objectContaining({
        method: 'POST',
        data: { rootId: 'r', paths: ['docs/new.md'] },
      }),
    ),
  );
});

it('冲突文件仅列一次，混合状态分组显示', () => {
  const result = groupChanges([
    ...changes,
    { path: 'conflict', index: 'U', workingTree: 'U' },
  ]);
  expect(result.staged.map((c) => c.status)).toEqual(['M']);
  expect(result.unstaged.map((c) => c.status)).toEqual(['M', 'D', 'U']);
  expect(result.untracked.map((c) => c.status)).toEqual(['?']);
});

it('多片段行号保留原坐标，分隔及跨片段选区无法批注', () => {
  const hunks = fragments(
    '--- a/test\n+++ b/test\n@@ -41,1 +61,1 @@\n-old\n+new\n@@ -90,1 +110,1 @@\n-out\n+in\n',
  );
  const { numbers } = patchModel(hunks, 'modified');
  expect(numbers).toEqual([61, undefined, 110]);
  expect(anchorFor(numbers, 'modified', 1, 3)).toBeUndefined();
  expect(anchorFor(numbers, 'modified', 3, 3)).toEqual({
    side: 'modified',
    start: 110,
    end: 110,
  });
  expect(
    ['a.tsx', 'b.CS', 'docs/readme.md', 'c.unknown'].map(languageFromPath),
  ).toEqual(['typescript', 'csharp', 'markdown', 'plaintext']);
});
