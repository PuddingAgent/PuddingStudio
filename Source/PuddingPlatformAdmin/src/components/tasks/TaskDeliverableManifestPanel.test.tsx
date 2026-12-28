import '@ant-design/v5-patch-for-react-19';
import { act, fireEvent, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import { DeliverableProvider } from '@/pages/chat/documents/DeliverableProvider';
import { triggerDownload } from '@/pages/chat/markdown/download';
import { renderTaskView as render } from '../../../tests/renderTaskView';
import { TaskDeliverableManifestPanel } from './TaskDeliverableManifestPanel';

type DeliverableItem = import('./taskDeliverablesApi').DeliverableItem;

jest.mock('@/pages/chat/markdown/download', () => ({
  ...jest.requireActual('@/pages/chat/markdown/download'),
  triggerDownload: jest.fn(),
}));

const originalFetch = global.fetch;
const originalRevoke = URL.revokeObjectURL;
const request = jest.fn();
const api = { file: jest.fn() };
const onOpenDirectory = jest.fn();
const workspaceId = 'ws A';
const taskId = 't#1';
const base = '/api/workspaces/ws%20A/tasks/t%231/deliverables';
const path = '报告/结果 v1.txt';
const file: DeliverableItem = {
  id: 'wsf:1',
  kind: 'file',
  label: '结果 v1.txt',
  source: 'verification_evidence',
  path,
  createdAtUtc: '2026-12-28T10:00:00Z',
  sizeBytes: 1024,
  status: 'available',
  exists: true,
  previewable: true,
  downloadable: true,
  downloadTarget: { type: 'workspace_file', path },
};
const directory: DeliverableItem = {
  ...file,
  id: 'wsd:2',
  kind: 'directory',
  label: '结果',
  path: '结果',
  childCount: 2,
  sizeBytes: null,
  previewable: false,
  downloadTarget: { type: 'directory_zip', path: '结果' },
};
const attachment: DeliverableItem = {
  ...file,
  id: 'att:3',
  label: '图.png',
  source: 'attachment',
  path: null,
  sizeBytes: 3,
  downloadTarget: { type: 'task_attachment', commentId: '3' },
};
const conclusion: DeliverableItem = {
  ...file,
  id: 'text:4',
  kind: 'text',
  label: '交付结论',
  content: '**验证完成**',
  source: 'deliverable_comment',
  path: null,
  downloadable: false,
  downloadTarget: null,
};
const external: DeliverableItem = {
  ...conclusion,
  id: 'url:5',
  kind: 'external',
  label: 'example.com',
  url: 'https://example.com/report',
};
const missing: DeliverableItem = {
  ...file,
  id: 'wsf:6',
  label: '原件.txt',
  sizeBytes: null,
  exists: false,
  status: 'missing',
  previewable: false,
  downloadable: false,
  downloadTarget: null,
};

function panel(id = taskId) {
  return (
    <DeliverableProvider workspaceId={workspaceId}>
      <TaskDeliverableManifestPanel
        workspaceId={workspaceId}
        taskId={id}
        api={api}
        renderConclusion={(text) => <article>{text}</article>}
        onOpenDirectory={onOpenDirectory}
      />
    </DeliverableProvider>
  );
}
const json = (data: unknown) => ({ ok: true, json: async () => data });
const manifest = (items: DeliverableItem[], scope = 'latest', id = taskId) =>
  json({ workspaceId, taskId: id, items, scope, truncated: false });
const binary = (blob: Blob, name = 'task-468_05-deliverables.zip') => ({
  ok: true,
  blob: async () => blob,
  headers: {
    get: () =>
      "attachment; filename=fallback.zip; filename*=UTF-8''" +
      encodeURIComponent(name),
  },
});
const zip = new Blob(['zip'], { type: 'application/zip' });
const click = (name: RegExp) =>
  fireEvent.click(screen.getByRole('button', { name }));
const pack = () => click(/打包下载/);
const body = (index: number) => JSON.parse(request.mock.calls[index][1].body);

beforeEach(() => {
  global.fetch = request.mockReset();
  URL.revokeObjectURL = jest.fn();
  jest.clearAllMocks();
});
afterEach(() => {
  global.fetch = originalFetch;
  URL.revokeObjectURL = originalRevoke;
});

it('展示结论、目录、文件、附件和安全外链，缺失和不可访问项均无操作', async () => {
  request.mockResolvedValueOnce(
    manifest([
      conclusion,
      directory,
      file,
      attachment,
      external,
      missing,
      { ...missing, id: 'no', label: '受限', status: 'unavailable' },
      { ...external, id: 'bad', url: 'javascript:alert(1)' },
    ]),
  );
  render(panel());
  expect(await screen.findByText('已缺失')).toBeTruthy();
  expect(request).toHaveBeenCalledWith(
    `${base}/manifest?scope=latest`,
    expect.objectContaining({ cache: 'no-store' }),
  );
  for (const label of [
    '不可访问',
    '目录 1',
    '附件 1',
    '结论 1',
    '文件 3',
    '1.0 KB',
  ]) {
    expect(screen.getByText(label)).toBeTruthy();
  }
  for (const name of ['选择 原件.txt', '选择 受限']) {
    expect(
      (screen.getByRole('checkbox', { name }) as HTMLInputElement).disabled,
    ).toBe(true);
  }
  expect(screen.getAllByRole('button', { name: /下\s*载/ })).toHaveLength(3);
  expect(screen.getAllByRole('link')).toHaveLength(1);
  const link = screen.getByRole('link');
  expect(link.getAttribute('href')).toBe(external.url);
  expect(link.getAttribute('rel')).toContain('noopener');
  fireEvent.click(screen.getByText('交付结论'));
  expect((await screen.findByRole('article')).textContent).toBe(
    conclusion.content,
  );
});

it('按授权目标下载工作区原件，并通过共享抽屉预览正文', async () => {
  const blob = new Blob(['原件']);
  request
    .mockResolvedValueOnce(manifest([file]))
    .mockResolvedValueOnce(binary(blob, file.label))
    .mockResolvedValueOnce(json({ kind: 'text', content: '预览正文' }));
  render(panel());
  await screen.findByText(file.label);
  click(/下\s*载$/);
  await waitFor(() =>
    expect(triggerDownload).toHaveBeenCalledWith({
      blob,
      filename: file.label,
    }),
  );
  const query = new URLSearchParams({ path });
  expect(request.mock.calls[1][0]).toBe(
    `/api/workspaces/ws%20A/files/download?${query}`,
  );
  click(/预\s*览/);
  expect(
    await screen.findByText('预览正文', {}, { timeout: 5000 }),
  ).toBeTruthy();
  expect(request.mock.calls[2][0]).toBe(
    `/api/workspaces/ws%20A/files/preview?${query}&extended=true`,
  );
});

it('可下载的 ZIP 即使未标为基础预览格式也能查看目录', async () => {
  const path = '结果.zip';
  request
    .mockResolvedValueOnce(
      manifest([
        {
          ...file,
          label: path,
          path,
          previewable: false,
          downloadTarget: { type: 'workspace_file', path },
        },
      ]),
    )
    .mockResolvedValueOnce(
      json({
        kind: 'archive',
        content: [{ name: '交付.txt', size: 100 }],
        totalEntries: 1,
      }),
    );
  render(panel());
  await screen.findByText(path);
  click(/预\s*览/);
  expect(await screen.findByText('交付.txt')).toBeTruthy();
  expect(request.mock.calls[1][0]).toContain('extended=true');
});

it('交付目录下的媒体预览、取票和下载均绑定文件树根', async () => {
  const path = '结果/demo.mp4';
  const rootId = 'r1';
  request
    .mockResolvedValueOnce(manifest([directory]))
    .mockResolvedValueOnce(
      json({
        workspaceId,
        rootId,
        path: '结果',
        items: [
          { name: 'demo.mp4', path, isDirectory: false, canPreview: false },
        ],
      }),
    )
    .mockResolvedValueOnce(
      json({ kind: 'media', meta: { mediaType: 'video', size: 60 } }),
    )
    .mockResolvedValueOnce({ ok: false, status: 429 })
    .mockResolvedValueOnce(binary(new Blob(['demo']), 'demo.mp4'));
  render(panel());
  await screen.findByText('结果');
  click(/展\s*开/);
  await screen.findByText('demo.mp4');
  click(/预\s*览/);
  await screen.findByText(/暂时无法播放/);
  expect(request.mock.calls[2][0]).toContain('extended=true&rootId=r1');
  expect(body(3)).toEqual({ path, rootId, disposition: 'inline' });
  click(/下载文件/);
  await waitFor(() => expect(triggerDownload).toHaveBeenCalledTimes(1));
  expect(request.mock.calls[4][0]).toContain('rootId=r1');
});

it('从讨论读取图片附件，预览与下载共用原件，收起时释放地址', async () => {
  const blob = new Blob(['123'], { type: 'image/png' });
  api.file.mockResolvedValueOnce(blob);
  jest.mocked(URL.createObjectURL).mockReturnValueOnce('blob:preview');
  request.mockResolvedValueOnce(manifest([attachment]));
  render(panel());
  await screen.findByText(attachment.label);
  click(/预\s*览/);
  expect(
    (await screen.findByAltText(attachment.label)).getAttribute('src'),
  ).toBe('blob:preview');
  click(/下\s*载$/);
  expect(api.file).toHaveBeenCalledWith({ commentId: '3' });
  expect(api.file).toHaveBeenCalledTimes(1);
  expect(triggerDownload).toHaveBeenCalledWith({
    blob,
    filename: attachment.label,
  });
  click(/收起图片/);
  expect(URL.revokeObjectURL).toHaveBeenCalledWith('blob:preview');
});

it('全部打包只提交可用编号并附结论，勾选后仅下载所选文件和目录', async () => {
  request
    .mockResolvedValueOnce(
      manifest([file, attachment, missing, external, directory, conclusion]),
    )
    .mockResolvedValueOnce(binary(zip))
    .mockResolvedValueOnce(binary(zip, '交付材料.zip'));
  render(panel());
  await screen.findByText(file.label);
  pack();
  await waitFor(() =>
    expect(triggerDownload).toHaveBeenCalledWith({
      blob: zip,
      filename: '任务468_05-交付物.zip',
    }),
  );
  expect(request.mock.calls[1][0]).toBe(`${base}/archive`);
  expect(request.mock.calls[1][1].method).toBe('POST');
  expect(body(1)).toEqual({
    scope: 'latest',
    itemIds: [file.id, attachment.id, directory.id, conclusion.id],
    includeTextSummary: true,
  });
  fireEvent.click(screen.getByLabelText('选择 结果 v1.txt'));
  fireEvent.click(screen.getByLabelText('选择 结果'));
  expect(screen.getByText('已选 2 项')).toBeTruthy();
  pack();
  await waitFor(() =>
    expect(triggerDownload).toHaveBeenCalledWith({
      blob: zip,
      filename: '交付材料.zip',
    }),
  );
  expect(body(2)).toEqual({
    scope: 'latest',
    itemIds: [file.id, directory.id],
    includeTextSummary: false,
  });
});

it('目录按需展开，翻页与子文件下载绑定原目录，单独打包只发目录编号', async () => {
  const folder = { workspaceId, rootId: 'r1', path: '结果' };
  request
    .mockResolvedValueOnce(manifest([directory]))
    .mockResolvedValueOnce(
      json({
        ...folder,
        items: [{ name: '甲', path: '结果/甲', isDirectory: true }],
        nextOffset: 1,
      }),
    )
    .mockResolvedValueOnce(
      json({
        ...folder,
        items: [
          { name: '乙', path: '结果/乙', isDirectory: false, canPreview: true },
        ],
      }),
    )
    .mockResolvedValueOnce(binary(new Blob(['乙']), '乙'))
    .mockResolvedValueOnce(binary(zip));
  render(panel());
  await screen.findByText('结果');
  expect(request).toHaveBeenCalledTimes(1);
  click(/展\s*开/);
  await screen.findByText('甲');
  click(/在文件抽屉中打开/);
  expect(onOpenDirectory).toHaveBeenCalledWith({ path: '结果', rootId: 'r1' });
  click(/下一页/);
  await screen.findByText('乙');
  expect(request.mock.calls[2][0]).toContain('rootId=r1&offset=1');
  click(/下\s*载$/);
  await waitFor(() => expect(triggerDownload).toHaveBeenCalledTimes(1));
  expect(request.mock.calls[3][0]).toContain('rootId=r1');
  click(/单独打包/);
  await waitFor(() => expect(triggerDownload).toHaveBeenCalledTimes(2));
  expect(body(4).itemIds).toEqual([directory.id]);
});

it('清单失败后重试，空态可切换历史，刷新清除选择且归档沿用所选范围', async () => {
  request
    .mockResolvedValueOnce({ ok: false, status: 500 })
    .mockResolvedValueOnce(manifest([]))
    .mockResolvedValueOnce(manifest([file], 'all'))
    .mockResolvedValueOnce(manifest([conclusion], 'all'))
    .mockResolvedValueOnce(binary(zip));
  render(panel());
  await screen.findByText(/暂时无法读取交付物/);
  click(/重\s*试/);
  await screen.findByText('查看全部历史');
  click(/查看全部历史/);
  await screen.findByText(file.label);
  expect(request.mock.calls[2][0]).toBe(`${base}/manifest?scope=all`);
  fireEvent.click(screen.getByLabelText('选择 结果 v1.txt'));
  click(/刷\s*新/);
  await screen.findByText('交付结论');
  expect(screen.queryByText('已选 1 项')).toBeNull();
  pack();
  await waitFor(() => expect(triggerDownload).toHaveBeenCalledTimes(1));
  expect(body(4)).toEqual({
    scope: 'all',
    itemIds: [conclusion.id],
    includeTextSummary: true,
  });
});

it('清单禁止按相对路径取原件时只能打包，超限不保存错误响应', async () => {
  request
    .mockResolvedValueOnce(
      manifest([{ ...file, downloadTarget: null, previewable: false }]),
    )
    .mockResolvedValueOnce({ ok: false, status: 413 })
    .mockResolvedValueOnce(binary(zip));
  render(panel());
  await screen.findByText('仅可打包');
  expect(
    screen.queryByRole('button', { name: /^下\s*载$|预\s*览/ }),
  ).toBeNull();
  click(/单独打包/);
  await screen.findByText(/分批下载/);
  expect(triggerDownload).not.toHaveBeenCalled();
  click(/单独打包/);
  await waitFor(() => expect(triggerDownload).toHaveBeenCalledTimes(1));
  expect(body(2).itemIds).toEqual([file.id]);
});

it('切换任务时丢弃过期清单', async () => {
  let finish!: (response: ReturnType<typeof manifest>) => void;
  request
    .mockReturnValueOnce(
      new Promise((resolve) => {
        finish = resolve;
      }),
    )
    .mockResolvedValueOnce(manifest([directory], 'latest', 'next'));
  const view = render(panel());
  view.rerender(panel('next'));
  await screen.findByText(directory.label);
  expect(request.mock.calls[0][1].signal.aborted).toBe(true);
  await act(async () => finish(manifest([file])));
  expect(screen.queryByText(file.label)).toBeNull();
  expect(screen.getByText(directory.label)).toBeTruthy();
});

it('切换历史时终止未完成的打包，旧响应不能触发下载', async () => {
  let finish!: (response: ReturnType<typeof binary>) => void;
  request
    .mockResolvedValueOnce(manifest([file]))
    .mockReturnValueOnce(
      new Promise((resolve) => {
        finish = resolve;
      }),
    )
    .mockResolvedValueOnce(manifest([directory], 'all'));
  render(panel());
  await screen.findByText(file.label);
  fireEvent.click(screen.getByLabelText('选择 结果 v1.txt'));
  pack();
  fireEvent.click(screen.getByText('全部历史'));
  await screen.findByText(directory.label);
  expect(request.mock.calls[1][1].signal.aborted).toBe(true);
  await act(async () => finish(binary(zip)));
  expect(triggerDownload).not.toHaveBeenCalled();
  expect(screen.queryByText('已选 1 项')).toBeNull();
});

it('拒绝错卡的清单和非 ZIP 响应', async () => {
  request
    .mockResolvedValueOnce(manifest([attachment], 'latest', 'other'))
    .mockResolvedValueOnce(manifest([file]))
    .mockResolvedValueOnce(
      binary(new Blob(['登录页面'], { type: 'text/html' })),
    );
  render(panel());
  await screen.findByText(/暂时无法读取交付物/);
  expect(screen.queryByText(attachment.label)).toBeNull();
  click(/重\s*试/);
  await screen.findByText(file.label);
  pack();
  await screen.findByText(/打包下载失败/);
  expect(triggerDownload).not.toHaveBeenCalled();
});
