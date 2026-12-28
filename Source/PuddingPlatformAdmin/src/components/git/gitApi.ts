import { request } from '@umijs/max';

export type Target = {
  taskId: string;
  title: string;
  currentGateRunId?: string | null;
  deliveryRevision?: number;
};
export type Scope = {
  workspaceId: string;
  rootId?: string;
  worktreeId?: string;
};
export type GitResponse<T> = {
  isRepository: boolean;
  rootId: string;
  worktreeId?: string | null;
  projectPath?: string;
  worktreePath?: string;
  data: T;
};
export type Page<T> = { items: T[]; truncated: boolean; hasMore: boolean };
export type Checkout = Target & {
  worktreeId: string;
  worktreePath?: string;
  agentId?: string;
  branch: string;
  head: string;
  occupied: boolean;
  locked: boolean;
};
export type Change = {
  path: string;
  originalPath?: string;
  physicalPath?: string;
  index: string;
  workingTree: string;
};
export type Status = {
  branch?: string;
  head?: string;
  changes: Change[];
  truncated: boolean;
};
export type Commit = {
  commit: string;
  subject: string;
  date: string;
  author: string;
};
export type Branch = { name: string; commit: string; current: boolean };
export type Delivery = {
  deliveryId: string;
  revision: number;
  baseCommit: string;
  headCommit: string;
  frozenAt: string;
};
export type Comparison = {
  kind: string;
  baseCommit?: string;
  headCommit?: string;
  files: string[];
  physicalPaths?: string[];
  patch: string;
  truncated: boolean;
};
export type Review = {
  workspaceId: string;
  taskId: string;
  delivery: Delivery;
  previous?: Delivery;
  readOnly?: boolean;
};
type Params = Record<string, string | number | undefined>;

export function gitUrl(
  { workspaceId, rootId, worktreeId }: Scope,
  route: string,
  params: Params = {},
) {
  const query = new URLSearchParams();
  for (const [key, value] of Object.entries({
    rootId,
    worktreeId,
    ...params,
  })) {
    if (value != null) query.set(key, String(value));
  }
  return (
    '/api/workspaces/' +
    encodeURIComponent(workspaceId) +
    '/git/' +
    route +
    (query.toString() ? '?' + query : '')
  );
}

export const deliveries = (taskId: string) =>
  'tasks/' + encodeURIComponent(taskId) + '/deliveries';

export async function readGit<T>(url: string, signal: AbortSignal) {
  const result = await request<GitResponse<T>>(url, {
    signal,
    skipErrorHandler: true,
  });
  const query = new URL(url, window.location.origin).searchParams;
  if (
    !result?.rootId ||
    (query.has('rootId') && query.get('rootId') !== result.rootId) ||
    (result.isRepository &&
      ((result.worktreeId ?? null) !== query.get('worktreeId') ||
        result.data == null))
  ) {
    throw new Error('Unexpected repository scope');
  }
  return result;
}

export function gitError(error: unknown) {
  const status = (error as { response?: { status?: number } })?.response
    ?.status;
  switch (status) {
    case 401:
      return '登录已过期，请重新登录后重试。';
    case 403:
      return '当前账号无法查看仓库，请联系工作区管理员开通权限。';
    case 404:
      return '找不到可查看的版本或工作树，请刷新列表或选择其他版本。';
    case 504:
      return '读取仓库超时，请缩小比较范围或重试。';
    case 503:
      return '仓库暂时不可用，请确认项目目录和 Git 安装后重试。';
    default:
      return '暂时无法读取仓库，请检查网络或重新选择文件和版本。';
  }
}
