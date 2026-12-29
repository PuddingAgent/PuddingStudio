import { buildAuthHeaders } from '../documents/documentSource';
import type { ResourceRef } from './resourceRef';

export interface FileEntry {
  name: string;
  path: string;
  isDirectory: boolean;
  size?: number | null;
  mtime: string;
  canPreview: boolean;
  canReadLines: boolean;
  resourceRef?: ResourceRef | null;
}

export interface DirectoryListing {
  workspaceId: string;
  rootId: string;
  path: string;
  items: FileEntry[];
  nextOffset?: number | null;
}

export interface FileLines {
  path: string;
  startLine: number;
  endLine: number;
  totalLines: number;
  content: string;
  resourceRef: ResourceRef;
}

const messages: Record<number, string> = {
  400: '请检查文件路径或行号，再重新选择',
  401: '请登录后再浏览文件',
  403: '没有读取权限，请联系工作区管理员',
  404: '文件或目录已不可见，请刷新文件列表',
  409: '文件或项目目录已变更，请刷新文件列表并重新选择，原引用已保留',
  413: '文件过大，请在本机查看',
  415: '暂不支持此格式，请在本机查看',
  416: '文件为空或行号已超出范围，请重新选择',
  503: '工作区目录不可用，请检查项目目录设置',
};

export class FileApiError extends Error {
  constructor(readonly status: number) {
    super(messages[status] ?? '无法读取文件，请检查网络后重试');
  }
}

async function request<T>(
  workspaceId: string,
  route: 'tree' | 'lines',
  params: Record<string, string | number | undefined>,
  signal?: AbortSignal,
): Promise<T> {
  const query = new URLSearchParams();
  for (const [key, value] of Object.entries(params))
    if (value !== undefined) query.set(key, String(value));
  const response = await fetch(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/files/${route}?${query}`,
    { headers: buildAuthHeaders(), cache: 'no-store', signal },
  );
  if (!response.ok) throw new FileApiError(response.status);
  return response.json();
}

export function fileError(error: unknown) {
  return error instanceof FileApiError
    ? error.message
    : '无法读取文件，请检查网络后重试';
}

export async function listDirectory(
  workspaceId: string,
  path: string,
  options: {
    rootId?: string;
    filter?: string;
    offset?: number;
    limit?: number;
    signal?: AbortSignal;
  } = {},
) {
  const { signal, rootId, filter, offset, limit = 100 } = options;
  const data = await request<DirectoryListing>(
    workspaceId,
    'tree',
    { path, rootId, filter, offset, limit },
    signal,
  );
  if (
    !data?.rootId ||
    data.workspaceId !== workspaceId ||
    data.path !== path ||
    (rootId && data.rootId !== rootId) ||
    !Array.isArray(data.items) ||
    (data.nextOffset != null && data.nextOffset <= (offset ?? 0))
  )
    throw new FileApiError(409);
  return data;
}

export const LINE_LIMIT = 500;
export async function readLines(
  ref: ResourceRef,
  startLine: number,
  endLine: number,
  signal?: AbortSignal,
) {
  const { workspaceId, rootId, stableId: path, versionRef } = ref;
  const data = await request<FileLines>(
    workspaceId,
    'lines',
    { path, rootId, versionRef, startLine, endLine },
    signal,
  );
  const actual = data?.resourceRef;
  if (
    !actual ||
    actual.workspaceId !== workspaceId ||
    actual.stableId !== path ||
    actual.rootId !== rootId ||
    !actual.versionRef ||
    actual.versionRef !== versionRef ||
    data.startLine !== startLine ||
    data.endLine !== Math.min(endLine, data.totalLines) ||
    actual.anchor?.startLine !== data.startLine ||
    actual.anchor.endLine !== data.endLine ||
    typeof data.content !== 'string'
  )
    throw new FileApiError(409);
  return data;
}

// GitHub 引用的 stableId 是 issue/PR 编号而不是本地路径，这里不按本地文件校验。
function isGitHubReference(ref: ResourceRef) {
  return ref.resourceType === 'issue' || ref.resourceType === 'pull_request';
}

// 草稿可以停留很久。发送前按原根和版本重新检查访问权限，冲突时保留草稿。
export async function checkReferences(items: { ref: ResourceRef }[]) {
  const checked = new Set<string>();
  for (const { ref } of items) {
    if (isGitHubReference(ref)) continue;
    const key = JSON.stringify([
      ref.workspaceId,
      ref.rootId,
      ref.stableId,
      ref.versionRef,
    ]);
    if (checked.has(key)) continue;
    if (ref.resourceType === 'directory')
      await listDirectory(ref.workspaceId, ref.stableId, {
        rootId: ref.rootId,
        limit: 1,
      });
    else await readLines(ref, 1, 1);
    checked.add(key);
  }
}

export interface DirectorySummary {
  fileCount: number;
  totalBytes: number;
  truncated: boolean;
}

// tree 只返回单层。限制请求数，在大型或很深的目录上明确给出下界。
export async function summarizeDirectory(
  ref: ResourceRef,
  signal?: AbortSignal,
): Promise<DirectorySummary> {
  const queue = [ref.stableId];
  let totalBytes = 0,
    fileCount = 0,
    offset = 0;
  for (let page = 0; queue.length && page < 25; page++) {
    const data = await listDirectory(ref.workspaceId, queue[0], {
      rootId: ref.rootId,
      offset,
      limit: 200,
      signal,
    });
    for (const child of data.items) {
      if (child.isDirectory) queue.push(child.path);
      else {
        fileCount++;
        totalBytes += child.size ?? 0;
      }
    }
    offset = data.nextOffset ?? 0;
    if (!offset) queue.shift();
  }
  return { fileCount, totalBytes, truncated: queue.length > 0 };
}

export type WorkspaceShape = 'unknown' | 'unbound' | 'docs' | 'code';
export function detectShape(entries: FileEntry[]): WorkspaceShape {
  return entries.some(
    (e) =>
      !e.isDirectory &&
      /^(package\.json|pyproject\.toml|requirements\.txt|go\.mod|cargo\.toml|pom\.xml|build\.gradle|makefile|cmakelists\.txt)$|\.(slnx?|csproj|fsproj|vcxproj|[cm]?[jt]sx?|cs|py|go|java|cpp|rs|sql)$/i.test(
        e.name,
      ),
  )
    ? 'code'
    : 'docs';
}
