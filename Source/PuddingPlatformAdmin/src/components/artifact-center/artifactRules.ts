import { canDevelop, canReview, type WorkspaceRole } from '@/contracts/workspaceRole';
import type {
  Artifact, ArtifactChannel, ArtifactPlatform, ShareLink,
} from '@/services/artifactsApi';

export const platforms: Record<ArtifactPlatform, string> = {
  android: 'Android', windows: 'Windows', macos: 'macOS',
  ios: 'iOS', web: '网页', report: '报告', other: '其他',
};
export const channels: Record<ArtifactChannel, string> = {
  release: '正式版', prerelease: '预发布', build: '构建包',
};

export function artifactAccess(role: WorkspaceRole) {
  const manager = role === 'manager';
  const upload = canDevelop(role);
  const preview = canReview(role);
  return {
    manager, upload, preview,
    report: preview || role === 'reporter',
    visible: (channel: ArtifactChannel) =>
      channel === 'release' || (channel === 'prerelease' && preview) || (channel === 'build' && upload),
    canDelete: (artifact: Artifact) => manager || (upload && artifact.channel !== 'release'),
  };
}

export function apkLink(workspaceId: string, id: string) {
  const url = new URL('/admin/workspace/' + encodeURIComponent(workspaceId) + '/artifacts', location.origin);
  url.searchParams.set('download', id);
  return url.href;
}

// 只接受当前服务颁发的公开下载地址，登录凭据绝不写入二维码。
export function publicLink(link: ShareLink) {
  const url = new URL(link.url, location.origin);
  const path = '/api/public/artifacts/' + encodeURIComponent(link.shareId);
  if (url.origin !== location.origin || url.pathname !== path || !url.searchParams.get('t'))
    throw new Error();
  return url.href;
}

export function fileSize(bytes: number) {
  if (bytes < 1024) return bytes + ' B';
  if (bytes < 1024 * 1024) return (bytes / 1024).toFixed(1) + ' KB';
  return (bytes / 1024 / 1024).toFixed(1) + ' MB';
}
