import { request } from '@umijs/max';
import { gitUrl, readGit } from '../git/gitApi';

export type Kind = 'issues' | 'pulls';
export type Scope = { workspaceId: string; rootId: string };
export type Repository = Scope & { repository: string };
export type Target = Repository & {
  type: Kind;
  number: number;
  title?: string;
  preview?: boolean;
};
export type Account = Repository & { account: string; write: boolean };
export type Item = {
  number: number;
  title: string;
  state: string;
  author?: string;
  labels: { name: string }[];
  milestone?: string;
  assignees: string[];
  createdAt?: string;
  updatedAt?: string;
  commentsCount: number;
  isDraft?: boolean;
  headRefName?: string;
  baseRefName?: string;
  headCommit?: string;
};
export type Detail = Item & {
  body: string;
  bodyTruncated: boolean;
  comments: {
    id?: string;
    author?: string;
    body: string;
    createdAt?: string;
    bodyTruncated: boolean;
  }[];
  checks?: { name: string; status: string; conclusion?: string }[];
  checksSummary?: {
    total: number;
    passed: number;
    failed: number;
    pending: number;
  };
};
export type List = {
  items: (Item & { linkedTaskIds: string[] })[];
  nextPage?: number;
  truncated: boolean;
};
type Result = {
  rootId: string;
  repository: string;
  available?: boolean;
  code?: string;
  retryAfterSeconds?: number;
};
type Status = Result & {
  installed: boolean;
  authenticated: boolean;
  account?: string;
  errorCode?: string;
};
export type Publication = {
  body: string;
  title?: string;
  headBranch?: string;
  baseBranch?: string;
  draft?: true;
  labels?: string[];
};
export const itemName = (type: Kind) => (type === 'issues' ? 'Issue' : 'PR');
export const itemLink = ({ repository, type, number }: Target) =>
  `https://github.com/${repository}/${type === 'issues' ? 'issues' : 'pull'}/${number}`;

export function githubError(error: unknown) {
  const { response, data } =
    (error as {
      response?: { status?: number; data?: Result };
      data?: Result;
    }) ?? {};
  const result = response?.data ?? data;
  switch (result?.code) {
    case 'secret_detected_in_body':
      return '内容可能包含密钥，已阻止发布。草稿已保留，请移除敏感信息后重试。';
    case 'branch_not_pushed_to_remote':
      return '请先将来源分支推送到 GitHub，再创建草稿。';
    case 'gh_not_authenticated':
      return '请在本机终端运行 gh auth login 登录 GitHub，然后重试。';
    case 'gh_unavailable':
      return '无法连接 GitHub，请检查本机 GitHub CLI 和网络后重试。';
    case 'invalid_github_argument':
      return '请检查输入内容、长度或分支名称后重试。';
    case 'gh_output_truncated':
      return '结果过多，请缩小搜索范围，或在 GitHub 查看。';
    case 'idempotency_key_conflict':
      return '本次发布与上次内容不同，请核对 GitHub 记录后重新填写。';
    case 'scope_changed':
      return '仓库或登录账号已变化，请刷新仓库后重试。';
  }
  if (response?.status === 429 || result?.code === 'github_rate_limited') {
    const seconds = Number(result?.retryAfterSeconds);
    return `请求过于频繁，请${seconds > 0 ? `在 ${seconds} 秒后` : '稍后'}重试。`;
  }
  if (response?.status === 401 || response?.status === 403)
    return '当前账号没有此操作的权限，请联系工作区管理员后重试。';
  if (response?.status === 404) return '找不到这条记录，请刷新列表后重新选择。';
  if (response?.status === 504 || result?.code === 'gh_timeout')
    return 'GitHub 响应超时，请检查网络后重试。';
  return '暂时无法完成 GitHub 操作，请检查网络和仓库设置后重试。';
}
function changed(): never {
  throw { data: { code: 'scope_changed' } };
}
function url(
  scope: Pick<Scope, 'workspaceId'> & { rootId?: string },
  path: string,
  params: Record<string, string> = {},
) {
  const query = new URLSearchParams(params);
  if (scope.rootId) query.set('rootId', scope.rootId);
  return `/api/workspaces/${encodeURIComponent(scope.workspaceId)}/github/${path}${query.toString() ? `?${query}` : ''}`;
}
export async function readStatus(scope: Scope, signal: AbortSignal) {
  const status = await request<Status>(url(scope, 'status'), {
    signal,
    skipErrorHandler: true,
  });
  if ((status.rootId || status.available) && status.rootId !== scope.rootId)
    changed();
  return status;
}

export async function account(
  scope: Scope,
  signal: AbortSignal,
  probe?: Status,
) {
  const status = probe ?? (await readStatus(scope, signal));
  if (!status.installed)
    return '本机尚未安装 GitHub CLI，请安装 gh 后重新检测。';
  if (status.errorCode && status.errorCode !== 'gh_not_authenticated')
    return githubError({ data: { code: status.errorCode } });
  if (!status.authenticated || !status.account)
    return githubError({ data: { code: 'gh_not_authenticated' } });
  if (!status.available || !status.repository)
    return `已登录 @${status.account}，请先将项目的 origin 指向 GitHub 仓库。`;
  if (status.rootId !== scope.rootId) changed();
  const cap = await readGit<{ canGitHubWrite: boolean }>(
    gitUrl(
      { workspaceId: scope.workspaceId, rootId: scope.rootId },
      'capabilities',
    ),
    signal,
  ).catch(() => undefined);
  return {
    workspaceId: scope.workspaceId,
    rootId: scope.rootId,
    repository: status.repository,
    account: status.account,
    write: !!cap?.isRepository && cap.data.canGitHubWrite === true,
  };
}

function verify(result: Result, scope: Partial<Repository>) {
  if (result.available === false) throw { data: result };
  if (
    !result.rootId ||
    !result.repository ||
    (scope.rootId && result.rootId !== scope.rootId) ||
    (scope.repository && result.repository !== scope.repository)
  )
    changed();
}
export async function list(
  scope: Repository,
  type: Kind,
  state: string,
  search: string,
  page: number,
  signal: AbortSignal,
) {
  const result = await request<Result & List>(
    url(scope, type, {
      state,
      page: String(page),
      perPage: '30',
      ...(search ? { search } : {}),
    }),
    { signal, skipErrorHandler: true },
  );
  verify(result, scope);
  return result;
}
export async function detail(target: Target, signal: AbortSignal) {
  const result = await request<
    Result & { issue?: Detail; pull?: Detail; taskIds: string[] }
  >(url(target, `${target.type}/${target.number}`), {
    signal,
    skipErrorHandler: true,
  });
  verify(result, target);
  const item = target.type === 'issues' ? result.issue : result.pull;
  if (item?.number !== target.number) changed();
  return { item, ids: result.taskIds };
}
async function confirmAccount(scope: Account) {
  const current = await account(scope, new AbortController().signal);
  if (
    typeof current === 'string' ||
    !current.write ||
    current.account !== scope.account ||
    current.repository !== scope.repository
  )
    changed();
}
export async function publish(
  scope: Account,
  type: Kind,
  number: number | undefined,
  input: Publication,
  key: string,
) {
  await confirmAccount(scope);
  const path = number ? `${type}/${number}/comments` : type;
  const result = await request<
    Result & { succeeded: boolean; number?: number }
  >(url(scope, path), {
    method: 'POST',
    skipErrorHandler: true,
    headers: { 'Idempotency-Key': key },
    data: { ...input, rootId: scope.rootId },
  });
  verify(result, scope);
  if (!result.succeeded) throw { data: result };
  return result.number;
}
const taskPath = (id: string, type: Kind) =>
  `tasks/${encodeURIComponent(id)}/${type}`;
export async function linkTask(
  scope: Account,
  target: Target,
  id: string,
  remove = false,
) {
  verify(scope, target);
  if (scope.workspaceId !== target.workspaceId) changed();
  await confirmAccount(scope);
  const result = await request<Result & { linked: boolean }>(
    url(target, `${taskPath(id, target.type)}/${target.number}`),
    { method: remove ? 'DELETE' : 'PUT', skipErrorHandler: true },
  );
  verify(result, target);
  if (result.linked !== !remove) changed();
}
export async function sources(
  workspaceId: string,
  id: string,
  signal: AbortSignal,
) {
  const groups = await Promise.all(
    (['issues', 'pulls'] as const).map(async (type) => {
      const result = await request<
        Result & { items: { number: number; taskId: string }[] }
      >(url({ workspaceId }, taskPath(id, type)), {
        signal,
        skipErrorHandler: true,
      });
      if (!result?.available) return [];
      verify(result, {});
      return result.items
        .filter((item) => item.taskId === id)
        .map(
          ({ number }): Target => ({
            workspaceId,
            rootId: result.rootId,
            repository: result.repository,
            type,
            number,
            preview: false,
          }),
        );
    }),
  );
  return groups.flat();
}
