import * as React from 'react';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import { request } from '@umijs/max';
import Notebook from './Notebook';
jest.mock('@umijs/max', () => ({ request: jest.fn() }));
jest.mock('react-markdown', () => ({
  __esModule: true,
  default: ({ children }: { children: string }) => <div>{children}</div>,
}));
jest.mock('remark-gfm', () => ({ __esModule: true, default: () => null }));
jest.mock('@/services/platform/api', () => ({
  listAgentMemorySources: async () => [],
  listAgentMemoryPointers: async () => ({ outgoing: [], backlinks: [] }),
}));
const root = { kind: 'library', id: 'root', title: '资料库', updatedAt: 1 };
const page = {
  kind: 'note',
  id: 'memo',
  title: '部署决策',
  updatedAt: 2,
  parentId: 'root',
  importance: 0.95,
};
beforeEach(() => {
  (request as jest.Mock)
    .mockReset()
    .mockImplementation(
      async (url: string, opts: { method?: string; data?: object }) => {
        if (url.endsWith('/materials')) return {
          total: 1, items: [{ chapterId: 'raw', createdAt: 1, content: '此前的临时记录' }],
        };
        if (url.endsWith('/outline')) return [root, page];
        if (url.endsWith('/links')) return { edges: [], source: {} };
        if (url.endsWith('/root')) return { ...root, content: '根页正文' };
        if (opts.method === 'PUT') return { ...page, ...opts.data };
        return { ...page, content: '决策正文' };
      },
    );
  render(
    <Notebook
      workspaceId="ws"
      agentId="a"
      toolbar={null}
      extras={null}
      onDirty={jest.fn()}
    />,
  );
});
test('星标过滤使用真实页面，根页可阅读', async () => {
  expect(await screen.findByText('决策正文')).toBeTruthy();
  fireEvent.click(screen.getByText('重要记忆'));
  expect(screen.getByRole('button', { name: /部署决策 资料库/ })).toBeTruthy();
  fireEvent.click(screen.getByText('全部页面'));
  fireEvent.click(screen.getByTitle('资料库'));
  expect(await screen.findByText('根页正文')).toBeTruthy();
});
test('Markdown 编辑、预览和保存使用原页版本', async () => {
  fireEvent.click(await screen.findByRole('button', { name: /编\s*辑/ }));
  fireEvent.change(screen.getByLabelText('Markdown 正文'), {
    target: { value: '# 新决策' },
  });
  fireEvent.click(screen.getByText('预览'));
  expect(screen.getByText('# 新决策')).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: /保\s*存/ }));
  await waitFor(() =>
    expect(request).toHaveBeenCalledWith(
      '/api/admin/memory-notes/ws/a/document/note/memo',
      expect.objectContaining({
        method: 'PUT',
        data: { title: '部署决策', content: '# 新决策', updatedAt: 2 },
      }),
    ),
  );
});

test('历史素材按需读取，原始记录不混入目录和正文', async () => {
  expect(await screen.findByText('决策正文')).toBeTruthy();
  expect(screen.queryByText('此前的临时记录')).toBeNull();
  fireEvent.click(screen.getByText('历史素材'));
  expect(await screen.findByText('此前的临时记录')).toBeTruthy();
  expect(request).toHaveBeenCalledWith(
    '/api/admin/memory-notes/ws/a/materials',
    expect.objectContaining({ params: expect.objectContaining({ offset: 0 }) }),
  );
});
