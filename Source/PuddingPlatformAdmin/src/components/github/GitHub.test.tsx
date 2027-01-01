import {
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from '@testing-library/react';
import { request } from '@umijs/max';
import * as React from 'react';
import { StudioProvider, useStudio } from '@/pages/chat/studio/StudioContext';
import { StudioWorkspace } from '@/pages/chat/studio/StudioWorkspace';
import {
  emptyDeck,
  pageKey,
  pinPage,
  visit,
} from '@/pages/chat/studio/tabModel';
import { GitHubPanel } from './GitHubPanel';
import { reference } from './GitHubNavigation';
import { githubError, detail } from './githubApi';
type Target = import('./githubApi').Target;

jest.mock('@umijs/max', () => ({ request: jest.fn(), useModel: () => ({}) }));
jest.mock('@monaco-editor/loader', () => ({
  config: jest.fn(),
  init: jest.fn(),
}));
jest.mock('react-markdown', () => ({
  __esModule: true,
  default: ({ children }: { children: string }) => <p>{children}</p>,
}));
jest.mock('remark-gfm', () => jest.fn());
jest.mock('@/services/platform/api', () => ({
  listTaskCatalog: jest.fn(async () => ({
    items: [
      { taskId: 't8', title: '旧任务', displayKey: '#8', workspaceId: 'ws' },
    ],
  })),
  getTask: jest.fn(async (_: string, taskId: string) => ({
    taskId,
    title: taskId === 't8' ? '旧任务' : '新任务',
    displayKey: taskId === 't8' ? '#8' : '#9',
    workspaceId: 'ws',
  })),
}));
jest.mock('@/services/platform/pipelineApi', () => ({
  listPipelineRuns: async () => [],
}));
jest.mock('@/pages/chat/studio/useTaskCatalog', () => ({
  useTaskCatalog: () => ({
    tasks: [],
    catalog: { complete: false },
    revision: 0,
    remember: jest.fn(),
  }),
}));
jest.mock('@/components/tasks/useTaskOverview', () => ({
  useTaskOverview: () => false,
}));
jest.mock('@/pages/workspace-tasks', () => ({
  WorkspaceTasksPanel: () => null,
}));
jest.mock('@/pages/chat/studio/NodeConversation', () => ({}));
jest.mock('@/pages/chat/studio/FlowCard', () => ({
  useLiveRun: () => undefined,
}));
jest.mock('@/pages/chat/studio/TaskMarkdownEditor', () => ({}));
jest.mock('@/pages/chat/studio/TaskRoom', () => ({
  TaskRoom: ({ task }: { task: { taskId: string } }) => {
    const { TaskGitHubLinks } =
      require('./TaskGitHubLinks') as typeof import('./TaskGitHubLinks');
    return <TaskGitHubLinks workspaceId="ws" taskId={task.taskId} />;
  },
}));
jest.mock('@/components/tasks/TaskEditorWorkspace', () => ({
  __esModule: true,
  default: ({
    prefill,
    onSaved,
    onClose,
  }: {
    prefill: { title: string; description: string };
    onSaved: (task: object) => void;
    onClose: () => void;
  }) => (
    <div>
      <h2>{prefill.title}</h2>
      <p>{prefill.description}</p>
      <button type="button" onClick={onClose}>
        取消新建
      </button>
      <button
        type="button"
        onClick={() => {
          onSaved({ workspaceId: 'ws', taskId: 't9', title: '新任务' });
        }}
      >
        保存任务
      </button>
    </div>
  ),
}));
const api = request as jest.Mock;
const base = { rootId: 'r', repository: 'org/repo', available: true };
const login = {
  ...base,
  installed: true,
  authenticated: true,
  account: 'octo',
};
const scope = { workspaceId: 'ws', rootId: 'r' };
const target: Target = {
  ...scope,
  repository: base.repository,
  number: 42,
  type: 'pulls',
  preview: true,
};
const item = {
  number: 42,
  title: '修复记录',
  author: 'bob',
  labels: [{ name: 'ui' }],
  milestone: '冬季',
  assignees: [],
  state: 'OPEN',
  commentsCount: 1,
  updatedAt: '2026-12-28T10:00:00Z',
  comments: [
    { id: '1', body: '收到评论', author: 'alice', bodyTruncated: false },
  ],
  body: '正文内容',
  bodyTruncated: false,
  headCommit: 'abc123',
  headRefName: 'topic',
  baseRefName: 'main',
  checks: [{ name: 'unit', status: 'done', conclusion: 'success' }],
  checksSummary: { total: 3, passed: 2, failed: 1, pending: 0 },
};
const originalCrypto = global.crypto;
const originalFetch = global.fetch;
const originalWidth = window.innerWidth;
const writes = () =>
  api.mock.calls.filter(
    ([, options]) => options?.method && options.method !== 'GET',
  );
let status: Partial<typeof login>;
let write: boolean;
let denied: boolean;
beforeEach(() => {
  let nonce = 0;
  Object.defineProperty(global, 'crypto', {
    configurable: true,
    value: { randomUUID: () => `key-${++nonce}` },
  });
  Object.defineProperty(window, 'innerWidth', {
    value: 1440,
    configurable: true,
  });
  global.fetch = jest.fn().mockResolvedValue({
    ok: true,
    status: 200,
    json: async () => ({ ...scope, path: '', items: [], nextOffset: null }),
  });
  status = login;
  write = true;
  denied = false;
  const linked = new Set<string>();
  api
    .mockReset()
    .mockImplementation(async (url: string, options: { method?: string }) => {
      const { pathname, searchParams } = new URL(url, location.href);
      const path = pathname.split('/github/')[1];
      if (!path)
        return {
          data: {
            items: [],
            changes: [],
            canGitHubWrite: write,
            canWrite: true,
            branch: 'topic',
          },
          isRepository: true,
          rootId: 'r',
        };
      if (path === 'status') return status;
      if (options.method === 'POST') {
        if (denied)
          throw {
            response: {
              status: 400,
              data: {
                code: 'secret_detected_in_body',
                message: 'C:/not-visible',
              },
            },
          };
        return { ...base, number: 42, succeeded: true };
      }
      if (path.startsWith('tasks/')) {
        const [, id, type, number] = path.split('/');
        if (number) {
          if (options.method === 'DELETE') linked.delete(id);
          else linked.add(id);
          return { ...base, linked: linked.has(id) };
        }
        return {
          ...base,
          items:
            type === 'pulls' && linked.has(id)
              ? [{ taskId: id, number: 42 }]
              : [],
        };
      }
      if (path.endsWith('/42'))
        return {
          ...base,
          [path === 'pulls/42' ? 'pull' : 'issue']: item,
          taskIds: [...linked],
        };
      const page = searchParams.get('page');
      return {
        ...base,
        items: [
          {
            ...item,
            title: page === '2' ? '第二页' : item.title,
            linkedTaskIds: [...linked],
          },
        ],
        nextPage: page === '1' ? 2 : null,
      };
    });
});
afterEach(() => {
  Object.defineProperty(window, 'innerWidth', {
    value: originalWidth,
    configurable: true,
  });
  global.fetch = originalFetch;
  Object.defineProperty(global, 'crypto', {
    configurable: true,
    value: originalCrypto,
  });
});
function Draft() {
  const studio = useStudio();
  return (
    <div data-testid="draft">
      {JSON.stringify(studio?.references.list('session:current'))}
    </div>
  );
}
async function workbench(pull = true) {
  render(
    <StudioProvider
      agents={[]}
      workspaceId="ws"
      historyId="current"
      sessionId="current"
      loading={false}
      onCreateWorkspace={jest.fn()}
    >
      <StudioWorkspace>
        <Draft />
      </StudioWorkspace>
    </StudioProvider>,
  );
  fireEvent.click(screen.getByRole('button', { name: '文件' }));
  fireEvent.click(await screen.findByText('Git 仓库'));
  fireEvent.click(await screen.findByRole('button', { name: 'GitHub' }));
  const panel = within(screen.getByTestId('file-drawer'));
  if (pull) fireEvent.click(await panel.findByText('PR'));
  await panel.findByText('修复记录');
  return panel;
}
async function openPr() {
  const panel = await workbench();
  fireEvent.click(panel.getByText('修复记录'));
  const center = within(screen.getByRole('tabpanel'));
  await center.findByText('正文内容');
  return center;
}
it.each([
  [{ installed: false }, '尚未安装'],
  [{ installed: true, authenticated: false }, 'gh auth login'],
] as const)('诊断不可用时不请求列表并可重试 %s', async (result, hint) => {
  status = result;
  render(<GitHubPanel scope={scope} />);
  expect((await screen.findByRole('alert')).textContent).toContain(hint);
  expect(api).toHaveBeenCalledTimes(1);
  status = login;
  fireEvent.click(screen.getByText('重新检测'));
  expect(await screen.findByText('@octo')).toBeTruthy();
  await screen.findByText('修复记录');
});
it('列表向服务端传递筛选、搜索和分页参数，不传工作树', async () => {
  render(<GitHubPanel scope={scope} />);
  fireEvent.click(await screen.findByText('PR'));
  fireEvent.change(screen.getByLabelText('筛选状态'), {
    target: { value: 'merged' },
  });
  fireEvent.change(screen.getByLabelText('搜索标题或编号'), {
    target: { value: '界面 & 1' },
  });
  fireEvent.click(screen.getByLabelText('搜索 GitHub'));
  fireEvent.click(await screen.findByText('下一页'));
  await screen.findByText('第二页');
  const url = new URL(api.mock.calls.at(-1)?.[0], location.href);
  expect(url.pathname).toBe('/api/workspaces/ws/github/pulls');
  expect(Object.fromEntries(url.searchParams)).toEqual({
    rootId: 'r',
    state: 'merged',
    search: '界面 & 1',
    page: '2',
    perPage: '30',
  });
});
it('预览按仓库和类型去重，保留或固定后不被覆盖', () => {
  const page = { ...target, kind: 'github-item' } as const;
  const other = { ...page, number: 43 };
  const deck = visit(emptyDeck, page);
  expect(visit(deck, other).items.map((t) => t.key)).toEqual([pageKey(other)]);
  expect(pageKey(page)).not.toBe(
    pageKey({ ...page, repository: 'other/repo' }),
  );
  expect(pageKey(page)).not.toBe(pageKey({ ...page, type: 'issues' }));
  for (const kept of [
    pinPage(deck, pageKey(page)),
    visit(deck, { ...page, preview: false }),
  ]) {
    expect(visit(visit(kept, page), other).items).toHaveLength(2);
  }
});
it('只读权限不受本地 Git 写权限影响，详情显示 CI、元信息与讨论，引用只到当前草稿', async () => {
  write = false;
  const center = await openPr();
  expect(center.getByText('通过 2')).toBeTruthy();
  expect(center.getByText(/冬季/)).toBeTruthy();
  expect(center.getByText('收到评论')).toBeTruthy();
  expect(screen.queryByText('新建 Draft PR')).toBeNull();
  expect(center.queryByText('发表评论')).toBeNull();
  expect(center.queryByText('关联已有任务')).toBeNull();
  expect(center.queryByText('基于此创建任务')).toBeNull();
  fireEvent.click(center.getByText('引用到对话'));
  const drafts = JSON.parse(screen.getByTestId('draft').textContent || '[]');
  expect(drafts).toHaveLength(1);
  expect(drafts[0].ref).toEqual({
    ...scope,
    repoId: 'org/repo',
    stableId: '#42',
    resourceType: 'pull_request',
    versionRef: 'abc123',
  });
  expect(drafts[0].content).toContain('https://github.com/org/repo/pull/42');
  expect(drafts[0].content).toContain('正文内容');
  expect(writes()).toHaveLength(0);
  expect(screen.getByRole('tab', { selected: true }).textContent).toContain(
    '历史会话',
  );
});
it('Issue 列表快捷引用会取详情并去重，不发送', async () => {
  const panel = await workbench(false);
  fireEvent.click(panel.getByText('引用到对话'));
  await waitFor(() =>
    expect(screen.getByTestId('draft').textContent).toContain('正文内容'),
  );
  fireEvent.click(panel.getByText('引用到对话'));
  await waitFor(() =>
    expect(panel.getByText('引用到对话').hasAttribute('disabled')).toBe(false),
  );
  const drafts = JSON.parse(screen.getByTestId('draft').textContent || '[]');
  expect(drafts).toHaveLength(1);
  expect(drafts[0].ref.resourceType).toBe('issue');
  expect(writes()).toHaveLength(0);
});
it('基于 PR 建任务先预填，取消不绑定，保存后关联并可从任务点回 PR', async () => {
  const center = await openPr();
  fireEvent.click(await center.findByText('基于此创建任务'));
  expect(screen.getByText('[PR #42] 修复记录')).toBeTruthy();
  expect(
    screen.getByText(/https:\/\/github.com\/org\/repo\/pull\/42/),
  ).toBeTruthy();
  fireEvent.click(screen.getByText('取消新建'));
  expect(writes()).toHaveLength(0);
  fireEvent.click(await center.findByText('基于此创建任务'));
  fireEvent.click(screen.getByText('保存任务'));
  fireEvent.click(await center.findByRole('button', { name: 'PR #42' }));
  expect(writes()).toEqual([
    [
      '/api/workspaces/ws/github/tasks/t9/pulls/42?rootId=r',
      expect.objectContaining({ method: 'PUT' }),
    ],
  ]);
  expect(await center.findByText('#9 新任务')).toBeTruthy();
});
it('选择已有任务、双向跳转并解除关联', async () => {
  const center = await openPr();
  fireEvent.click(center.getByText('关联已有任务'));
  fireEvent.click(await center.findByText('关联 #8 旧任务'));
  fireEvent.click(await center.findByText('#8 旧任务'));
  fireEvent.click(await center.findByRole('button', { name: 'PR #42' }));
  fireEvent.click(await center.findByText('解除关联'));
  await waitFor(() => expect(center.getByText('关联任务 · 0')).toBeTruthy());
  expect(writes().map(([, o]) => o.method)).toEqual(['PUT', 'DELETE']);
  expect(screen.queryByText('#8 旧任务')).toBeNull();
});
it('密钥拦截后保留评论且不回显异常，重试复用请求标识，编辑后更换', async () => {
  const center = await openPr();
  denied = true;
  fireEvent.click(center.getByText('发表评论'));
  await screen.findByText(/将使用本机 gh 账号 @octo 发布/);
  const input = screen.getByLabelText('评论内容') as HTMLTextAreaElement;
  fireEvent.change(input, { target: { value: '草稿内容' } });
  fireEvent.click(screen.getByText('确认发布评论'));
  await screen.findByText(/草稿已保留/);
  await waitFor(() =>
    expect(
      screen
        .getByText('确认发布评论')
        .closest('button')
        ?.classList.contains('ant-btn-loading'),
    ).toBe(false),
  );
  expect(input.value).toBe('草稿内容');
  expect(document.body.textContent).not.toContain('not-visible');
  fireEvent.click(screen.getByText('确认发布评论'));
  await waitFor(() => expect(writes()).toHaveLength(2));
  await screen.findByText(/草稿已保留/);
  await waitFor(() =>
    expect(
      screen
        .getByText('确认发布评论')
        .closest('button')
        ?.classList.contains('ant-btn-loading'),
    ).toBe(false),
  );
  denied = false;
  fireEvent.change(input, { target: { value: '已修正' } });
  fireEvent.click(screen.getByText('确认发布评论'));
  await waitFor(() => expect(writes()).toHaveLength(3));
  const keys = writes().map(([, o]) => o.headers['Idempotency-Key']);
  expect(keys[0]).toBeTruthy();
  expect(keys[0]).toBe(keys[1]);
  expect(keys[0]).not.toBe(keys[2]);
  expect(writes()[2][0]).toContain('/pulls/42/comments?rootId=r');
});
it.each([
  false,
  true,
])('发布只在明确确认后执行，PR 固定为草稿 %s', async (pull) => {
  const panel = await workbench(pull);
  fireEvent.click(panel.getByText(pull ? '新建 Draft PR' : '新建 Issue'));
  fireEvent.change(screen.getByLabelText('标题'), {
    target: { value: '新记录' },
  });
  if (pull)
    fireEvent.change(screen.getByLabelText('目标分支'), {
      target: { value: 'main' },
    });
  expect(writes()).toHaveLength(0);
  fireEvent.click(screen.getByText(pull ? '确认创建草稿' : '确认发布 Issue'));
  await waitFor(() => expect(writes()).toHaveLength(1));
  expect(writes()[0][1].data).toEqual({
    title: '新记录',
    body: '',
    rootId: 'r',
    ...(pull ? { headBranch: 'topic', baseBranch: 'main', draft: true } : {}),
  });
});
it('发布前账号切换时停止写入', async () => {
  const panel = await workbench(false);
  fireEvent.click(panel.getByText('新建 Issue'));
  fireEvent.change(screen.getByLabelText('标题'), {
    target: { value: '新记录' },
  });
  status = { ...login, account: 'other' };
  fireEvent.click(screen.getByText('确认发布 Issue'));
  await screen.findByText(/账号已变化/);
  expect(writes()).toHaveLength(0);
});
it('任务和草稿使用同一份脱敏摘要，长正文会提示截断', () => {
  const result = reference(target, {
    ...item,
    title: 'token="example-value"',
    body: `apiKey="example-value"\n${'x'.repeat(3000)}`,
  });
  expect(JSON.stringify(result)).not.toContain('example-value');
  expect(result.draft.truncated).toBe(true);
  expect(result.draft.content).toContain('[已脱敏]');
  expect(result.draft.content).toContain('完整内容请查看 GitHub');
  expect(result.prefill.description).toBe(result.draft.content);
});
it('切换列表会取消旧请求，停留在新列表', async () => {
  render(<GitHubPanel scope={scope} />);
  await screen.findByText('修复记录');
  const signal = api.mock.calls.at(-1)?.[1].signal;
  fireEvent.click(screen.getByText('PR'));
  await screen.findByText('修复记录');
  expect(signal.aborted).toBe(true);
  expect(api.mock.calls.at(-1)?.[0]).toContain('/github/pulls?');
});
it('拒绝跨仓库的详情响应并说明限流等待时间', async () => {
  api.mockResolvedValueOnce({
    ...base,
    repository: 'different/repo',
    pull: item,
  });
  await expect(
    detail(target, new AbortController().signal),
  ).rejects.toMatchObject({ data: { code: 'scope_changed' } });
  expect(
    githubError({
      response: {
        status: 429,
        data: { code: 'github_rate_limited', retryAfterSeconds: 24 },
      },
    }),
  ).toContain('24 秒');
});
