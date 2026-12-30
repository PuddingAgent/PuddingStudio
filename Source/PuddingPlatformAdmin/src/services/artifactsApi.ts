import { request } from '@umijs/max';

export type ArtifactChannel = 'build' | 'prerelease' | 'release';
export type ArtifactPlatform = 'android' | 'windows' | 'macos' | 'ios' | 'web' | 'report' | 'other';

export interface Artifact {
  artifactId: string;
  name: string;
  platform: ArtifactPlatform;
  channel: ArtifactChannel;
  version?: string;
  commitSha?: string;
  taskId?: string;
  releaseId?: string;
  sizeBytes: number;
  sha256: string;
  createdAtUtc: string;
  expiresAtUtc?: string;
}

export interface Release {
  releaseId: string;
  title: string;
  tag: string;
  notesMarkdown?: string;
  isPrerelease: boolean;
  publishedAtUtc: string;
  artifacts?: Artifact[];
}

export interface ArtifactUpload {
  file: File;
  version: string;
  platform: ArtifactPlatform;
  channel: ArtifactChannel;
  taskId?: string;
  commitSha?: string;
}

export interface ReleaseDraft {
  tag: string;
  title: string;
  notesMarkdown?: string;
  isPrerelease: boolean;
  artifactIds: string[];
}

export interface ShareLink {
  shareId: string;
  url: string;
  expiresAtUtc: string;
}

export interface FeedbackTarget {
  foundInReleaseId?: string;
  foundInArtifactId?: string;
  commitSha?: string;
  label: string;
}

export function feedbackTarget(artifact?: Artifact, release?: Release): FeedbackTarget {
  return {
    foundInReleaseId: release?.releaseId ?? artifact?.releaseId,
    foundInArtifactId: artifact?.artifactId,
    commitSha: artifact?.commitSha,
    label: [release?.tag || artifact?.version, artifact?.name || release?.title]
      .filter(Boolean).join(' · '),
  };
}

type Filter = {
  platform?: ArtifactPlatform;
  channel?: ArtifactChannel;
  taskId?: string;
  releaseId?: string;
  page?: number;
  pageSize?: number;
};

// 发布列表可直接返回数组，制成品列表带分页总数。
async function list<T>(path: string, params: Filter) {
  const result = await request<{ items: T[]; total: number } | T[]>(path, {
    method: 'GET', params, skipErrorHandler: true,
  });
  if (Array.isArray(result)) return { items: result, total: result.length };
  if (!Array.isArray(result.items)) throw new Error();
  return result;
}

export function artifactsApi(workspaceId: string) {
  const root = '/api/workspaces/' + encodeURIComponent(workspaceId);
  const artifacts = root + '/artifacts';
  const releases = root + '/releases';
  const file = (id: string) => artifacts + '/' + encodeURIComponent(id);
  const post = { method: 'POST', skipErrorHandler: true };
  const remove = { method: 'DELETE', skipErrorHandler: true };
  return {
    artifacts: (params: Filter = {}) => list<Artifact>(artifacts, params),
    releases: () => list<Release>(releases, {}),
    upload: ({ file, ...metadata }: ArtifactUpload) => {
      const data = new FormData();
      data.append('file', file);
      for (const [key, value] of Object.entries(metadata)) {
        if (value?.trim()) data.append(key, value.trim());
      }
      return request<Artifact>(artifacts, { ...post, data });
    },
    download: (id: string) =>
      request<Blob>(file(id) + '/download', { responseType: 'blob', skipErrorHandler: true }),
    deleteArtifact: (id: string) => request<void>(file(id), remove),
    publish: (data: ReleaseDraft) => request<Release>(releases, { ...post, data }),
    share: (id: string, expiresAtUtc: string, maxDownloads: number) =>
      request<ShareLink>(file(id) + '/share-links', { ...post, data: { expiresAtUtc, maxDownloads } }),
    revoke: (id: string, shareId: string) =>
      request<void>(file(id) + '/share-links/' + encodeURIComponent(shareId), remove),
  };
}

export async function loadFeedbackTargets(workspaceId: string): Promise<FeedbackTarget[]> {
  const api = artifactsApi(workspaceId);
  const [releases, artifacts] = await Promise.all([api.releases(), api.artifacts({ page: 1, pageSize: 50 })]);
  const versions = new Map(releases.items.map((release) => [release.releaseId, release]));
  return [
    ...releases.items.map((release) => feedbackTarget(undefined, release)),
    ...artifacts.items.map((artifact) =>
      feedbackTarget(artifact, artifact.releaseId ? versions.get(artifact.releaseId) : undefined)),
  ];
}
