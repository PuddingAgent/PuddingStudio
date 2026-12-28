import '@ant-design/v5-patch-for-react-19';
import {
  act,
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from '@testing-library/react';
import { message } from 'antd';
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
        `/api/workspaces/${encodeURIComponent('空间 A')}/files/preview?${new URLSearchParams({ path, extended: 'true' })}`,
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
      '/api/workspaces/space%20%E4%B8%AD%E6%96%87/files/preview?path=D%3A%2FData%2Fnotes%2F%E6%8A%A5%E5%91%8A+v2.md&extended=true',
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
      resize(768);
      expect(width()).toBe('720');
      resize(767);
      expect(screen.queryByTestId('side-panel-resizer')).toBeNull();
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
    const original = new Blob(['\uFEFF' + content.replaceAll('\n', '\r\n')]);
    request.mockResolvedValueOnce({
      ...response({ kind: 'markdown', content }),
      headers: {
        get: (name: string) =>
          name === 'Last-Modified' ? 'Wed, 01 Jul 2026 08:00:00 GMT' : null,
      },
    });
    request.mockResolvedValueOnce({ ok: true, blob: async () => original });
    render(reply('[文件](notes/报告.md)'));
    fireEvent.click(screen.getByText('文件'));
    expect(await screen.findByText(/Markdown · .*修改于 .*2026/)).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: '下载' }));
    await waitFor(() => expect(triggerDownload).toHaveBeenCalledTimes(1));
    expect(request.mock.calls[1][0]).toBe(
      '/api/workspaces/default/files/download?path=notes%2F%E6%8A%A5%E5%91%8A.md',
    );
    const { filename, blob } = jest.mocked(triggerDownload).mock.calls[0][0];
    expect(filename).toBe('报告.md');
    expect(blob).toBe(original);
  });

  it('预览返回 415 后可从错误区下载原件，保留中文附件名和原始字节', async () => {
    const original = new Blob([new Uint8Array([0x50, 0x4b, 0, 0xff])]);
    const path = '交付物/资料 + 1.zip';
    const name = '资料包 + 终稿.zip';
    request
      .mockResolvedValueOnce(
        response(
          {
            fileName: '原始资料包.zip',
            size: 2048,
            lastModifiedUtc: '2026-01-01T00:00:00Z',
            downloadable: true,
          },
          415,
        ),
      )
      .mockResolvedValueOnce({
        ok: true,
        headers: new Headers({
          'Content-Disposition': `attachment; filename="file.zip"; filename*=UTF-8''${encodeURIComponent(name)}`,
        }),
        blob: async () => original,
      });
    render(reply(`[压缩包](${encodeURI(path)})`, '空间 A'));
    fireEvent.click(screen.getByText('压缩包'));
    expect(await screen.findByText('暂不支持预览该文件格式')).toBeTruthy();
    const card = within(screen.getByRole('region', { name: '文件信息' }));
    expect(card.getByText('原始资料包.zip')).toBeTruthy();
    expect(card.getByText(/ZIP · 2.0 KB · 修改于 .*2026/)).toBeTruthy();
    expect(card.getByRole('button', { name: '复制路径' })).toBeTruthy();
    expect(screen.getByRole('button', { name: '下载' })).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: '下载文件' }));
    await waitFor(() => expect(triggerDownload).toHaveBeenCalledTimes(1));
    expect(request.mock.calls[1][0]).toBe(
      `/api/workspaces/${encodeURIComponent('空间 A')}/files/download?${new URLSearchParams({ path })}`,
    );
    expect(request.mock.calls[1][1].cache).toBe('no-store');
    const { filename, blob } = jest.mocked(triggerDownload).mock.calls[0][0];
    expect(filename).toBe(name);
    expect(blob).toBe(original);
  });

  it.each([
    ['audio', 'wav', '音频播放'],
    ['video', 'webm', '视频播放'],
  ])('用同源短效地址播放 %s，播放地址不含登录信息或路径', async (mediaType, ext, label) => {
    const path = `目录/样本.${ext}`;
    localStorage.setItem('pudding_token', 'test-only');
    try {
      request
        .mockResolvedValueOnce(
          response({ kind: 'media', meta: { mediaType, size: 4096 } }),
        )
        .mockResolvedValueOnce(
          response({
            ticket: 'short+/=',
            expiresIn: 60,
            disposition: 'inline',
          }),
        );
      render(reply(path, '空间 A'));
      fireEvent.click(screen.getByText(path));
      const player = await screen.findByLabelText(label);
      expect(player.localName).toBe(mediaType);
      expect(player.hasAttribute('controls')).toBe(true);
      const base = `/api/workspaces/${encodeURIComponent('空间 A')}/files`;
      expect(request.mock.calls[0][0]).toBe(
        `${base}/preview?${new URLSearchParams({ path, extended: 'true' })}`,
      );
      expect(request.mock.calls[1][0]).toBe(`${base}/download-ticket`);
      const options = request.mock.calls[1][1];
      expect(options).toMatchObject({
        method: 'POST',
        cache: 'no-store',
        headers: {
          Authorization: 'Bearer test-only',
          'Content-Type': 'application/json',
        },
      });
      expect(JSON.parse(options.body)).toEqual({ path, disposition: 'inline' });
      expect(player.getAttribute('src')).toBe(
        `${base}/download?ticket=short%2B%2F%3D`,
      );
      expect(request).toHaveBeenCalledTimes(2);
      fireEvent.error(player);
      expect(await screen.findByText(/暂时无法播放/)).toBeTruthy();
      expect(screen.queryByLabelText(label)).toBeNull();
      expect(screen.getByRole('button', { name: '下载文件' })).toBeTruthy();
    } finally {
      localStorage.removeItem('pudding_token');
    }
  });

  it('过期后拖动失败会重新取票并恢复播放位置', async () => {
    const ticket = (value: string) =>
      response({ ticket: value, disposition: 'inline', expiresIn: 60 });
    request
      .mockResolvedValueOnce(
        response({ kind: 'media', meta: { mediaType: 'video', size: 1024 } }),
      )
      .mockResolvedValueOnce(ticket('first'))
      .mockResolvedValueOnce(ticket('second'));
    render(reply('目录/样本.mp4'));
    fireEvent.click(screen.getByText('目录/样本.mp4'));
    const player = await screen.findByLabelText<HTMLVideoElement>('视频播放');
    player.currentTime = 42;
    const clock = jest.spyOn(Date, 'now').mockReturnValue(Date.now() + 61000);
    try {
      fireEvent.error(player);
      const renewed =
        await screen.findByLabelText<HTMLVideoElement>('视频播放');
      expect(renewed.getAttribute('src')).toBe(
        '/api/workspaces/default/files/download?ticket=second',
      );
      fireEvent.loadedMetadata(renewed);
      expect(renewed.currentTime).toBe(42);
      expect(request).toHaveBeenCalledTimes(3);
    } finally {
      clock.mockRestore();
    }
  });

  it.each([
    response({ message: 'internal error' }, 429),
    response({ ticket: 'ignored', expiresIn: 60, disposition: 'attachment' }),
    response({ ticket: '', expiresIn: 60, disposition: 'inline' }),
  ])('无法取到可播放地址时保留原件下载和重试', async (ticketResponse) => {
    request
      .mockResolvedValueOnce(
        response({ kind: 'media', meta: { mediaType: 'audio', size: 1024 } }),
      )
      .mockResolvedValueOnce(ticketResponse)
      .mockResolvedValueOnce({
        ok: true,
        blob: async () => new Blob(['original']),
      });
    render(reply('目录/a.mp3'));
    fireEvent.click(screen.getByText('目录/a.mp3'));
    const card = within(
      await screen.findByRole('region', { name: '文件信息' }),
    );
    expect(card.getByText('MP3 · 1.0 KB')).toBeTruthy();
    expect(card.getByRole('button', { name: /重\s*试/ })).toBeTruthy();
    expect(document.querySelector('audio,video')).toBeNull();
    fireEvent.click(card.getByRole('button', { name: '下载文件' }));
    await waitFor(() => expect(triggerDownload).toHaveBeenCalledTimes(1));
    expect(request.mock.calls[2][0]).toBe(
      `/api/workspaces/default/files/download?${new URLSearchParams({ path: '目录/a.mp3' })}`,
    );
  });

  it('关闭预览会取消取票', async () => {
    request
      .mockResolvedValueOnce(
        response({ kind: 'media', meta: { mediaType: 'audio', size: 10 } }),
      )
      .mockReturnValueOnce(new Promise(() => {}));
    render(reply('目录/a.mp3'));
    fireEvent.click(screen.getByText('目录/a.mp3'));
    await waitFor(() => expect(request).toHaveBeenCalledTimes(2));
    fireEvent.click(screen.getByRole('button', { name: '关闭预览' }));
    expect(request.mock.calls[1][1].signal.aborted).toBe(true);
  });

  it('ZIP 清单只展示名称和大小，保留重名与截断提示，仅下载完整压缩包', async () => {
    const name = '../<img src=x>.txt';
    const blob = new Blob(['PK']);
    request
      .mockResolvedValueOnce(
        response({
          kind: 'archive',
          content: [
            { name, size: 2048, compressedSize: 128 },
            { name, size: 0, compressedSize: 0 },
            { name: 'https://example.org/a', size: 1, compressedSize: 1 },
          ],
          totalEntries: 222,
          truncated: true,
        }),
      )
      .mockResolvedValueOnce({ ok: true, blob: async () => blob });
    render(reply('目录/资料.zip'));
    fireEvent.click(screen.getByText('目录/资料.zip'));
    const table = await screen.findByRole('table', { name: '压缩包目录' });
    expect(within(table).getAllByText(name)).toHaveLength(2);
    expect(within(table).getByText('2.0 KB')).toBeTruthy();
    expect(within(table).getByText('128 B')).toBeTruthy();
    expect(within(table).getByText(/共 222 项，仅显示前 3 项/)).toBeTruthy();
    expect(table.querySelector('button,a,img')).toBeNull();
    expect(within(screen.getByRole('dialog')).queryByRole('link')).toBeNull();
    expect(request).toHaveBeenCalledTimes(1);
    fireEvent.click(screen.getByRole('button', { name: '下载压缩包' }));
    await waitFor(() =>
      expect(triggerDownload).toHaveBeenCalledWith({
        filename: '资料.zip',
        blob,
      }),
    );
    expect(request.mock.calls[1][0]).toBe(
      `/api/workspaces/default/files/download?${new URLSearchParams({ path: '目录/资料.zip' })}`,
    );
  });

  it('空压缩包给出说明并保留下载', async () => {
    request.mockResolvedValueOnce(
      response({ kind: 'archive', content: [], totalEntries: 0 }),
    );
    render(reply('目录/空.zip'));
    fireEvent.click(screen.getByText('目录/空.zip'));
    expect(await screen.findByText(/压缩包里没有文件/)).toBeTruthy();
    expect(screen.getByRole('button', { name: '下载压缩包' })).toBeTruthy();
  });

  it('Office 提取的标题和表格按 Markdown 渲染，下载时取原始文档', async () => {
    const original = new Blob(['PK']);
    request
      .mockResolvedValueOnce(
        response({
          kind: 'office',
          content:
            '# 月报\n\n|月份|销量|\n|---|---|\n|六月|300|\n\n<script>x()</script><iframe></iframe>',
        }),
      )
      .mockResolvedValueOnce({ ok: true, blob: async () => original });
    render(reply('交付物/报告.docx'));
    fireEvent.click(screen.getByText('交付物/报告.docx'));
    expect(await screen.findByRole('heading', { name: '月报' })).toBeTruthy();
    expect(screen.getByRole('cell', { name: '六月' })).toBeTruthy();
    expect(screen.getByText(/由 Office 提取的文本/)).toBeTruthy();
    expect(document.querySelector('iframe,script')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: '下载' }));
    await waitFor(() => expect(triggerDownload).toHaveBeenCalledTimes(1));
    expect(jest.mocked(triggerDownload).mock.calls[0][0].blob).toBe(original);
  });

  it('下载失败时保留预览，用户可再次下载', async () => {
    request
      .mockResolvedValueOnce(response({ kind: 'text', content: '预览正文' }))
      .mockRejectedValueOnce(new TypeError('Failed to fetch'))
      .mockResolvedValueOnce({
        ok: true,
        blob: async () => new Blob(['原件']),
      });
    render(reply('[文件](note.txt)'));
    fireEvent.click(screen.getByText('文件'));
    await screen.findByText('预览正文');
    const button = screen.getByRole('button', { name: '下载' });
    try {
      fireEvent.click(button);
      await screen.findByText('下载失败，请检查网络后重试');
      expect(triggerDownload).not.toHaveBeenCalled();
      expect(screen.getByText('预览正文')).toBeTruthy();
      fireEvent.click(button);
      await waitFor(() => expect(triggerDownload).toHaveBeenCalledTimes(1));
      expect(request).toHaveBeenCalledTimes(3);
    } finally {
      await act(async () => {
        message.destroy();
      });
    }
  });

  it.each(['csv', 'tsv'])('%s 按纯文本展示并保留分隔符', async (language) => {
    const content = ['甲', '<b>乙</b>'].join(language === 'csv' ? ',' : '\t');
    request.mockResolvedValue(response({ kind: 'text', language, content }));
    render(reply(`[数据](data.${language})`));
    fireEvent.click(screen.getByText('数据'));
    const dialog = await screen.findByRole('dialog');
    const table = await screen.findByRole('table', { name: '文件表格' });
    expect(within(table).getByText('<b>乙</b>')).toBeTruthy();
    fireEvent.click(screen.getByText('原文'));
    await waitFor(() =>
      expect(dialog.querySelector('pre')?.textContent).toBe(content),
    );
  });

  it('CSV 表格展示前 500 行并提示如何获取完整内容', async () => {
    request.mockResolvedValue(
      response({
        kind: 'text',
        language: 'csv',
        content: Array.from({ length: 501 }, (_, i) => `数据${i + 1}`).join(
          '\n',
        ),
      }),
    );
    render(reply('[数据](items.csv)'));
    fireEvent.click(screen.getByText('数据'));
    const table = await screen.findByRole('table');
    expect(table.querySelectorAll('tr')).toHaveLength(500);
    expect(screen.queryByText('数据501')).toBeNull();
    expect(screen.getByText(/最多显示 500 行/)).toBeTruthy();
  });

  it('413 保留预览失败原因并允许下载原文件', async () => {
    request
      .mockResolvedValueOnce(
        response({ message: 'preview_size_exceeded' }, 413),
      )
      .mockResolvedValueOnce({
        ok: true,
        blob: async () => new Blob(['large']),
      });
    render(reply('[文档](large.docx)'));
    fireEvent.click(screen.getByText('文档'));
    await screen.findByText('文件超过预览大小上限');
    expect(screen.queryByText(/preview_size_exceeded/)).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: '下载原文件' }));
    await waitFor(() => expect(triggerDownload).toHaveBeenCalledTimes(1));
    expect(request.mock.calls[1][0]).toBe(
      '/api/workspaces/default/files/download?path=large.docx',
    );
  });

  it('新增裸路径仅提供文件预览或下载，不执行程序或改写其他后缀', () => {
    const files =
      'docx xlsx pptx pdf csv json zip mp4 webm mp3 wav ogg m4a aac flac exe msi'
        .split(' ')
        .map((ext) => '目录/交付.' + ext);
    render(reply([...files, '其他.bin', '其他.bat', '其他.msi2'].join(' ')));
    expect(screen.getAllByRole('button').map((el) => el.textContent)).toEqual(
      files,
    );
    expect(request).not.toHaveBeenCalled();
  });

  it.each([
    ['超限', 'inline', 'application/pdf', '%PDF-1.7', 33554433, '下载原文件'],
    [
      '降级附件',
      'attachment',
      'application/octet-stream',
      '%PDF-1.7',
      8,
      '下载文件',
    ],
    ['伪装文件', 'inline', 'application/pdf', '<html>', 6, '下载文件'],
  ] as const)('PDF %s 时不内嵌并提供下载', async (_, disposition, type, body, size, label) => {
    const blob = jest.fn(async () => new Blob([body], { type }));
    request.mockResolvedValue({
      ok: true,
      headers: new Headers({
        'Content-Type': type,
        'Content-Disposition': disposition,
        'Content-Length': String(size),
      }),
      blob,
    });
    render(reply('[文件](notes/test.pdf)'));
    fireEvent.click(screen.getByText('文件'));
    expect(await screen.findByRole('button', { name: label })).toBeTruthy();
    expect(screen.queryByTitle('PDF 预览')).toBeNull();
    if (size > 33554432 || disposition === 'attachment')
      expect(blob).not.toHaveBeenCalled();
    expect(triggerDownload).not.toHaveBeenCalled();
  });

  it('JSON 以代码高亮展示', async () => {
    request.mockResolvedValue(
      response({ kind: 'code', language: 'json', content: '{"ok": true}' }),
    );
    render(reply('[数据](data.json)'));
    fireEvent.click(screen.getByText('数据'));
    const dialog = await screen.findByRole('dialog');
    await waitFor(() =>
      expect(
        dialog.querySelector('code.language-json .token.property')?.textContent,
      ).toBe('"ok"'),
    );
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
    fireEvent.click(screen.getByRole('button', { name: '下载' }));
    expect(triggerDownload).toHaveBeenCalledWith({
      filename: 'snippet.txt',
      blob: expect.any(Blob),
    });
    expect(request).not.toHaveBeenCalled();
  });

  it('展示只读接口返回的图片并允许放大', async () => {
    const content = 'data:image/png;base64,AAAA';
    const original = new Blob([new Uint8Array([1, 2, 3, 4])], {
      type: 'image/png',
    });
    request
      .mockResolvedValueOnce(response({ kind: 'image', content }))
      .mockResolvedValueOnce({ ok: true, blob: async () => original });
    render(reply('[原图](./a.png)'));
    fireEvent.click(screen.getByText('原图'));
    expect((await screen.findByAltText('a.png')).getAttribute('src')).toBe(
      content,
    );
    expect(screen.getByText('PNG · 3 B')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: '下载' }));
    await waitFor(() => expect(triggerDownload).toHaveBeenCalledTimes(1));
    const { filename, blob } = jest.mocked(triggerDownload).mock.calls[0][0];
    expect(filename).toBe('a.png');
    expect(blob).toBe(original);
    fireEvent.click(screen.getByTestId('zoomable-image'));
    expect(screen.getByTestId('image-preview-overlay')).toBeTruthy();
    fireEvent.keyDown(screen.getByTestId('image-preview-close'), {
      key: 'Escape',
      keyCode: 27,
    });
    expect(screen.queryByTestId('image-preview-overlay')).toBeNull();
    expect(screen.getByRole('dialog')).toBeTruthy();
  });

  it('不渲染无效图片，也不会把危险预览内容当作下载数据', async () => {
    for (const content of [
      'data:image/svg+xml;base64,AAAA',
      'data:image/png;base64,1',
      'javascript:void(0)',
    ]) {
      request.mockResolvedValueOnce(response({ kind: 'image', content }));
      const view = render(reply('[原图](./a.png)'));
      fireEvent.click(screen.getByText('原图'));
      expect(await screen.findByText('无法识别文件内容')).toBeTruthy();
      expect(triggerDownload).not.toHaveBeenCalled();
      expect(screen.queryByTestId('zoomable-image')).toBeNull();
      view.unmount();
    }
  });

  it('明确显示越界和不存在，重试期间不展示旧文件', async () => {
    request
      .mockResolvedValueOnce(
        response({ message: 'invalidPath: rootId=internal' }, 400),
      )
      .mockResolvedValueOnce(response(null, 404));
    render(reply('[文件](../test.txt)'));
    fireEvent.click(screen.getByText('文件'));
    expect(await screen.findByText('路径无效或超出当前工作区')).toBeTruthy();
    expect(screen.queryByText(/rootId/)).toBeNull();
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
