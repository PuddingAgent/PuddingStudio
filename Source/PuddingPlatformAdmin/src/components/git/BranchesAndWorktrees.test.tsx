import {
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from '@testing-library/react';
import { history, request } from '@umijs/max';
import * as React from 'react';
import GitView from './GitView';

type WorktreeOverview = import('./gitApi').WorktreeOverview;

jest.mock('@umijs/max', () => ({
  request: jest.fn(),
  history: { push: jest.fn() },
}));
jest.mock('@monaco-editor/loader', () => ({
  config: jest.fn(),
  init: jest.fn(),
}));

const api = request as jest.Mock;
const push = history.push as jest.Mock;
const wrap = (data: unknown) => ({ rootId: 'r', isRepository: true, data });

const shaMain = 'a'.repeat(40);
const shaFeat = 'b'.repeat(40);
const shaMerged = 'c'.repeat(40);

const defaultBranches = [
  {
    name: 'feat/demo',
    commit: shaFeat,
    current: false,
    isProtected: false,
    worktreeId: 'wt-task-1',
  },
  {
    name: 'master',
    commit: shaMain,
    current: true,
    isProtected: true,
    upstream: 'origin/master',
    ahead: 2,
    behind: 0,
  },
  {
    name: 'fix/old-merged',
    commit: shaMerged,
    current: false,
    isProtected: false,
  },
];

const defaultRemotes = [
  {
    name: 'origin',
    fetchUrl: 'https://github.com/pudding/agent.git',
    pushUrl: 'https://github.com/pudding/agent.git',
    gitHubRepository: 'pudding/agent',
    isDefaultGitHub: true,
  },
  {
    name: 'mirror',
    fetchUrl: '[redacted]',
    pushUrl: null,
    gitHubRepository: null,
    isDefaultGitHub: false,
  },
];

const defaultWorktrees: WorktreeOverview[] = [
  {
    worktreeId: 'wt-main',
    name: '主工作树',
    kind: 'main',
    isMain: true,
    branch: 'master',
    head: shaMain,
    detached: false,
    locked: false,
    prunable: false,
    lifecycleState: 'active',
    statusCategory: 'permanent',
    reclaimable: false,
    occupied: false,
    dirty: false,
    dirtyCount: 0,
    ignoredCount: 0,
    hasNestedRepository: false,
    mergedIntoDefault: true,
    registrationState: 'main',
    protectReasons: ['main_worktree'],
    protectDetails: [
      { code: 'main_worktree', message: '主工作树受永久保护，禁止移除。' },
    ],
    worktreePath: 'D:/Code/Pudding',
  },
  {
    worktreeId: 'wt-task-1',
    name: '#486_07',
    kind: 'task_managed',
    isMain: false,
    branch: 'feat/demo',
    head: shaFeat,
    detached: false,
    locked: false,
    prunable: false,
    lifecycleState: 'dirty',
    statusCategory: 'in_use',
    reclaimable: false,
    occupied: true,
    dirty: true,
    dirtyCount: 3,
    ignoredCount: 0,
    hasNestedRepository: false,
    mergedIntoDefault: false,
    taskId: 'task-486-07',
    taskDisplayKey: '#486_07',
    title: '前端分支与工作树管理',
    agentId: 'agent-1',
    registrationState: 'task_managed',
    protectReasons: ['worktree_occupied', 'worktree_dirty'],
    protectDetails: [
      {
        code: 'worktree_occupied',
        message: '任务正在使用此工作树。',
      },
      {
        code: 'worktree_dirty',
        message: '存在 3 处未提交改动。',
      },
    ],
    worktreePath: 'D:/Data/wt/task-1',
  },
  {
    worktreeId: 'wt-reg-active',
    name: 'wt-verify',
    kind: 'registered',
    isMain: false,
    branch: 'fix/old-merged',
    head: shaMerged,
    detached: false,
    locked: false,
    prunable: false,
    lifecycleState: 'active',
    statusCategory: 'protected',
    reclaimable: false,
    occupied: true,
    dirty: false,
    dirtyCount: 0,
    ignoredCount: 0,
    hasNestedRepository: false,
    mergedIntoDefault: true,
    purpose: '验收测试',
    registrationState: 'active',
    protectReasons: ['worktree_occupied'],
    protectDetails: [
      {
        code: 'worktree_occupied',
        message: '该登记工作树仍处于活跃使用中，请先标记释放。',
      },
    ],
  },
  {
    worktreeId: 'wt-reclaim-1',
    name: 'wt-done',
    kind: 'registered',
    isMain: false,
    branch: 'fix/old-merged',
    head: shaMerged,
    detached: false,
    locked: false,
    prunable: false,
    lifecycleState: 'reclaimable',
    statusCategory: 'reclaimable',
    reclaimable: true,
    occupied: false,
    dirty: false,
    dirtyCount: 0,
    ignoredCount: 0,
    hasNestedRepository: false,
    mergedIntoDefault: true,
    registrationState: 'finished',
    estimatedBytes: 2048 * 1024,
    protectReasons: [],
    protectDetails: [],
  },
];

function setupMocks(options: {
  inventory?: WorktreeOverview[] | ((url: string) => Promise<unknown>);
  canWrite?: boolean;
  canManage?: boolean;
  switchErrorCode?: string;
  remotePostErrorCode?: string;
} = {}) {
  api.mockImplementation(
    async (url: string, init?: { method?: string; data?: unknown }) => {
      const method = (init?.method ?? 'GET').toUpperCase();
      if (url.includes('/github/status'))
        return { installed: false, rootId: 'r' };
      if (url.includes('/capabilities')) {
        return wrap({
          canRead: true,
          canViewPhysicalPath: true,
          canWrite: !!options.canWrite,
          canManage: !!options.canManage,
        });
      }
      if (url.includes('/git/status') && url.includes('worktreeId=wt-task-1')) {
        return {
          ...wrap({
            branch: 'feat/demo',
            head: shaFeat,
            changes: [{ index: '.', workingTree: 'M', path: 'src/task.ts' }],
            truncated: false,
          }),
          worktreeId: 'wt-task-1',
        };
      }
      if (url.includes('/git/status')) {
        return wrap({
          branch: 'master',
          head: shaMain,
          changes: [{ index: '.', workingTree: 'M', path: 'src/a.ts' }],
          truncated: false,
        });
      }
      if (url.includes('/worktrees/reclaim/preview') && method === 'POST') {
        return wrap({
          items: [
            {
              ...defaultWorktrees[3],
              confirmToken: 'tok-reclaim-123',
            },
            defaultWorktrees[0],
            defaultWorktrees[1],
          ],
          reclaimableCount: 1,
          blockedCount: 2,
          totalEstimatedBytes: 2048 * 1024,
          expiresAtUtc: '2026-12-29T12:00:00Z',
        });
      }
      if (url.includes('/worktrees/') && url.includes('/release') && method === 'POST') {
        return wrap({
          ...defaultWorktrees[2],
          registrationState: 'finished',
          reclaimable: true,
        });
      }
      if (url.includes('/worktrees/') && method === 'DELETE') {
        return wrap({
          removed: true,
          worktreeId: 'wt-reclaim-1',
          branch: 'fix/old-merged',
          branchPreserved: true,
        });
      }
      if (url.includes('/worktrees') && method === 'POST') {
        return wrap(defaultWorktrees[2]);
      }
      if (url.includes('/worktrees') && url.includes('scope=all')) {
        if (typeof options.inventory === 'function') return options.inventory(url);
        return wrap({
          items: options.inventory ?? defaultWorktrees,
          truncated: false,
          scope: 'all',
          defaultBranch: 'master',
        });
      }
      if (url.includes('/worktrees')) {
        return {
          ...wrap({
            items: [
              {
                worktreeId: 'wt-task-1',
                taskId: 'task-486-07',
                title: '前端分支与工作树管理',
                branch: 'feat/demo',
                head: shaFeat,
                occupied: true,
                locked: false,
              },
            ],
          }),
          projectPath: 'D:/Code/Pudding',
        };
      }
      if (url.includes('/branches/switch') && method === 'POST') {
        if (options.switchErrorCode) {
          throw { response: { status: 409, data: { code: options.switchErrorCode } } };
        }
        return wrap({ branch: 'fix/old-merged' });
      }
      if (url.includes('/branches') && method === 'POST') {
        return wrap({ branch: 'feat/new-branch' });
      }
      if (url.includes('/branches/') && method === 'DELETE') {
        return wrap({ branch: 'master' });
      }
      if (url.includes('/branches')) {
        return wrap({
          items: defaultBranches,
          truncated: false,
          hasMore: false,
        });
      }
      if (url.includes('/diff/files')) {
        return wrap({
          baseCommit: shaFeat,
          headCommit: shaMain,
          totalFiles: 2,
          items: [
            {
              path: 'src/components/git/BranchesAndRemotes.tsx',
              status: 'A',
              additions: 120,
              deletions: 0,
            },
            {
              path: 'src/components/git/gitApi.ts',
              status: 'M',
              additions: 18,
              deletions: 4,
            },
          ],
          truncated: false,
          hasMore: false,
        });
      }
      if (url.includes('/remotes') && method === 'POST') {
        if (options.remotePostErrorCode) {
          throw {
            response: {
              status: 400,
              data: { code: options.remotePostErrorCode },
            },
          };
        }
        return wrap({ refreshRequired: true });
      }
      if (url.includes('/remotes') && method === 'PATCH') {
        return wrap({ refreshRequired: true });
      }
      if (url.includes('/remotes') && method === 'DELETE') {
        return wrap({ refreshRequired: true });
      }
      if (url.includes('/remotes')) {
        return wrap({
          items: defaultRemotes,
          truncated: false,
          hasMore: false,
        });
      }
      return wrap({});
    },
  );
}

beforeEach(() => {
  jest
    .spyOn(HTMLElement.prototype, 'getBoundingClientRect')
    .mockImplementation(() => ({ width: 320, height: 680 }) as DOMRect);
  api.mockReset();
  push.mockReset();
});

afterEach(() => jest.restoreAllMocks());

describe('权限收敛（/capabilities）', () => {
  it('只读账号隐藏所有分支/远程/工作树写与管理入口，但可进行只读浏览和分支对比', async () => {
    setupMocks({ canWrite: false, canManage: false });
    const open = jest.fn();
    render(<GitView workspaceId="ws" onOpen={open} />);

    fireEvent.click(await screen.findByLabelText('分支与远程'));
    const currentCard = await screen.findByTestId('current-branch-card');
    expect(within(currentCard).getByText('master')).toBeTruthy();

    expect(screen.queryByLabelText('新建分支')).toBeNull();
    expect(screen.queryByLabelText(/切换分支/)).toBeNull();
    expect(screen.queryByLabelText(/删除分支/)).toBeNull();

    // 远程子页无增改删入口
    fireEvent.click(screen.getByRole('tab', { name: '远程仓库' }));
    await screen.findByText('origin');
    expect(screen.queryByLabelText('添加远程仓库')).toBeNull();
    expect(screen.queryByLabelText(/编辑远程/)).toBeNull();
    expect(screen.queryByLabelText(/删除远程/)).toBeNull();

    // 工作树分区无新建/释放/回收入口
    fireEvent.click(screen.getByLabelText('工作树'));
    await screen.findByText('主工作树');
    expect(screen.queryByLabelText('新建工作树')).toBeNull();
    expect(screen.queryByLabelText('打开回收预演')).toBeNull();
    expect(screen.queryByLabelText(/移除工作树/)).toBeNull();
    expect(screen.queryByLabelText(/标记释放/)).toBeNull();
  });

  it('普通写权限账号可见新建与切换分支，但隐藏删除分支、远程管理与工作树管理入口', async () => {
    setupMocks({ canWrite: true, canManage: false });
    render(<GitView workspaceId="ws" onOpen={jest.fn()} />);

    fireEvent.click(await screen.findByLabelText('分支与远程'));
    await screen.findByTestId('current-branch-card');

    expect(screen.getByLabelText('新建分支')).toBeTruthy();
    expect(screen.getByLabelText('切换分支 fix/old-merged')).toBeTruthy();
    expect(screen.queryByLabelText(/删除分支/)).toBeNull();

    fireEvent.click(screen.getByRole('tab', { name: '远程仓库' }));
    await screen.findByText('origin');
    expect(screen.queryByLabelText('添加远程仓库')).toBeNull();

    fireEvent.click(screen.getByLabelText('工作树'));
    await screen.findByText('主工作树');
    expect(screen.queryByLabelText('新建工作树')).toBeNull();
    expect(screen.queryByLabelText('打开回收预演')).toBeNull();
  });
});

describe('BranchesAndRemotes 分支与远程分区', () => {
  it('顶栏复制完整提交编号不跳转，点击分支胶囊总是打开本地分支', async () => {
    setupMocks();
    render(<GitView workspaceId="ws" readOnly />);
    fireEvent.click(await screen.findByLabelText('分支与远程'));
    fireEvent.click(screen.getByRole('tab', { name: '远程仓库' }));
    fireEvent.click(screen.getByLabelText('变更'));
    const original = document.execCommand;
    let copied = '';
    document.execCommand = (command) => {
      if (command === 'copy')
        copied = document.getSelection()?.toString() ?? '';
      return true;
    };
    try {
      fireEvent.click(screen.getByLabelText('复制完整提交编号'));
      expect(copied).toBe(shaMain);
      expect(screen.getByLabelText('变更').getAttribute('aria-current')).toBe(
        'true',
      );
    } finally {
      document.execCommand = original;
    }
    fireEvent.click(screen.getByLabelText('查看本地分支 master'));
    expect(await screen.findByText('当前分支')).toBeTruthy();
    expect(
      screen.getByRole('tab', { name: '本地分支', selected: true }),
    ).toBeTruthy();
  });

  it('当前分支置顶高亮；支持新建分支、切换分支、脏树中文提示与安全删除', async () => {
    setupMocks({ canWrite: true, canManage: true, switchErrorCode: 'worktree_dirty' });
    render(<GitView workspaceId="ws" onOpen={jest.fn()} />);

    fireEvent.click(await screen.findByLabelText('分支与远程'));
    const currentCard = await screen.findByTestId('current-branch-card');
    expect(within(currentCard).getByText('master')).toBeTruthy();
    expect(within(currentCard).getByText('当前分支')).toBeTruthy();

    // 被其他工作树占用的分支禁用切换和删除
    expect(
      (screen.getByLabelText('切换分支 feat/demo') as HTMLButtonElement).disabled,
    ).toBe(true);
    expect(
      (screen.getByLabelText('删除分支 feat/demo') as HTMLButtonElement).disabled,
    ).toBe(true);

    // 切换触发 worktree_dirty 时展示中文说明与查看变更按钮
    fireEvent.click(screen.getByLabelText('切换分支 fix/old-merged'));
    await screen.findByText(/未提交的改动/);
    expect(screen.getByRole('button', { name: '查看变更' })).toBeTruthy();

    // 新建分支弹窗
    fireEvent.click(screen.getByLabelText('新建分支'));
    const createDialog = await screen.findByRole('dialog');
    fireEvent.change(within(createDialog).getByLabelText('新分支名称'), {
      target: { value: 'feat/new-ui' },
    });
    fireEvent.click(
      within(createDialog).getByRole('button', { name: /^创\s*建$/ }),
    );
    await waitFor(() =>
      expect(api).toHaveBeenCalledWith(
        '/api/workspaces/ws/git/branches',
        expect.objectContaining({
          method: 'POST',
          data: expect.objectContaining({
            rootId: 'r',
            name: 'feat/new-ui',
            checkout: true,
          }),
        }),
      ),
    );
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());

    // 安全删除已合并分支
    fireEvent.click(await screen.findByLabelText('删除分支 fix/old-merged'));
    const deleteDialog = await screen.findByRole('dialog');
    fireEvent.click(
      within(deleteDialog).getByRole('button', { name: '确认安全删除' }),
    );
    await waitFor(() =>
      expect(api).toHaveBeenCalledWith(
        '/api/workspaces/ws/git/branches/fix%2Fold-merged?rootId=r',
        expect.objectContaining({ method: 'DELETE' }),
      ),
    );
  });

  it('分支对比展示方向与对调、汇总统计，点击差异文件打开中央 Diff Tab（不内嵌）', async () => {
    setupMocks({ canWrite: false, canManage: false });
    const open = jest.fn();
    render(<GitView workspaceId="ws" onOpen={open} />);

    fireEvent.click(await screen.findByLabelText('分支与远程'));
    await screen.findByTestId('current-branch-card');

    fireEvent.click(screen.getByRole('tab', { name: '分支对比' }));
    const direction = await screen.findByTestId('compare-direction');
    expect(direction.textContent).toContain('←');

    // 显示汇总统计和差异文件列表
    await screen.findByText(/已列出 2 个文件/);
    expect(document.querySelector('.git-detail')).toBeNull();

    // 点击文件在中央打开 git-diff Tab
    fireEvent.click(screen.getByText('BranchesAndRemotes.tsx'));
    expect(open).toHaveBeenCalledWith(
      expect.objectContaining({
        mode: 'range',
        path: 'src/components/git/BranchesAndRemotes.tsx',
        fileStatus: 'A',
        baseCommit: shaFeat,
        headCommit: shaMain,
        preview: true,
      }),
    );

    // 点击对调分支后交换 base / compare
    fireEvent.click(screen.getByLabelText('对调分支'));
    await waitFor(() =>
      expect(api).toHaveBeenCalledWith(
        '/api/workspaces/ws/git/diff/files?rootId=r&kind=range&from=' +
          shaMain +
          '&to=' +
          shaFeat +
          '&offset=0&limit=200',
        expect.anything(),
      ),
    );
  });

  it('远程仓库列表不回显脱敏凭据；支持校验非法地址并执行新增、编辑与删除', async () => {
    setupMocks({ canWrite: true, canManage: true });
    render(<GitView workspaceId="ws" onOpen={jest.fn()} />);

    fireEvent.click(await screen.findByLabelText('分支与远程'));
    fireEvent.click(await screen.findByRole('tab', { name: '远程仓库' }));
    await screen.findByText('origin');
    expect(screen.getByText('包含敏感信息的地址已隐藏')).toBeTruthy();

    // 添加远程：先测非法协议拦截，再提交合法地址
    fireEvent.click(screen.getByLabelText('添加远程仓库'));
    const addDialog = await screen.findByRole('dialog');
    fireEvent.change(within(addDialog).getByLabelText('远程名称'), {
      target: { value: 'upstream' },
    });
    fireEvent.change(within(addDialog).getByLabelText('仓库地址'), {
      target: { value: 'file:///C:/secret/repo' },
    });
    fireEvent.click(
      within(addDialog).getByRole('button', { name: /^添\s*加$/ }),
    );
    await within(addDialog).findByText(/远程地址无效/);

    fireEvent.change(within(addDialog).getByLabelText('仓库地址'), {
      target: { value: 'https://github.com/org/upstream.git' },
    });
    fireEvent.click(
      within(addDialog).getByRole('button', { name: /^添\s*加$/ }),
    );
    await waitFor(() =>
      expect(api).toHaveBeenCalledWith(
        '/api/workspaces/ws/git/remotes',
        expect.objectContaining({
          method: 'POST',
          data: {
            rootId: 'r',
            name: 'upstream',
            url: 'https://github.com/org/upstream.git',
          },
        }),
      ),
    );
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());

    // 编辑脱敏远程时清空输入框不回显凭据，提交走 PATCH /remotes
    fireEvent.click(await screen.findByLabelText('编辑远程 mirror'));
    const editDialog = await screen.findByRole('dialog');
    const editUrlInput = within(editDialog).getByLabelText(
      '仓库地址',
    ) as HTMLInputElement;
    expect(editUrlInput.value).toBe('');
    fireEvent.change(editUrlInput, {
      target: { value: 'git@github.com:org/mirror.git' },
    });
    fireEvent.click(
      within(editDialog).getByRole('button', { name: /^保\s*存$/ }),
    );
    await waitFor(() =>
      expect(api).toHaveBeenCalledWith(
        '/api/workspaces/ws/git/remotes',
        expect.objectContaining({
          method: 'PATCH',
          data: {
            rootId: 'r',
            name: 'mirror',
            url: 'git@github.com:org/mirror.git',
          },
        }),
      ),
    );
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());

    // 删除远程走 DELETE /remotes
    fireEvent.click(await screen.findByLabelText('删除远程 mirror'));
    const removeRemoteDialog = await screen.findByRole('dialog');
    fireEvent.click(
      within(removeRemoteDialog).getByRole('button', { name: '确认删除' }),
    );
    await waitFor(() =>
      expect(api).toHaveBeenCalledWith(
        '/api/workspaces/ws/git/remotes?rootId=r&name=mirror',
        expect.objectContaining({ method: 'DELETE' }),
      ),
    );
  });
});

describe('WorktreesPanel Worktree 管理分区', () => {
  it('任务托管树仍打开实际文件列表，同仓库切换工作树不重复探测 GitHub', async () => {
    setupMocks();
    const open = jest.fn();
    render(<GitView workspaceId="ws" onOpen={open} readOnly />);
    fireEvent.click(await screen.findByLabelText('工作树'));
    fireEvent.click(await screen.findByLabelText('查看变更 #486_07'));
    fireEvent.click(await screen.findByText('task.ts'));
    expect(open).toHaveBeenCalledWith(
      expect.objectContaining({
        worktreeId: 'wt-task-1',
        path: 'src/task.ts',
      }),
    );
    expect(
      api.mock.calls.filter(([url]) => url.includes('/github/status')),
    ).toHaveLength(1);
  });

  it.each([
    'registered',
    'unregistered',
  ])('外部脏树 %s 直达对应变更摘要，隐藏主目录内容和写操作', async (kind) => {
    const external = {
      ...defaultWorktrees[2],
      kind,
      dirty: null,
      dirtyCount: kind === 'registered' ? 9 : 0,
      protectReasons: ['worktree_dirty'],
      worktreePath: kind === 'registered' ? 'D:/Code/wt-verify' : undefined,
    };
    setupMocks({
      canWrite: true,
      canManage: true,
      inventory: [
        ...defaultWorktrees.filter(
          (tree) => tree.worktreeId !== external.worktreeId,
        ),
        external,
        { ...external, worktreeId: 'gone', name: '已失效', prunable: true },
      ],
    });
    render(<GitView workspaceId="ws" />);
    fireEvent.click(await screen.findByLabelText('工作树'));
    const inspect = await screen.findByLabelText('查看变更 wt-verify');
    expect(screen.queryByLabelText('查看变更 已失效')).toBeNull();
    expect(screen.queryByLabelText('切换查看 wt-done')).toBeNull();
    const calls = api.mock.calls.length;
    fireEvent.click(inspect);
    const summary = within(screen.getByLabelText('外部工作树变更'));
    expect(screen.getByLabelText('变更').getAttribute('aria-current')).toBe(
      'true',
    );
    expect(summary.getByText(external.name)).toBeTruthy();
    expect(
      summary.getByText(external.dirtyCount ? '9 处未提交改动' : '存在未提交改动'),
    ).toBeTruthy();
    expect(summary.getByText('git status --short')).toBeTruthy();
    expect(!!summary.queryByText('D:/Code/wt-verify')).toBe(
      !!external.worktreePath,
    );
    expect(screen.queryByText('D:/Code/Pudding')).toBeNull();
    expect(screen.queryByText('a.ts')).toBeNull();
    expect(screen.queryByLabelText('提交说明')).toBeNull();
    expect(api).toHaveBeenCalledTimes(calls);
    fireEvent.click(screen.getByLabelText('变更'));
    expect(screen.getByLabelText('外部工作树变更')).toBeTruthy();
    fireEvent.click(screen.getByText('返回工作树'));
    fireEvent.click(screen.getByLabelText('切换查看 主工作树'));
    expect(await screen.findByText('a.ts')).toBeTruthy();
  });

  it('先展示分支，完成检查后才开放回收', async () => {
    let finish!: (result: unknown) => void;
    const details = new Promise((resolve) => { finish = resolve; });
    const inventory = jest.fn(async (url: string) =>
      url.includes('summary=true')
        ? wrap({ items: [], preview: [defaultWorktrees[3]] })
        : details,
    );
    setupMocks({ canManage: true, canWrite: true, inventory });
    render(<GitView workspaceId="ws" onOpen={jest.fn()} />);
    fireEvent.click(await screen.findByLabelText('工作树'));
    const preview = await screen.findByLabelText('工作树分支列表');
    expect(within(preview).getByText('wt-done')).toBeTruthy();
    expect(screen.queryByLabelText('打开回收预演')).toBeNull();
    expect(screen.queryByText('工作区干净')).toBeNull();
    finish(wrap({ items: defaultWorktrees }));
    expect(await screen.findByLabelText('打开回收预演')).toBeTruthy();
    expect(screen.queryByLabelText('工作树分支列表')).toBeNull();
    expect(inventory).toHaveBeenCalledTimes(2);
  });

  it('刷新失败保留上次结果，重试成功后恢复操作', async () => {
    let stale = true;
    const inventory = jest.fn(async () => wrap({ items: defaultWorktrees, stale }));
    setupMocks({ canManage: true, canWrite: true, inventory });
    render(<GitView workspaceId="ws" onOpen={jest.fn()} />);
    fireEvent.click(await screen.findByLabelText('工作树'));
    await screen.findByText(/部分信息来自上次检查/);
    expect(screen.getByText('wt-done')).toBeTruthy();
    expect(screen.queryByLabelText('打开回收预演')).toBeNull();
    expect(screen.queryByLabelText('移除工作树 wt-done')).toBeNull();
    stale = false;
    fireEvent.click(screen.getByRole('button', { name: /重\s*试/ }));
    expect(await screen.findByLabelText('移除工作树 wt-done')).toBeTruthy();
    expect(inventory).toHaveBeenCalledTimes(2);
  });

  it('展示全景四态、关联任务跳转、脏树引导，受保护树禁用删除；支持新建、释放和两步确认回收', async () => {
    setupMocks({ canWrite: true, canManage: true });
    render(
      <GitView
        workspaceId="ws"
        onOpen={jest.fn()}
        agentName={(id) => (id === 'agent-1' ? '小雨' : id)}
      />,
    );

    fireEvent.click(await screen.findByLabelText('工作树'));
    await screen.findByText('主工作树');

    // 四态胶囊与脏计数/占用
    expect(screen.getByText('常驻')).toBeTruthy();
    expect(screen.getByText('正在使用')).toBeTruthy();
    expect(screen.getByText('受保护')).toBeTruthy();
    expect(screen.getByText('空闲可回收')).toBeTruthy();
    expect(screen.getByText('3 处未提交改动')).toBeTruthy();
    expect(screen.getAllByText('占用中').length).toBeGreaterThan(0);

    // 受保护工作树禁止删除，可回收工作树可点击移除
    expect(
      (screen.getByLabelText('移除工作树 主工作树') as HTMLButtonElement)
        .disabled,
    ).toBe(true);
    expect(
      (screen.getByLabelText('移除工作树 #486_07') as HTMLButtonElement).disabled,
    ).toBe(true);
    expect(
      (screen.getByLabelText('移除工作树 wt-done') as HTMLButtonElement).disabled,
    ).toBe(false);

    // 点击关联任务跳转
    fireEvent.click(screen.getByLabelText('打开关联任务 #486_07'));
    expect(push).toHaveBeenCalledWith(
      '/workspace-tasks?workspace=ws&task=task-486-07',
    );

    // 新建工作树
    fireEvent.click(screen.getByLabelText('新建工作树'));
    const createWtDialog = await screen.findByRole('dialog');
    fireEvent.change(within(createWtDialog).getByLabelText('工作树名称'), {
      target: { value: 'wt-check' },
    });
    fireEvent.change(within(createWtDialog).getByLabelText('目标分支名称'), {
      target: { value: 'feat/check' },
    });
    fireEvent.click(
      within(createWtDialog).getByRole('button', { name: /^创\s*建$/ }),
    );
    await waitFor(() =>
      expect(api).toHaveBeenCalledWith(
        '/api/workspaces/ws/git/worktrees',
        expect.objectContaining({
          method: 'POST',
          data: expect.objectContaining({
            rootId: 'r',
            name: 'wt-check',
            branch: 'feat/check',
            createBranch: true,
          }),
        }),
      ),
    );
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());

    // 标记释放已登记工作树
    fireEvent.click(await screen.findByLabelText('标记释放 wt-verify'));
    const releaseDialog = await screen.findByRole('dialog');
    fireEvent.click(
      within(releaseDialog).getByRole('button', { name: '确认标记释放' }),
    );
    await waitFor(() =>
      expect(api).toHaveBeenCalledWith(
        '/api/workspaces/ws/git/worktrees/wt-reg-active/release',
        expect.objectContaining({
          method: 'POST',
          data: { rootId: 'r', accepted: false },
        }),
      ),
    );
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());

    // 打开回收预演 Drawer：必须两步确认才发 DELETE 并携带 confirmToken
    fireEvent.click(await screen.findByLabelText('打开回收预演'));
    await screen.findByTestId('reclaim-summary');
    expect(
      api.mock.calls.some(
        ([u, init]) => u.includes('/worktrees/') && init?.method === 'DELETE',
      ),
    ).toBe(false);

    // 第一步点击「下一步」进入二次确认态，此时仍未发 DELETE
    fireEvent.click(screen.getByRole('button', { name: /下一步：确认移除/ }));
    expect(
      api.mock.calls.some(
        ([u, init]) => u.includes('/worktrees/') && init?.method === 'DELETE',
      ),
    ).toBe(false);

    // 第二步点击「确认执行回收」才真正携带 confirmToken 发起 DELETE
    fireEvent.click(screen.getByRole('button', { name: '确认执行回收' }));
    await waitFor(() =>
      expect(api).toHaveBeenCalledWith(
        '/api/workspaces/ws/git/worktrees/wt-reclaim-1?rootId=r&confirmToken=tok-reclaim-123',
        expect.objectContaining({ method: 'DELETE' }),
      ),
    );
  });
});
