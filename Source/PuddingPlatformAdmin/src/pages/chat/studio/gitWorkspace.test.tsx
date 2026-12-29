import { fireEvent, render, screen, within } from '@testing-library/react';
import { request } from '@umijs/max';
import * as React from 'react';
import { StudioProvider } from './StudioContext';
import { StudioWorkspace } from './StudioWorkspace';

jest.mock('@umijs/max', () => ({ request: jest.fn(), useModel: () => ({}) }));
jest.mock('@/services/platform/api', () => ({
  listTaskCatalog: jest.fn(async () => ({ items: [] })),
}));
jest.mock('./StudioTasks', () => ({ default: () => null }));
jest.mock('./useTaskCatalog', () => ({
  useTaskCatalog: () => ({
    tasks: [],
    catalog: { complete: false },
    revision: 0,
  }),
}));
jest.mock('@/components/tasks/useTaskOverview', () => ({
  useTaskOverview: () => false,
}));
jest.mock('../../workspace-tasks', () => ({ WorkspaceTasksPanel: () => null }));
jest.mock('@monaco-editor/loader', () => ({
  config: jest.fn(),
  init: jest.fn(),
}));

const api = request as jest.Mock;
const originalWidth = window.innerWidth;
const originalFetch = global.fetch;
beforeEach(() => {
  global.fetch = jest
    .fn()
    .mockResolvedValue({
      ok: true,
      status: 200,
      json: async () => ({
        workspaceId: 'ws',
        rootId: 'r',
        path: '',
        items: [],
        nextOffset: null,
      }),
    });
  api.mockImplementation(async (url: string) => {
    const data = url.includes('/worktrees')
      ? { items: [] }
      : url.includes('/status')
        ? {
            changes: ['src/a.bin', 'src/b.bin'].map((path) => ({
              path,
              index: '.',
              workingTree: 'M',
            })),
          }
        : {
            kind: 'unstaged',
            binary: true,
            files: [new URL(url, location.href).searchParams.get('path')],
          };
    return { data, rootId: 'r', isRepository: true };
  });
});
afterEach(() => {
  Object.defineProperty(window, 'innerWidth', {
    value: originalWidth,
    configurable: true,
  });
  global.fetch = originalFetch;
  api.mockReset();
});
it.each([
  800, 1440,
])('%i 像素下从文件抽屉打开中央改动，保留筛选、支持连续切换、固定和关闭恢复', async (width) => {
  Object.defineProperty(window, 'innerWidth', {
    value: width,
    configurable: true,
  });
  render(
    <StudioProvider
      workspaceId="ws"
      agents={[]}
      sessionId="s"
      loading={false}
      onCreateWorkspace={jest.fn()}
      readOnly
    >
      <StudioWorkspace>
        <div>当前对话</div>
      </StudioWorkspace>
    </StudioProvider>,
  );
  fireEvent.click(screen.getByRole('button', { name: '文件' }));
  fireEvent.click(await screen.findByText('Git 仓库'));
  const drawer = screen.getByTestId('file-drawer');
  fireEvent.change(await within(drawer).findByLabelText('过滤文件'), {
    target: { value: '.bin' },
  });
  fireEvent.click(within(drawer).getByText('a.bin'));
  const center = within(screen.getByRole('tabpanel'));
  await center.findByText('src/a.bin');
  expect(center.getByText(/二进制文件/)).toBeTruthy();
  if (width < 1024) {
    expect(screen.queryByTestId('file-drawer')).toBeNull();
    fireEvent.click(center.getByLabelText('返回变更列表'));
    expect(
      ((await screen.findByLabelText('过滤文件')) as HTMLInputElement).value,
    ).toBe('.bin');
    fireEvent.click(screen.getByLabelText('关闭文件抽屉'));
  } else {
    expect(screen.getByTestId('file-drawer')).toBe(drawer);
    expect(drawer.querySelector('.git-detail')).toBeNull();
  }
  fireEvent.click(center.getByLabelText('下一文件'));
  await center.findByText('src/b.bin');
  fireEvent.click(center.getByLabelText('固定标签'));
  expect(
    screen.getByRole('tab', { selected: true }).getAttribute('aria-label'),
  ).not.toContain('预览');
  fireEvent.click(screen.getByRole('button', { name: /关闭 b.bin/ }));
  expect(screen.getByRole('tab', { selected: true }).textContent).toContain(
    '对话',
  );
});
