import * as React from 'react';
import {
  act,
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from '@testing-library/react';
import { history } from '@umijs/max';
import { searchMessages, searchMemoryNotes } from '@/services/platform/api';
import { GlobalSearchProvider, useSearchScope } from './index';
import SearchPanel from './SearchPanel';

jest.mock('react-markdown', () => ({
  __esModule: true,
  default: ({ children }: { children: string }) => <div>{children}</div>,
}));
jest.mock('remark-gfm', () => ({ __esModule: true, default: () => null }));
jest.mock('@umijs/max', () => ({
  history: {
    location: { pathname: '/chat', search: '' },
    push: jest.fn(),
    listen: () => () => {},
  },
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
