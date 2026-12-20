import {
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from '@testing-library/react';
import * as React from 'react';
import DeliverablePreviewPage from '../../deliverable-preview';
import MessageItem from '../components/MessageItem';
import { triggerDownload } from '../markdown/download';
import { DeliverableProvider } from './DeliverableProvider';
import { deliverablePath } from './deliverableLinks';

jest.mock('../markdown/download', () => ({
  ...jest.requireActual('../markdown/download'),
  triggerDownload: jest.fn(),
}));

const originalFetch = global.fetch;
const request = jest.fn();
const response = (body: unknown, status = 200) => ({
  ok: status === 200,
  status,
  json: async () => body,
});

function reply(text: string, workspaceId = 'default') {
  return (
    <DeliverableProvider workspaceId={workspaceId} sessionId="session">
      <MessageItem workspaceId={workspaceId} markdownText={text} />
    </DeliverableProvider>
  );
}

beforeEach(() => {
  global.fetch = request.mockReset();
  jest.mocked(triggerDownload).mockClear();
});
afterEach(() => {
  global.fetch = originalFetch;
  localStorage.removeItem('pudding.chat.deliverablePreviewWidth');
});

describe('聊天交付物', () => {
  it('新窗口读取原工作区文件，HTML 仍按源码展示，拒绝无效工作区', async () => {
    const originalUrl = window.location.href;
    const path = 'D:\\项目\\示例.html';
    const params = new URLSearchParams({ ws: '空间 A', path });
    request.mockResolvedValue(
      response({
        kind: 'code',
        language: 'markup',
        content: '<iframe></iframe>',
      }),
    );
    try {
      window.history.replaceState(
        null,
        '',
        `/admin/deliverable-preview#${params}`,
      );
      const page = render(<DeliverablePreviewPage />);
      expect(await screen.findByText('markup · 17 B')).toBeTruthy();
      expect(request.mock.calls[0][0]).toBe(
        `/api/workspaces/${encodeURIComponent('空间 A')}/files/preview?${new URLSearchParams({ path })}`,
      );
      expect(document.querySelector('iframe')).toBeNull();
      expect(screen.queryByRole('link', { name: '在新窗口打开' })).toBeNull();
      window.history.replaceState(
        null,
        '',
        '/admin/deliverable-preview#ws=..&path=x.md',
      );
      page.rerender(<DeliverablePreviewPage />);
      expect(screen.getByText(/预览链接不完整/)).toBeTruthy();
      expect(request).toHaveBeenCalledTimes(1);
    } finally {
      window.history.replaceState(null, '', originalUrl);
    }
  });

  it.each<[string, string | undefined]>([
    [
      'file:///D:/Data/notes/%E6%8A%A5%E5%91%8A%20v2.md#heading',
      'D:/Data/notes/报告 v2.md',
    ],
    ['D:%5CData%5Cdemo.cs', 'D:\\Data\\demo.cs'],
    ['./notes/plan.md', './notes/plan.md'],
    ['../outside.txt', '../outside.txt'],
    ['file:///D:/notes/%2e%2e/outside.txt', 'D:/notes/../outside.txt'],
    ['file://server/share/a.md', '//server/share/a.md'],
    ['https://example.com/file.txt', undefined],
    ['//cdn.example.com/view.js', undefined],
    ['/api/artifacts/a.png', undefined],
    ['#readme.md', undefined],
    ['javascript:evil.txt', undefined],
    ['mailto:a@b.md', undefined],
  ])('识别 %s', (value, expected) => {
    expect(deliverablePath(value)).toBe(expected);
  });

  it('消毒前识别 file 链接，点击后只向当前工作区读取并展示文档目录', async () => {
    request.mockResolvedValue(
      response({
        kind: 'markdown',
        content:
          '---\nauthor: hidden\n---\n# 计划\n正文\n\n<script>unsafe()</script>',
      }),
    );
    render(
      reply(
        '[报告](file:///D:/Data/notes/%E6%8A%A5%E5%91%8A%20v2.md)',
        'space 中文',
      ),
    );
    expect(document.querySelector('[href^="file:"]')).toBeNull();
    expect(request).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole('button', { name: '报告' }));
    expect(
      await screen.findByTestId('document-outline', {}, { timeout: 5000 }),
    ).toBeTruthy();
    expect(screen.getByRole('heading', { name: '计划' })).toBeTruthy();
    const drawer = within(screen.getByRole('dialog'));
    expect(drawer.getByTitle('D:/Data/notes/报告 v2.md').textContent).toBe(
      '报告 v2.md',
    );
    expect(screen.getByRole('button', { name: '复制路径' })).toBeTruthy();
    expect(screen.queryByTestId('document-preview-name')).toBeNull();
    const open = screen.getByRole('link', {
      name: '在新窗口打开',
    }) as HTMLAnchorElement;
    expect(open.pathname).toBe('/admin/deliverable-preview');
    expect(open.target).toBe('_blank');
    expect(open.rel).toBe('noopener noreferrer');
    const params = new URLSearchParams(open.hash.slice(1));
    expect(params.get('path')).toBe('D:/Data/notes/报告 v2.md');
    expect(params.get('ws')).toBe('space 中文');
    expect(screen.queryByText('author: hidden')).toBeNull();
    expect(document.querySelector('script')).toBeNull();
    const [url, options] = request.mock.calls[0];
    expect(url).toBe(
      '/api/workspaces/space%20%E4%B8%AD%E6%96%87/files/preview?path=D%3A%2FData%2Fnotes%2F%E6%8A%A5%E5%91%8A+v2.md',
    );
    expect(options.cache).toBe('no-store');
  });

  it.each([
    ['请看：D:\\Data\\notes\\plan.md。', 'D:\\Data\\notes\\plan.md'],
    [
      '请看 D:\\My Notes\\我的报告 v2.md 并确认',
      'D:\\My Notes\\我的报告 v2.md',
    ],
    ['报告在 file:///D:/notes/plan.md', 'D:/notes/plan.md'],
    ['notes/plan.md', 'notes/plan.md'],
    ['`D:\\Data\\我 的报告.txt`', 'D:\\Data\\我 的报告.txt'],
    ['[文件](D:\\Data\\notes\\plan.md)', 'D:\\Data\\notes\\plan.md'],
    ['![原图](./images/a.png)', './images/a.png'],
    ['[`报告`](notes/plan.md)', 'notes/plan.md'],
  ])('支持裸路径、行内路径和链接 %s', async (markdown, path) => {
    request.mockResolvedValue(
      response({ kind: 'text', content: '<img src="inert">' }),
    );
    render(reply(markdown));
    fireEvent.click(screen.getByRole('button'));
    expect(await screen.findByText('<img src="inert">')).toBeTruthy();
    expect(document.querySelector('img')).toBeNull();
    expect(
      new URL(request.mock.calls[0][0], location.href).searchParams.get('path'),
    ).toBe(path);
  });

  it('不改写网页、锚点、公式和现有链接标签，危险协议保持被拦截', () => {
    render(
      reply(
        '[notes/a.md](https://example.com/a.md) [标题](#title) [危险](javascript:evil.txt) $a.md$ `user.name`',
      ),
    );
    expect(
      screen.getByRole('link', { name: 'notes/a.md' }).getAttribute('href'),
    ).toBe('https://example.com/a.md');
    expect(
      screen.getByRole('link', { name: '标题' }).getAttribute('href'),
    ).toBe('#title');
    expect(document.querySelector('[href^="javascript:"]')).toBeNull();
    expect(screen.queryByRole('button')).toBeNull();
  });

  it('按可用窗口调宽、记住用户选择，全屏和缩小窗口不覆盖宽度或重新读文件', async () => {
    const originalWidth = window.innerWidth;
    const resize = (width: number) => {
      Object.defineProperty(window, 'innerWidth', {
        value: width,
        configurable: true,
      });
      fireEvent(window, new Event('resize'));
    };
    const width = () =>
      screen.getByTestId('side-panel-resizer').getAttribute('aria-valuenow');
    const click = (name: string) =>
      fireEvent.click(screen.getByRole('button', { name }));
    try {
      resize(1920);
      request.mockResolvedValue(response({ kind: 'text', content: '你好' }));
      render(reply('[文件](note.txt)'));
      click('文件');
      expect(await screen.findByText('纯文本 · 6 B')).toBeTruthy();
      expect(width()).toBe('1152');
      click('半屏');
      expect(width()).toBe('960');
      fireEvent.keyDown(screen.getByTestId('side-panel-resizer'), {
        key: 'ArrowLeft',
      });
      expect(width()).toBe('976');
      click('全屏');
      expect(screen.queryByTestId('side-panel-resizer')).toBeNull();
      click('退出全屏');
      expect(width()).toBe('976');
      resize(375);
      expect(screen.queryByTestId('side-panel-resizer')).toBeNull();
      resize(1280);
      expect(width()).toBe('976');
      expect(request).toHaveBeenCalledTimes(1);
      click('关闭预览');
      click('文件');
      await screen.findByText('纯文本 · 6 B');
      expect(width()).toBe('976');
    } finally {
      resize(originalWidth);
    }
  });

  it('显示真实修改时间，下载原始 Markdown，保留文件头和中文', async () => {
    const content = '---\nauthor: test\n---\n# 中文';
    request.mockResolvedValue({
      ...response({ kind: 'markdown', content }),
      headers: {
        get: (name: string) =>
          name === 'Last-Modified' ? 'Wed, 01 Jul 2026 08:00:00 GMT' : null,
      },
    });
    render(reply('[文件](notes/报告.md)'));
    fireEvent.click(screen.getByText('文件'));
    expect(await screen.findByText(/Markdown · .*修改于 .*2026/)).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: '下载' }));
    const { filename, blob } = jest.mocked(triggerDownload).mock.calls[0][0];
    expect(filename).toBe('报告.md');
    expect(blob.type).toBe('text/markdown;charset=utf-8');
    expect(blob.size).toBe(new Blob([content]).size);
  });

  it('代码文件高亮并把 HTML 当作源码显示', async () => {
    request.mockResolvedValue(
      response({
        kind: 'code',
        language: 'typescript',
        content: 'const s: string = "<iframe>";',
      }),
    );
    render(reply('[文件](src/demo.ts)'));
    fireEvent.click(screen.getByText('文件'));
    const dialog = await screen.findByRole('dialog');
    await waitFor(() =>
      expect(
        dialog.querySelector('code.language-typescript .token.keyword')
          ?.textContent,
      ).toBe('const'),
    );
    expect(dialog.querySelector('iframe')).toBeNull();
  });

  it('代码片段在本地高亮，围栏内的路径保持原样', async () => {
    render(reply('```python\nprint("notes/file.md")\n```'));
    expect(screen.queryByTitle('notes/file.md')).toBeNull();
    fireEvent.click(screen.getByText('预览代码'));
    const dialog = await screen.findByRole('dialog');
    await waitFor(() =>
      expect(
        dialog.querySelector('code.language-python .token.string'),
      ).toBeTruthy(),
    );
    expect(request).not.toHaveBeenCalled();
    expect(screen.queryByRole('button', { name: '复制路径' })).toBeNull();
    expect(screen.queryByRole('link', { name: '在新窗口打开' })).toBeNull();
  });

  it('展示只读接口返回的图片并允许放大', async () => {
    const content = 'data:image/png;base64,AAAA';
    request.mockResolvedValue(response({ kind: 'image', content }));
    render(reply('[原图](./a.png)'));
    fireEvent.click(screen.getByText('原图'));
    expect((await screen.findByAltText('a.png')).getAttribute('src')).toBe(
      content,
    );
    expect(screen.getByText('PNG · 3 B')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: '下载' }));
    const { filename, blob } = jest.mocked(triggerDownload).mock.calls[0][0];
    expect(filename).toBe('a.png');
    expect(blob.type).toBe('image/png');
    expect(blob.size).toBe(3);
    fireEvent.click(screen.getByTestId('zoomable-image'));
    expect(screen.getByTestId('image-preview-overlay')).toBeTruthy();
    fireEvent.keyDown(screen.getByTestId('image-preview-close'), {
      key: 'Escape',
      keyCode: 27,
    });
    expect(screen.queryByTestId('image-preview-overlay')).toBeNull();
    expect(screen.getByRole('dialog')).toBeTruthy();
  });

  it('图片不允许 SVG、损坏的 base64 或可执行 URL 进入预览与下载', async () => {
    for (const content of [
      'data:image/svg+xml;base64,AAAA',
      'data:image/png;base64,1',
      'javascript:void(0)',
    ]) {
      request.mockResolvedValueOnce(response({ kind: 'image', content }));
      const view = render(reply('[原图](./a.png)'));
      fireEvent.click(screen.getByText('原图'));
      expect(await screen.findByText('无法识别文件内容')).toBeTruthy();
      expect(screen.queryByRole('button', { name: '下载' })).toBeNull();
      expect(screen.queryByTestId('zoomable-image')).toBeNull();
      view.unmount();
    }
  });

  it('明确显示越界和不存在，重试期间不展示旧文件', async () => {
    request
      .mockResolvedValueOnce(response({ message: '路径超出工作区' }, 400))
      .mockResolvedValueOnce(response(null, 404));
    render(reply('[文件](../test.txt)'));
    fireEvent.click(screen.getByText('文件'));
    expect(await screen.findByText('路径超出工作区')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: /重\s*试/ }));
    expect(await screen.findByText('文件不存在或没有访问权限')).toBeTruthy();
    expect(request).toHaveBeenCalledTimes(2);
  });

  it('切换工作区时取消读取，绝不在新工作区重放旧请求', async () => {
    request.mockReturnValue(new Promise(() => {}));
    const view = render(reply('[文件](note.md)'));
    fireEvent.click(screen.getByText('文件'));
    await waitFor(() => expect(request).toHaveBeenCalledTimes(1));
    const { signal } = request.mock.calls[0][1];
    view.rerender(reply('下一条消息'));
    expect(
      within(screen.getByRole('dialog')).getByText('note.md'),
    ).toBeTruthy();
    view.rerender(reply('另一工作区', 'other'));
    expect(signal.aborted).toBe(true);
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(request).toHaveBeenCalledTimes(1);
  });
});
