import { triggerDownload } from '../markdown/download';
import { downloadWorkspaceFile } from './downloadFile';
import { loadFile, parseDelimited } from './previewFile';

jest.mock('../markdown/download', () => ({
  ...jest.requireActual('../markdown/download'),
  triggerDownload: jest.fn(),
}));

const originalFetch = global.fetch;
const request = jest.fn();
beforeEach(() => {
  global.fetch = request.mockReset();
  jest.mocked(triggerDownload).mockClear();
});
afterEach(() => {
  global.fetch = originalFetch;
  localStorage.removeItem('pudding_token');
});

it.each([
  ['office', 'docx', '# 报告'],
  ['text', 'csv', '姓名,城市'],
  ['text', 'tsv', '姓名\t城市'],
  ['code', 'json', '{"name":"小王"}'],
])('接受 %s 预览并保留 %s 的语言和内容', async (kind, language, content) => {
  const data = { kind, language, content };
  request.mockResolvedValue({ ok: true, json: async () => data });
  await expect(
    loadFile('ws', `a.${language}`, new AbortController().signal),
  ).resolves.toMatchObject(data);
});

it('拒绝未约定的预览类型', async () => {
  request.mockResolvedValue({
    ok: true,
    json: async () => ({ kind: 'html', content: '<iframe>' }),
  });
  await expect(
    loadFile('ws', 'a.html', new AbortController().signal),
  ).rejects.toThrow('无法识别文件内容');
});

it('下载携带鉴权头，附件名编码无效时清理并使用原文件名', async () => {
  localStorage.setItem('pudding_token', 'test-only');
  request.mockResolvedValue({
    ok: true,
    headers: { get: () => "attachment; filename*=UTF-8''%ZZ" },
    blob: async () => new Blob(['{}']),
  });
  await downloadWorkspaceFile('ws', '目录/数据.json', {
    fallbackName: '目录/数据.json',
  });
  expect(request.mock.calls[0][1]).toMatchObject({
    cache: 'no-store',
    headers: { Authorization: 'Bearer test-only' },
  });
  expect(jest.mocked(triggerDownload).mock.calls[0][0].filename).toBe(
    '数据.json',
  );
});

it('下载失败时返回可读原因，不把错误 JSON 保存成文件', async () => {
  const message = '没有读取该文件的权限';
  request.mockResolvedValue({
    ok: false,
    status: 403,
    json: async () => ({ errorCode: 'forbidden', message }),
  });
  await expect(downloadWorkspaceFile('ws', 'a.zip')).rejects.toThrow(message);
  expect(triggerDownload).not.toHaveBeenCalled();
});

it('415 保留原始错误说明和用于文件卡片的元信息', async () => {
  const meta = {
    fileName: '资料.zip',
    size: 123,
    lastModifiedUtc: '2026-01-01T00:00:00Z',
    downloadable: true,
  };
  request.mockResolvedValue({
    ok: false,
    status: 415,
    json: async () => ({ ...meta, message: '此格式不可预览' }),
  });
  await expect(
    loadFile('ws', '资料.zip', new AbortController().signal),
  ).rejects.toMatchObject({ status: 415, meta, message: '此格式不可预览' });
});

it('解析 CSV 引号、换行、空字段并限制预览行列', () => {
  expect(
    parseDelimited('\uFEFF标题,内容\r\n"含,逗号","双""引号\n换行"\r\n,', ',')
      .rows,
  ).toEqual([
    ['标题', '内容'],
    ['含,逗号', '双"引号\n换行'],
    ['', ''],
  ]);
  const table = parseDelimited(
    Array(501).fill(Array(51).fill('x').join('\t')).join('\n'),
    '\t',
  );
  expect(table.rows).toHaveLength(500);
  expect(table.rows[499]).toHaveLength(50);
  expect(table.more && table.wide).toBe(true);
});

it('附件名可回退到 filename，文件树传递根标识和取消信号', async () => {
  const signal = new AbortController().signal;
  request.mockResolvedValue({
    ok: true,
    headers: new Headers({
      'Content-Disposition': 'attachment; filename="copy.pdf"',
    }),
    blob: async () => new Blob(),
  });
  await downloadWorkspaceFile('ws', 'a.pdf', {
    rootId: 'root-A',
    disposition: 'attachment',
    signal,
  });
  expect(request.mock.calls[0][0]).toBe(
    '/api/workspaces/ws/files/download?path=a.pdf&rootId=root-A&disposition=attachment',
  );
  expect(request.mock.calls[0][1].signal).toBe(signal);
  expect(jest.mocked(triggerDownload).mock.calls[0][0].filename).toBe(
    'copy.pdf',
  );
});
