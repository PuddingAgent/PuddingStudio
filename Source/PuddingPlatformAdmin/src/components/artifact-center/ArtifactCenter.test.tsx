import '@ant-design/v5-patch-for-react-19';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { request } from '@umijs/max';
import * as React from 'react';
import { renderTaskView } from '../../../tests/renderTaskView';
import { artifactsApi, loadFeedbackTargets } from '@/services/artifactsApi';
type Artifact = import('@/services/artifactsApi').Artifact;
type Release = import('@/services/artifactsApi').Release;
import ArtifactCenter from './ArtifactCenter';
import { apkLink, artifactAccess, publicLink } from './artifactRules';

jest.mock('@umijs/max', () => ({ request: jest.fn() }));
const req = request as jest.Mock;
const release: Release = {
  releaseId: 'r1', tag: 'v1.0', title: '新版客户端', isPrerelease: false,
  publishedAtUtc: '2026-12-01T12:00:00Z',
};
const file: Artifact = {
  artifactId: 'a/1', releaseId: 'r1', name: 'App.apk', version: '1.0',
  commitSha: 'abc1234', platform: 'android', channel: 'release', sizeBytes: 800,
  sha256: 'a'.repeat(64), createdAtUtc: '2026-12-01T12:00:00Z',
};
const linked = { foundInReleaseId: 'r1', foundInArtifactId: 'a/1', commitSha: 'abc1234' };

beforeEach(() => { req.mockReset(); });

it('限时链接和扫码入口分离，二维码只携带工作区与文件标识', () => {
  expect(apkLink('wk /', file.artifactId)).toBe(
    location.origin + '/admin/workspace/wk%20%2F/artifacts?download=a%2F1',
  );
  const link = { shareId: 's', expiresAtUtc: '2026-12-31T12:00:00Z', url: '/api/public/artifacts/s?t=test' };
  expect(publicLink(link)).toBe(location.origin + link.url);
  expect(() => publicLink({ ...link, url: 'https://other.test' + link.url })).toThrow();
  expect(() => publicLink({ ...link, url: '/api/public/artifacts/x?t=test' })).toThrow();
});

it('仅测试与研发可见预发布，仅主管能删除正式制成品', () => {
  expect(artifactAccess('viewer').visible('release')).toBe(true);
  expect(artifactAccess('reporter').visible('prerelease')).toBe(false);
  expect(artifactAccess('qa').visible('prerelease')).toBe(true);
  expect(artifactAccess('qa').visible('build')).toBe(false);
  expect(artifactAccess('developer').visible('build')).toBe(true);
  expect(artifactAccess('developer').canDelete(file)).toBe(false);
  expect(artifactAccess('manager').canDelete(file)).toBe(true);
});

it('上传与发布保留绑定信息，下载和外链路径编码每段标识', async () => {
  const api = artifactsApi('w /');
  const content = new File(['apk'], file.name);
  await api.upload({ file: content, version: ' 1.0 ', platform: 'android', channel: 'build',
    taskId: 'task', commitSha: file.commitSha });
  const draft = { tag: release.tag, title: release.title, isPrerelease: true, artifactIds: [file.artifactId] };
  await api.publish(draft);
  await api.download(file.artifactId);
  await api.share(file.artifactId, '2026-12-31T12:00:00Z', 3);
  await api.revoke(file.artifactId, 's#1');
  const base = '/api/workspaces/w%20%2F';
  const path = base + '/artifacts/a%2F1';
  expect(req.mock.calls.map(([url]) => url)).toEqual([
    base + '/artifacts', base + '/releases', path + '/download', path + '/share-links',
    path + '/share-links/s%231',
  ]);
  const data = req.mock.calls[0][1].data as FormData;
  expect(data.get('file')).toBe(content);
  expect(data.get('version')).toBe('1.0');
  expect(data.get('taskId')).toBe('task');
  expect(data.get('commitSha')).toBe(file.commitSha);
  expect(req.mock.calls[1][1]).toMatchObject({ method: 'POST', data: draft });
  expect(req.mock.calls[2][1]).toMatchObject({ responseType: 'blob' });
  expect(req.mock.calls[3][1].data.maxDownloads).toBe(3);
  expect(req.mock.calls[4][1].method).toBe('DELETE');
});

it('反馈候选包含版本和具体文件', async () => {
  req.mockResolvedValueOnce([release]).mockResolvedValueOnce({ items: [file], total: 1 });
  expect(await loadFeedbackTargets('w')).toMatchObject([
    { foundInReleaseId: 'r1', label: 'v1.0 · 新版客户端' },
    { ...linked, label: 'v1.0 · App.apk' },
  ]);
});

it('查看者只有下载入口，无法提单、上传或创建外链', async () => {
  req.mockResolvedValueOnce([release, { ...release, isPrerelease: true, title: '测试版本' }])
    .mockResolvedValueOnce({ items: [file, { ...file, channel: 'build', name: 'internal.apk' }], total: 2 });
  renderTaskView(<ArtifactCenter workspaceId="w" workspaceRole="viewer" onReport={jest.fn()} />);
  fireEvent.click(await screen.findByText('查看制成品'));
  await screen.findByText('App.apk');
  expect(screen.getByText('扫码安装')).toBeTruthy();
  expect(screen.queryByText(/internal.apk|提 Bug|上传制成品|发布版本|限时外链/)).toBeNull();
  expect(req.mock.calls[1][1].params.releaseId).toBe('r1');
});

it('从版本提 Bug 时自动携带发现版本、文件和代码提交', async () => {
  const report = jest.fn();
  req.mockResolvedValueOnce([release]).mockResolvedValueOnce({ items: [file], total: 1 });
  renderTaskView(<ArtifactCenter workspaceId="w" workspaceRole="reporter" onReport={report} />);
  fireEvent.click(await screen.findByText('针对此版本提 Bug'));
  await waitFor(() => expect(report).toHaveBeenCalledWith(expect.objectContaining(linked)));
});

it('主管可生成限次外链并在弹窗内停用', async () => {
  const link = { shareId: 's1', url: '/api/public/artifacts/s1?t=test', expiresAtUtc: '2026-12-31T15:00:00Z' };
  req.mockResolvedValueOnce([release]).mockResolvedValueOnce({ items: [file], total: 1 })
    .mockResolvedValueOnce(link).mockResolvedValueOnce({});
  renderTaskView(<ArtifactCenter workspaceId="w" workspaceRole="manager" onReport={jest.fn()} />);
  fireEvent.click(await screen.findByText('查看制成品'));
  fireEvent.click(await screen.findByText('限时外链'));
  fireEvent.click(await screen.findByText('生成外链'));
  expect(await screen.findByText(location.origin + link.url)).toBeTruthy();
  const base = '/api/workspaces/w/artifacts/a%2F1/share-links';
  expect(req).toHaveBeenCalledWith(base, expect.objectContaining({
    method: 'POST', data: { maxDownloads: 5, expiresAtUtc: expect.any(String) },
  }));
  fireEvent.click(screen.getByText('停用外链'));
  await waitFor(() => expect(req).toHaveBeenCalledWith(base + '/s1', expect.objectContaining({ method: 'DELETE' })));
});

it.each(['developer', 'manager'] as const)('%s 勾选构建文件后发布，正式版仅主管可选', async role => {
  req.mockResolvedValueOnce([]).mockResolvedValueOnce({ items: [{ ...file, channel: 'build', releaseId: null }], total: 1 })
    .mockResolvedValueOnce(release).mockResolvedValueOnce([release]);
  renderTaskView(<ArtifactCenter workspaceId="w" workspaceRole={role} onReport={jest.fn()} />);
  fireEvent.click(await screen.findByText('查看全部文件'));
  fireEvent.click(await screen.findByLabelText('选择 App.apk'));
  fireEvent.click(screen.getByText('发布版本（1）'));
  const tag = await screen.findByLabelText('版本标记');
  if (role === 'manager') fireEvent.click(screen.getByText(/正式版 · 供所有成员下载/));
  else {
    expect(screen.queryByText('限时外链')).toBeNull();
    expect(screen.queryByText(/正式版 · 供所有成员下载/)).toBeNull();
  }
  fireEvent.change(tag, { target: { value: release.tag } });
  fireEvent.change(screen.getByLabelText('版本名称'), { target: { value: release.title } });
  fireEvent.click(screen.getByText('确认发布'));
  await waitFor(() => expect(req).toHaveBeenCalledWith('/api/workspaces/w/releases', expect.objectContaining({
    method: 'POST', data: expect.objectContaining({
      tag: release.tag, title: release.title, artifactIds: [file.artifactId], isPrerelease: role !== 'manager',
    }),
  })));
});
