import * as React from 'react';
import {
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from '@testing-library/react';
import { StudioProvider } from './StudioContext';
import { StudioWorkspace } from './StudioWorkspace';
import IntentConsole from '../components/IntentConsole';

jest.mock('./useTaskCatalog', () => ({
  useTaskCatalog: () => ({ tasks: [] }),
}));
jest.mock('@/components/tasks/useTaskOverview', () => ({
  useTaskOverview: () => false,
}));
jest.mock('../../workspace-tasks', () => ({ WorkspaceTasksPanel: () => null }));
jest.mock('./StudioTasks', () => ({
  __esModule: true,
  default: ({ studio }: { studio: import('./StudioContext').Studio }) => (
    <div data-testid="task-draft">{studio.view?.prefill?.description}</div>
  ),
}));
jest.mock('../components/CommandPalette', () => ({
  __esModule: true,
  COMMANDS: [],
  filterCommands: () => [],
  default: () => null,
}));
jest.mock('../components/ComposerActionMenu', () => () => null);
jest.mock('../components/DocumentPreview', () => ({
  DocumentPreview: ({ markdown }: { markdown: string }) => (
    <article>{markdown}</article>
  ),
}));

const originalFetch = global.fetch;
const originalWidth = window.innerWidth;
const request = jest.fn();
const send = jest.fn();
const response = (body: unknown, status = 200) => ({
  ok: status === 200,
  status,
  json: async () => body,
});
const rootId = 'server-root';
const workspaceId = 'ws';
const versionRef = 'm1';
const ref = (path: string) => ({
  workspaceId,
  rootId,
  resourceType: 'file',
  stableId: path,
  versionRef,
});
const entry = (path: string) => ({
  path,
  name: path.split('/').pop(),
  isDirectory: false,
  canPreview: true,
  canReadLines: true,
  resourceRef: ref(path),
});
const directory = { name: 'src', path: 'src', isDirectory: true };
let files: Record<string, string[]>;
function api(input: string) {
  const url = new URL(input, 'http://localhost');
  const params = url.searchParams;
  const path = params.get('path')!;
  if (url.pathname.endsWith('/tree')) {
    const list = Object.keys(files)
      .filter((p) => p.slice(0, Math.max(0, p.lastIndexOf('/'))) === path)
      .map(entry);
    return response({
      workspaceId,
      rootId,
      path,
      items: !path && files['src/demo.ts'] ? [directory, ...list] : list,
      nextOffset: null,
    });
  }
  if (url.pathname.endsWith('/preview'))
    return response({ kind: 'image', content: 'data:image/png;base64,YWJj' });
  const startLine = Number(params.get('startLine'));
  const totalLines = files[path].length;
  const endLine = Math.min(totalLines, Number(params.get('endLine')));
  return response({
    path,
    startLine,
    endLine,
    totalLines,
    content: files[path].slice(startLine - 1, endLine).join('\n'),
    resourceRef: { ...ref(path), anchor: { startLine, endLine } },
  });
}
beforeEach(() => {
  global.fetch = request.mockReset().mockImplementation(api);
  send.mockReset();
  files = {
    'src/demo.ts': [
      'before',
      'const x=1',
      'apiKey="fake test secret"',
      'after',
    ],
  };
  Object.defineProperty(window, 'innerWidth', {
    value: 1400,
    configurable: true,
  });
});
afterEach(() => {
  global.fetch = originalFetch;
  Object.defineProperty(window, 'innerWidth', {
    value: originalWidth,
    configurable: true,
  });
});
function mount() {
  render(
    <StudioProvider
      workspaceId="ws"
      sessionId={null}
      agentId="a"
      agents={[]}
      loading={false}
      onCreateWorkspace={jest.fn()}
    >
      <StudioWorkspace>
        <IntentConsole
          workspaceId="ws"
          inputValue="原草稿"
          onInputChange={jest.fn()}
          onKeyDown={jest.fn()}
          loading={false}
          onSend={send}
          onStop={jest.fn()}
          onExport={jest.fn()}
          disabled={false}
          tLimit={1000}
          tUsed={100}
          tPct={10}
          status="idle"
        />
      </StudioWorkspace>
    </StudioProvider>,
  );
  fireEvent.click(screen.getByRole('button', { name: '文件' }));
}
async function selectLines() {
  mount();
  fireEvent.click(await screen.findByText('src'));
  fireEvent.click(await screen.findByText('demo.ts'));
  const gutter = await screen.findByTestId('selectable-lines');
  fireEvent.click(within(gutter).getByText('2'));
  fireEvent.click(within(gutter).getByText('3'), { shiftKey: true });
  fireEvent.click(screen.getByText('添加到对话'));
  await screen.findByTestId('reference-chip');
}
it('懒加载、选择行段并定位，保留输入和焦点，普通提问只发已脱敏行段', async () => {
  await selectLines();
  expect(request.mock.calls.map((c) => c[0])).toEqual([
    expect.stringContaining('/tree?path=&offset=0&limit=100'),
    expect.stringContaining('/tree?path=src&rootId=server-root'),
    expect.stringContaining('versionRef=m1&startLine=1&endLine=500'),
    expect.stringContaining('versionRef=m1&startLine=2&endLine=3'),
  ]);
  expect(send).not.toHaveBeenCalled();
  const input = screen.getByTestId('chat-input') as HTMLTextAreaElement;
  input.focus();
  const chip = screen.getByRole('button', { name: /查看引用 demo.ts L2–3/ });
  fireEvent.mouseDown(chip);
  fireEvent.click(chip);
  await screen.findByTestId('line-band-anchor');
  expect(document.querySelectorAll('[data-anchor=true]')).toHaveLength(2);
  expect(document.activeElement).toBe(input);
  expect(input.value).toBe('原草稿');
  expect(screen.getByTestId('side-preview').getAttribute('data-narrow')).toBe(
    'false',
  );
  fireEvent.click(screen.getByTestId('chat-send'));
  await waitFor(() => expect(send).toHaveBeenCalledTimes(1));
  const [text, metadata] = send.mock.calls[0];
  expect(text).toContain('const x=1');
  expect(text).toContain('[已脱敏]');
  expect(text).not.toMatch(/before|after|fake test secret/);
  expect(JSON.parse(metadata.resourceRefs)[0]).toMatchObject({
    ...ref('src/demo.ts'),
    anchor: { startLine: 2, endLine: 3 },
  });
  expect(screen.queryByTestId('reference-chip')).toBeNull();
  expect(screen.queryByTestId('task-draft')).toBeNull();
});
it('版本冲突保留芯片与草稿，创建任务只预填定位', async () => {
  await selectLines();
  request.mockResolvedValue(response({}, 409));
  fireEvent.click(screen.getByTestId('chat-send'));
  await screen.findByText(/文件或项目目录已变更/);
  expect(send).not.toHaveBeenCalled();
  expect((screen.getByTestId('chat-input') as HTMLTextAreaElement).value).toBe(
    '原草稿',
  );
  fireEvent.click(screen.getByText('用引用创建任务'));
  expect(screen.getByTestId('task-draft').textContent).toContain(
    'src/demo.ts 第 2–3 行',
  );
  expect(screen.getByTestId('task-draft').textContent).not.toContain(
    'fake test secret',
  );
  fireEvent.click(screen.getByRole('button', { name: /移除引用/ }));
  expect(screen.queryByTestId('reference-chip')).toBeNull();
});
it('纯文档和窄屏隐藏代码控件，返回原稿', async () => {
  files = { '说明.md': ['# 说明'] };
  Object.defineProperty(window, 'innerWidth', { value: 480 });
  mount();
  fireEvent.click(await screen.findByText('说明.md'));
  expect(await screen.findByText('# 说明')).toBeTruthy();
  expect(screen.queryByTestId('selectable-lines')).toBeNull();
  expect(screen.queryByText('源码')).toBeNull();
  expect(screen.queryByTestId('file-drawer')).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: '返回对话' }));
  expect(screen.queryByTestId('side-preview')).toBeNull();
  expect((screen.getByTestId('chat-input') as HTMLTextAreaElement).value).toBe(
    '原草稿',
  );
});
it('双击打开资源标签，保留对话挂载', async () => {
  files = { 'demo.ts': ['code'] };
  mount();
  fireEvent.doubleClick(await screen.findByText('demo.ts'));
  expect(await screen.findByTestId('resource-tab')).toBeTruthy();
  await screen.findByTestId('selectable-lines');
  expect(screen.getByTestId('chat-input').closest('[hidden]')).toBeTruthy();
});
it('分页和筛选使用工作区根，筛选隐藏旧列表', async () => {
  request.mockResolvedValueOnce(
    response({
      workspaceId,
      rootId,
      path: '',
      items: [entry('one.txt')],
      nextOffset: 100,
    }),
  );
  files = { 'two.txt': ['content'] };
  mount();
  fireEvent.click(await screen.findByText('加载更多'));
  await screen.findByText('two.txt');
  expect(request.mock.calls[1][0]).toContain('rootId=server-root&offset=100');
  fireEvent.change(screen.getByLabelText('按文件名过滤'), {
    target: { value: 'two' },
  });
  await waitFor(() =>
    expect(request.mock.calls.at(-1)?.[0]).toContain('filter=two'),
  );
  expect(screen.queryByText('one.txt')).toBeNull();
});

it('快捷提问追加草稿，不触发发送或建单', async () => {
  files = { 'demo.ts': ['const x=1'] };
  mount();
  fireEvent.click(await screen.findByText('demo.ts'));
  fireEvent.click(await screen.findByText('快捷提问'));
  fireEvent.click(await screen.findByText('解释这段代码'));
  await screen.findByTestId('reference-chip');
  const input = screen.getByTestId('chat-input') as HTMLTextAreaElement;
  expect(input.value).toContain('原草稿');
  expect(input.value).toContain('不要创建任务');
  expect(send).not.toHaveBeenCalled();
  expect(screen.queryByTestId('task-draft')).toBeNull();
});
it('图片走现有预览接口，PDF 可在本机预览，不请求不存在的原始字节接口', async () => {
  files = { 'photo.png': [], '说明.pdf': [] };
  mount();
  fireEvent.click(await screen.findByText('photo.png'));
  await waitFor(() =>
    expect(document.querySelector('img[src^="data:image/png"]')).toBeTruthy(),
  );
  expect(request.mock.calls.at(-1)?.[0]).toContain(
    '/files/preview?path=photo.png',
  );
  fireEvent.click(screen.getByText('说明.pdf'));
  await screen.findByText('选择本机文件');
  const file = new File(['%PDF-1.7'], '说明.pdf', { type: 'application/pdf' });
  const slice = file.slice.bind(file);
  jest
    .spyOn(file, 'slice')
    .mockImplementation((start, end, type) =>
      end === 5
        ? ({ text: async () => '%PDF-' } as Blob)
        : slice(start, end, type),
    );
  const previous = URL.createObjectURL;
  const revoke = URL.revokeObjectURL;
  URL.createObjectURL = jest.fn(() => 'blob:local');
  URL.revokeObjectURL = jest.fn();
  try {
    fireEvent.change(screen.getByLabelText('选择本机 PDF'), {
      target: { files: [file] },
    });
    expect((await screen.findByTitle('PDF 预览')).getAttribute('src')).toBe(
      'blob:local',
    );
    fireEvent.click(screen.getByRole('button', { name: '关闭副栏' }));
    expect(URL.revokeObjectURL).toHaveBeenCalledWith('blob:local');
    expect(request).toHaveBeenCalledTimes(2);
  } finally {
    URL.createObjectURL = previous;
    URL.revokeObjectURL = revoke;
  }
});
