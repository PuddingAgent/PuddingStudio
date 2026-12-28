import * as React from 'react';
import {
  act,
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from '@testing-library/react';
import { history, request } from '@umijs/max';
import { loadFile } from '@/pages/chat/documents/previewFile';
import { StudioProvider, useStudio } from '@/pages/chat/studio/StudioContext';
import { StudioWorkspace } from '@/pages/chat/studio/StudioWorkspace';
import { searchMessages, searchMemoryNotes } from '@/services/platform/api';
import { GlobalSearchProvider, useSearchScope } from './index';
import SearchPanel from './SearchPanel';

jest.mock('react-markdown', () => ({
  __esModule: true,
  default: ({ children }: { children: string }) => <div>{children}</div>,
}));
jest.mock('remark-gfm', () => ({ __esModule: true, default: () => null }));
jest.mock('@umijs/max', () => ({
  request: jest.fn(),
  useModel: () => ({}),
  history: {
    location: { pathname: '/chat', search: '' },
    push: jest.fn(),
    listen: () => () => {},
  },
}));
jest.mock('@/pages/chat/documents/previewFile', () => ({
  ...jest.requireActual('@/pages/chat/documents/previewFile'),
  loadFile: jest.fn(),
}));
jest.mock('@/pages/chat/studio/useTaskCatalog', () => ({
  useTaskCatalog: () => ({ tasks: [], catalog: { complete: false }, revision: 0 }),
}));
jest.mock('@/components/tasks/useTaskOverview', () => ({
  ...jest.requireActual('@/components/tasks/useTaskOverview'),
  loadPipelines: async () => ({ listPipelineRuns: async () => [] }),
}));
jest.mock('@/pages/workspace-tasks', () => ({
  WorkspaceTasksPanel: () => null,
}));
jest.mock('@/pages/chat/components/DocumentPreview', () => ({
  DocumentPreview: ({ markdown }: { markdown: string }) => (
    <article>{markdown}</article>
  ),
}));
jest.mock('@/services/ant-design-pro/api', () => ({
  currentUser: async () => ({ data: { access: 'admin' } }),
}));
jest.mock('@/services/platform/api', () => ({
  listSessions: async () => [
    {
      workspaceId: 'ws',
      sessionId: 's',
      title: '最近对话',
      agentInstanceId: 'a',
    },
  ],
  searchMessages: jest.fn(),
  searchMemoryNotes: jest.fn(),
}));
const scope = {
  workspaceId: 'ws',
  agentId: 'a',
  agents: [
    {
      agentId: 'a',
      name: '小布',
      isEnabled: true,
      isFrozen: false,
      createdAt: '',
      updatedAt: '',
    },
  ],
  quote: jest.fn(),
};
const result = {
  matches: [
    {
      sessionId: 's',
      workspaceId: 'ws',
      sequenceNum: 8,
      day: '2026-12-11',
      snippet: '发布说明',
      fullContent: '发布说明全文',
    },
  ],
  topics: [
    { workspaceId: 'ws', sessionId: 's', topicTitle: '发布流程', messageId: 9 },
  ],
};
const input = () => screen.getByRole('combobox', { name: '全局检索' });
const enter = (term: string) =>
  fireEvent.change(input(), { target: { value: term } });
const list = () => within(screen.getByRole('listbox'));
beforeEach(() => {
  jest.clearAllMocks();
  (searchMessages as jest.Mock).mockResolvedValue(result);
  (searchMemoryNotes as jest.Mock).mockResolvedValue([
    { chapterId: 'c+1', title: '发布决策', important: true, snippet: '优先级' },
    {
      chapterId: 'c2',
      title: '发布手册',
      important: false,
      snippet: '操作步骤',
    },
  ]);
});
it('opens from an editor and closes with Esc without consuming other shortcuts', async () => {
  function Chat() {
    useSearchScope(scope);
    return <textarea aria-label="草稿" />;
  }
  render(
    <GlobalSearchProvider>
      <Chat />
    </GlobalSearchProvider>,
  );
  const editor = screen.getByLabelText('草稿');
  editor.focus();
  fireEvent.keyDown(editor, { key: 'k', ctrlKey: true, shiftKey: true });
  expect(screen.queryByRole('dialog')).toBeNull();
  expect(fireEvent.keyDown(editor, { key: 'K', ctrlKey: true })).toBe(false);
  await screen.findByRole('combobox', { name: '全局检索' });
  await list().findByText('最近对话');
  fireEvent.keyDown(input(), { key: 'Escape' });
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
});
it('groups results, supports keyboard navigation and opens the matching note', async () => {
  render(<SearchPanel scope={scope} initial="all" onClose={jest.fn()} />);
  enter('发布');
  await waitFor(() => expect(list().getAllByRole('option')).toHaveLength(4));
  expect(searchMessages).toHaveBeenCalledTimes(1);
  expect(searchMessages).toHaveBeenCalledWith(
    'ws',
    '发布',
    expect.objectContaining({ searchTopics: true }),
  );
  expect(searchMemoryNotes).toHaveBeenCalledWith(
    'ws',
    'a',
    '发布',
    expect.anything(),
  );
  expect(screen.getByLabelText('内容预览').textContent).toContain(
    '发布说明全文',
  );
  fireEvent.keyDown(input(), { key: 'ArrowDown' });
  fireEvent.keyDown(input(), { key: 'Enter' });
  expect(history.push).toHaveBeenCalledWith(
    '/memory-library?workspaceId=ws&agentId=a&chapterId=c%2B1',
  );
});
it('cancels stale queries, ignores composition and preserves quoting', async () => {
  let finish: (v: any) => void = () => {};
  (searchMessages as jest.Mock).mockImplementationOnce(
    () =>
      new Promise((resolve) => {
        finish = resolve;
      }),
  );
  render(<SearchPanel scope={scope} initial="history" onClose={jest.fn()} />);
  fireEvent.compositionStart(input());
  enter('p');
  fireEvent.keyDown(input(), { key: 'Enter', isComposing: true });
  expect(history.push).not.toHaveBeenCalled();
  fireEvent.compositionEnd(input());
  enter('旧');
  await waitFor(() => expect(searchMessages).toHaveBeenCalledTimes(1));
  enter('发布');
  await screen.findByRole('button', { name: '引用到输入框' });
  expect((searchMessages as jest.Mock).mock.calls[0][2].signal.aborted).toBe(
    true,
  );
  await act(async () => finish({ matches: [], topics: [] }));
  fireEvent.click(screen.getByRole('button', { name: '引用到输入框' }));
  expect(scope.quote).toHaveBeenCalledWith(expect.stringContaining('发布说明'));
  expect(searchMemoryNotes).not.toHaveBeenCalled();
});
it('shows other sources and a retry action if history fails', async () => {
  (searchMessages as jest.Mock).mockRejectedValueOnce(new Error('failure'));
  render(<SearchPanel scope={scope} initial="all" onClose={jest.fn()} />);
  enter('发布');
  await screen.findByRole('alert');
  await waitFor(() => expect(list().getAllByRole('option')).toHaveLength(2));
  fireEvent.click(screen.getByRole('button', { name: '重试' }));
  await waitFor(() => expect(list().getAllByRole('option')).toHaveLength(4));
  expect(searchMemoryNotes).toHaveBeenCalledTimes(1);
});
it('can browse a day with no keyword', async () => {
  render(<SearchPanel scope={scope} initial="history" onClose={jest.fn()} />);
  fireEvent.change(screen.getByLabelText('会话日期'), {
    target: { value: '2026-12-11' },
  });
  await waitFor(() =>
    expect(searchMessages).toHaveBeenCalledWith(
      'ws',
      '',
      expect.objectContaining({
        fromDay: '2026-12-11',
        toDay: '2026-12-11',
        searchTopics: false,
      }),
    ),
  );
});

it('shows matching text instead of repeated machine-generated titles', async () => {
  (searchMemoryNotes as jest.Mock).mockResolvedValue([
    {
      chapterId: 'a1',
      title: 'fact',
      snippet: '## 两条**重要**记录，重要结论',
      important: true,
    },
    { chapterId: 'a2', title: 'fact', snippet: '重要时间点', important: true },
  ]);
  render(<SearchPanel scope={scope} initial="all" onClose={jest.fn()} />);
  enter('重要');
  const group = within(await screen.findByRole('group', { name: '重要记忆' }));
  const options = group.getAllByRole('option');
  expect(options[0].textContent).toContain('两条重要记录，重要结论');
  expect(options[0].querySelectorAll('mark')).toHaveLength(2);
  expect(options[1].textContent).toContain('重要时间点');
  expect(group.queryByText('fact')).toBeNull();
});

describe('工作区快速查找', () => {
  const openTask = jest.fn();
  const file = {
    path: 'Docs/发布说明.md',
    updatedAtUtc: '2026-12-20T03:00:00Z',
  };
  const task = {
    taskId: 'task1',
    workspaceId: 'ws',
    displayKey: '#12',
    title: '打包',
    description: '准备发布候选版本',
    version: 5,
    updatedAtUtc: '2026-12-22T03:00:00Z',
  };
  function Chat({ workspaceId }: { workspaceId: string }) {
    const studio = useStudio();
    useSearchScope({
      ...scope,
      workspaceId,
      openTask,
      onPin: studio?.openSide,
    });
    return (
      <>
        <header className="ps-head">
          <div className="ps-stretch" />
        </header>
        <textarea aria-label="输入框" defaultValue="原草稿" />
        <button
          type="button"
          onClick={() => studio?.openSide({ path: '已有.txt' })}
        >
          预览已有文件
        </button>
      </>
    );
  }
  const mount = (workspaceId = 'ws', sessionId = 's') => (
    <GlobalSearchProvider>
      <div className="ps-studio">
        <StudioProvider
          key={workspaceId}
          workspaceId={workspaceId}
          sessionId={sessionId}
          agentId="a"
          agents={[]}
          loading={false}
          onCreateWorkspace={jest.fn()}
        >
          <StudioWorkspace>
            <Chat workspaceId={workspaceId} />
          </StudioWorkspace>
        </StudioProvider>
      </div>
    </GlobalSearchProvider>
  );
  const launch = (shiftKey = false) => {
    const editor = screen.getByLabelText('输入框');
    expect(
      fireEvent.keyDown(editor, {
        ctrlKey: true,
        shiftKey,
        key: 'P',
        code: 'KeyP',
      }),
    ).toBe(false);
    return screen.getByRole('combobox', {
      name: shiftKey ? '命令面板' : '快速查找',
    });
  };
  const search = (box: HTMLElement, value = '发布') =>
    fireEvent.change(box, { target: { value } });
  beforeEach(() => {
    (request as jest.Mock).mockImplementation(async (url: string) =>
      url.endsWith('/tasks/catalog')
        ? {
            items: [task, { ...task, taskId: 'other', workspaceId: 'another' }],
            isComplete: true,
          }
        : { items: [file], truncated: false },
    );
    (loadFile as jest.Mock).mockResolvedValue({
      kind: 'text',
      content: '真实文件内容',
    });
  });

  it('Ctrl+P 只检索文件、对话和任务，隔离工作区并按来源展示片段和时间', async () => {
    render(mount());
    search(launch());
    await waitFor(() => expect(list().getAllByRole('option')).toHaveLength(3));
    expect(
      list()
        .getAllByRole('group')
        .map((g) => g.getAttribute('aria-label')),
    ).toEqual(['工作区文件', '会话历史', '任务']);
    const rows = list().getAllByRole('option');
    expect(rows[0].textContent).toContain('Docs/发布说明.md');
    expect(rows[1].textContent).toContain('发布说明');
    expect(rows[2].textContent).toContain('准备发布候选版本');
    for (const row of rows) expect(row.textContent).toContain('2026');
    expect(searchMemoryNotes).not.toHaveBeenCalled();
    expect(searchMessages).toHaveBeenCalledWith(
      'ws',
      '发布',
      expect.objectContaining({ searchTopics: false }),
    );
    expect(request).toHaveBeenCalledWith(
      '/api/workspaces/ws/files/quick-find',
      expect.objectContaining({ params: { q: '发布' } }),
    );
    expect(request).toHaveBeenCalledWith(
      '/api/workspaces/ws/tasks/catalog',
      expect.objectContaining({
        params: { q: '发布', scope: 'all', limit: 50 },
      }),
    );
    expect(await screen.findByText('真实文件内容')).toBeTruthy();
    fireEvent.click(rows[1]);
    expect(screen.getByLabelText('内容预览').textContent).toContain(
      '发布说明全文',
    );
    fireEvent.click(rows[2]);
    expect(openTask).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole('button', { name: /查看任务/ }));
    expect(openTask).toHaveBeenCalledWith(task);
  });

  it.each([
    ['工作区文件', 'Docs/发布说明.md'],
    ['会话历史', '消息 #8'],
    ['任务', '#12 打包 v5'],
  ])('%s 可在同页并排打开，引用到草稿且不跳转', async (source, reference) => {
    render(mount());
    search(launch());
    const group = await list().findByRole('group', { name: source });
    fireEvent.click(within(group).getByRole('option'));
    fireEvent.click(screen.getByRole('button', { name: '并排打开' }));
    const side = await screen.findByLabelText('并排预览');
    expect(side).toBe(screen.getByTestId('side-preview'));
    expect(side.closest('.ps-pane')?.getAttribute('data-split')).toBe('true');
    if (source === '工作区文件') {
      await within(side).findByText('真实文件内容');
      expect(within(side).getByLabelText('在标签页打开')).toBeTruthy();
    } else {
      expect(side.textContent).toContain(
        source === '任务' ? '准备发布候选版本' : '发布说明全文',
      );
      expect(within(side).queryByLabelText('在标签页打开')).toBeNull();
    }
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(screen.getByDisplayValue('原草稿')).toBeTruthy();
    fireEvent.click(within(side).getByRole('button', { name: '添加到对话' }));
    expect(screen.queryByTestId('side-preview')).toBeNull();
    expect(scope.quote).toHaveBeenCalledWith(
      expect.stringContaining(reference),
    );
    if (source === '任务') {
      expect(scope.quote).not.toHaveBeenCalledWith(expect.stringContaining('task1'));
    }
    expect(history.push).not.toHaveBeenCalled();
    expect(openTask).not.toHaveBeenCalled();
  });

  it('回车复用已有副栏，可升为资源标签，切换会话时清除搜索摘要', async () => {
    const view = render(mount());
    fireEvent.click(screen.getByText('预览已有文件'));
    const side = await screen.findByTestId('side-preview');
    await within(side).findByText('已有.txt');
    const box = launch();
    search(box);
    await list().findByRole('group', { name: '工作区文件' });
    fireEvent.keyDown(box, { key: 'Enter' });
    expect(screen.getByLabelText('并排预览')).toBe(side);
    await within(side).findByText('发布说明.md');
    fireEvent.click(within(side).getByLabelText('在标签页打开'));
    expect(screen.queryByTestId('side-preview')).toBeNull();
    const tab = within(screen.getByTestId('resource-tab'));
    await tab.findByText('发布说明.md');
    expect(tab.queryByText('添加到对话')).toBeNull();
    search(launch());
    const group = await list().findByRole('group', { name: '任务' });
    fireEvent.click(within(group).getByRole('option'));
    fireEvent.click(screen.getByText('并排打开'));
    expect(screen.getByTestId('side-preview').textContent).toContain(
      '准备发布候选版本',
    );
    view.rerender(mount('ws', 'new'));
    expect(screen.queryByTestId('side-preview')).toBeNull();
    expect(scope.quote).not.toHaveBeenCalled();
  });

  it('窄屏覆盖预览，关闭后恢复草稿', async () => {
    const width = window.innerWidth;
    Object.defineProperty(window, 'innerWidth', {
      configurable: true,
      value: 480,
    });
    try {
      render(mount());
      search(launch());
      await list().findByRole('group', { name: '工作区文件' });
      fireEvent.click(screen.getByText('并排打开'));
      const side = await screen.findByTestId('side-preview');
      expect(side.getAttribute('data-narrow')).toBe('true');
      expect(
        screen.getByDisplayValue('原草稿').closest('[inert]'),
      ).toBeTruthy();
      fireEvent.click(await within(side).findByLabelText('返回对话'));
      expect(screen.queryByTestId('side-preview')).toBeNull();
      expect(screen.getByDisplayValue('原草稿')).toBeTruthy();
    } finally {
      Object.defineProperty(window, 'innerWidth', { value: width });
    }
  });

  it('工作台外仅在搜索框内展开预览，不创建浮动副栏', async () => {
    render(<SearchPanel scope={scope} initial="quick" onClose={jest.fn()} />);
    const box = screen.getByRole('combobox', { name: '快速查找' });
    search(box);
    await list().findByRole('group', { name: '工作区文件' });
    expect(screen.queryByText('并排打开')).toBeNull();
    fireEvent.keyDown(box, { key: 'Enter' });
    expect(await screen.findByText('真实文件内容')).toBeTruthy();
    expect(screen.queryByLabelText('并排预览')).toBeNull();
    fireEvent.click(screen.getByText('返回列表'));
    expect(screen.getByText('放大预览')).toBeTruthy();
  });

  it('Ctrl+Shift+P 支持键盘选择查找范围，不触发发送或工具', async () => {
    render(mount());
    const box = launch(true);
    expect(list().getAllByRole('option')).toHaveLength(4);
    fireEvent.keyDown(box, { key: 'ArrowDown' });
    fireEvent.keyDown(box, { key: 'Enter' });
    search(screen.getByRole('combobox', { name: '快速查找' }));
    await list().findByRole('group', { name: '工作区文件' });
    expect(request).toHaveBeenCalledTimes(1);
    expect(searchMessages).not.toHaveBeenCalled();
    expect(scope.quote).not.toHaveBeenCalled();
  });

  it('顶栏菜单和按钮与快捷键等效，命令面板也能同时搜索三类内容', async () => {
    render(mount());
    fireEvent.click(screen.getByRole('button', { name: '快速查找' }));
    const box = screen.getByRole('combobox', { name: '快速查找' });
    fireEvent.keyDown(box, { key: 'Escape' });
    fireEvent.click(screen.getByRole('button', { name: '搜索与命令菜单' }));
    fireEvent.click(await screen.findByText(/命令面板.*Ctrl/));
    search(screen.getByRole('combobox', { name: '命令面板' }));
    await waitFor(() => expect(list().getAllByRole('option')).toHaveLength(3));
  });

  it('兼容 WebView2 按键码，忽略输入法、重复及组合键，不抢占登录页', () => {
    render(mount());
    const editor = screen.getByLabelText('输入框');
    for (const extras of [
      { isComposing: true },
      { altKey: true },
      { repeat: true },
      { keyCode: 229 },
    ]) {
      fireEvent.keyDown(editor, { ctrlKey: true, key: 'p', ...extras });
      expect(screen.queryByRole('dialog')).toBeNull();
    }
    const location = history.location;
    Object.assign(location, { pathname: '/user/login' });
    try {
      expect(fireEvent.keyDown(editor, { ctrlKey: true, key: 'p' })).toBe(true);
    } finally {
      Object.assign(location, { pathname: '/chat' });
    }
    expect(
      fireEvent.keyDown(editor, {
        ctrlKey: true,
        key: 'Unidentified',
        code: 'KeyP',
      }),
    ).toBe(false);
    expect(screen.getByRole('combobox', { name: '快速查找' })).toBeTruthy();
  });

  it('单源失败可重试，切换工作区立即清除旧预览', async () => {
    (request as jest.Mock).mockRejectedValueOnce(new Error('offline'));
    const view = render(mount());
    search(launch());
    await list().findByRole('group', { name: '会话历史' });
    fireEvent.click(await screen.findByRole('button', { name: '重试' }));
    await list().findByRole('group', { name: '工作区文件' });
    fireEvent.click(screen.getByRole('button', { name: '并排打开' }));
    await screen.findByLabelText('并排预览');
    view.rerender(mount('ws2'));
    expect(screen.queryByLabelText('并排预览')).toBeNull();
  });

  it('不在没有工作区时发起查找', () => {
    render(mount(''));
    search(launch());
    expect(screen.getByRole('button', { name: '选择工作区' })).toBeTruthy();
    expect(request).not.toHaveBeenCalled();
    expect(searchMessages).not.toHaveBeenCalled();
  });

  it('替换查询时取消旧文件与任务请求，权限被拒时提供切换工作区入口', async () => {
    (request as jest.Mock).mockRejectedValueOnce({ response: { status: 403 } });
    render(mount());
    const box = launch();
    search(box, '旧查询');
    await screen.findByRole('button', { name: '选择工作区' });
    const calls = (request as jest.Mock).mock.calls;
    await waitFor(() => expect(calls.length).toBe(2));
    search(box);
    for (const [, options] of calls.slice(0, 2))
      expect(options.signal.aborted).toBe(true);
    await list().findByRole('group', { name: '工作区文件' });
    expect(screen.queryByRole('alert')).toBeNull();
  });
});
