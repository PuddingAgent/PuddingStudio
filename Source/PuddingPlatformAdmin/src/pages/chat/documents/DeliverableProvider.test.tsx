import {
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from '@testing-library/react';
import React from 'react';
import MessageItem from '../components/MessageItem';
import { DeliverableProvider } from './DeliverableProvider';
import { deliverablePath } from './deliverableLinks';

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
});
afterEach(() => {
  global.fetch = originalFetch;
});

describe('聊天交付物', () => {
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
    expect(screen.getByText('D:/Data/notes/报告 v2.md')).toBeTruthy();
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
  });

  it('展示只读接口返回的图片并允许放大', async () => {
    const content = 'data:image/png;base64,AAAA';
    request.mockResolvedValue(response({ kind: 'image', content }));
    render(reply('[原图](./a.png)'));
    fireEvent.click(screen.getByText('原图'));
    expect((await screen.findByAltText('a.png')).getAttribute('src')).toBe(
      content,
    );
    fireEvent.click(screen.getByTestId('zoomable-image'));
    expect(screen.getByTestId('image-preview-overlay')).toBeTruthy();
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
