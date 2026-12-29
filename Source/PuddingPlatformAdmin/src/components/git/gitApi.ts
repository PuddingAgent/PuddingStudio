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
  detached?: boolean;
  ahead?: number;
  behind?: number;
  hasConflicts?: boolean;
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
export type Branch = {
  name: string;
  commit: string;
  current: boolean;
  isProtected?: boolean;
  worktreeId?: string | null;
  upstream?: string | null;
  ahead?: number | null;
  behind?: number | null;
};
export type Remote = {
  name: string;
  fetchUrl?: string | null;
  pushUrl?: string | null;
  gitHubRepository?: string | null;
  githubRepository?: string | null;
  isDefaultGitHub?: boolean;
};
export type Capabilities = {
  canRead?: boolean;
  canViewPhysicalPath?: boolean;
  canWrite?: boolean;
  canManage?: boolean;
  canGitHubRead?: boolean;
  canGitHubWrite?: boolean;
  isRepository?: boolean;
  rootId?: string;
};
export type WorktreeProtectDetail = {
  code: string;
  message: string;
};
export type WorktreeOverview = {
  worktreeId: string;
  name: string;
  kind: 'main' | 'task_managed' | 'registered' | 'unregistered' | string;
  isMain: boolean;
  branch?: string | null;
  head: string;
  detached: boolean;
  locked: boolean;
  prunable: boolean;
  lifecycleState: 'active' | 'dirty' | 'orphan' | 'reclaimable' | string;
  statusCategory: 'permanent' | 'reclaimable' | 'in_use' | 'protected' | string;
  reclaimable: boolean;
  occupied: boolean;
  dirty?: boolean | null;
  dirtyCount: number;
  ignoredCount: number;
  hasNestedRepository: boolean;
  mergedIntoDefault?: boolean | null;
  taskId?: string | null;
  taskDisplayKey?: string | null;
  title?: string | null;
  assignmentId?: string | null;
  agentId?: string | null;
  baseCommit?: string | null;
  purpose?: string | null;
  registrationState: string;
  createdAtUtc?: string | null;
  lastUsedAtUtc?: string | null;
  estimatedBytes?: number | null;
  protectReasons: string[];
  protectDetails: WorktreeProtectDetail[];
  worktreePath?: string | null;
  confirmToken?: string | null;
};
export type WorktreeListResult = {
  preview?: Pick<WorktreeOverview, 'worktreeId' | 'name' | 'branch' | 'head'>[];
  stale?: boolean;
  items: WorktreeOverview[];
  truncated: boolean;
  scope: string;
  defaultBranch?: string | null;
};
export type WorktreeReclaimPreview = {
  items: WorktreeOverview[];
  reclaimableCount: number;
  blockedCount: number;
  totalEstimatedBytes: number;
  expiresAtUtc: string;
};
export type WorktreeRemoveResult = {
  removed: boolean;
  worktreeId: string;
  branch?: string | null;
  branchPreserved: boolean;
};
export type Delivery = {
  deliveryId: string;
  revision: number;
  baseCommit: string;
  headCommit: string;
  frozenAt: string;
};
export type DiffFile = {
  path: string;
  originalPath?: string;
  physicalPath?: string;
  status?: string;
  additions?: number | null;
  deletions?: number | null;
  binary?: boolean;
  tooLarge?: boolean;
};
export type Manifest = Page<DiffFile> & {
  baseCommit?: string;
  headCommit?: string;
  totalFiles: number;
};
export type GitDiffPageRequest = Scope & {
  rootId: string;
  worktreeLabel?: string;
  mode:
    | 'working-tree'
    | 'staged'
    | 'unstaged'
    | 'untracked'
    | 'commit'
    | 'range'
    | 'delivery';
  path: string;
  originalPath?: string;
  fileStatus?: string;
  baseCommit?: string;
  headCommit?: string;
  siblingFiles?: DiffFile[];
  review?: Review;
  preview?: boolean;
};
export type OpenDiff = (request: GitDiffPageRequest) => void;
export type Comparison = {
  binary?: boolean;
  fileStatus?: string;
  originalPath?: string;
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

export type GitErrorInfo = {
  code?: string;
  text: string;
};

const errorMessages: Record<string, string> = {
  workspace_access_denied: '当前账号无权访问此仓库，请联系工作区管理员。',
  git_write_denied: '当前账号不能修改仓库，请联系管理员。',
  git_manage_denied: '当前账号不能管理仓库，请联系管理员。',
  git_resource_not_found: '找不到对应的分支、远程或工作树，请刷新后重试。',
  invalid_branch_name:
    '分支名称无效，请使用字母、数字、斜杠、点、下划线或连字符，且不要以连字符开头或包含连续点。',
  branch_exists: '该分支已存在，请换一个名称。',
  branch_already_exists: '该分支已存在，请换一个名称。',
  branch_protected: '当前分支或受保护的主干分支不能删除，请选择其他分支。',
  branch_checked_out_in_other_worktree:
    '其他工作树正在使用该分支，请先在对应工作树切换分支后再试。',
  invalid_remote_url:
    '远程地址无效，请使用不含账号密码或访问令牌的 HTTPS、SSH 或 git@ 地址。',
  remote_already_exists: '同名远程仓库已存在，请换一个名称。',
  worktree_dirty: '工作树有未提交的改动或未跟踪文件，请先提交或整理后再试。',
  worktree_occupied: '任务正在使用此工作树，请在任务结束后重试。',
  worktree_protected: '该工作树受保护，不能执行此操作。',
  worktree_path_exists: '同名工作树目录已存在，请更换工作树名称。',
  main_worktree: '主工作树受永久保护，不能移除。',
  host_worktree: '该工作树包含或位于宿主运行目录与数据根目录，不能移除。',
  confirm_token_required: '请先执行回收预演并获取确认凭证后再移除工作树。',
  invalid_confirm_token:
    '回收确认凭证已过期或与目标不匹配，请重新执行回收预演。',
  worktree_changed_since_preview:
    '预演后工作树的分支或提交已发生变化，已中止移除，请重新预演。',
  worktree_remove_failed:
    '移除工作树未能完成，原目录和文件已完整保留，请检查是否有程序占用文件。',
  nested_repository: '工作树子目录中存在嵌套仓库，受保护不能移除。',
  contains_worktree: '该目录下嵌套了其他工作树，受保护不能移除。',
  ignored_files:
    '工作树包含受保护的忽略文件，不能移除；如仅含构建缓存可勾选允许清理构建产物后重新预演。',
  hidden_index_entries: '工作树索引包含隐藏条目，受保护不能移除。',
  git_operation: '工作树存在进行中的合并、变基或锁文件，请先处理后再试。',
  not_merged: '该工作树提交尚未合入默认主干且未标记验收，不能移除。',
  unregistered_worktree: '未登记归属的工作树默认受保护，不能直接回收。',
  changed_since_finish: '工作树在标记释放后产生了新的提交或变动，不能直接回收。',
  cooldown: '工作树仍在冷却期内，暂不能回收。',
  locked: '该工作树已被锁定，不能移除。',
  detached_head: '该工作树处于分离头指针状态，受保护不能直接回收。',
  default_branch: '该工作树检出了默认主干分支，受保护不能移除。',
  invalid_lifecycle: '工作树生命周期记录异常或与当前状态不一致，已中止操作。',
  inspection_failed: '工作树巡检未通过，为防误删已禁止回收。',
  repo_busy_locked: '仓库正在处理其他操作，请稍后重试。',
  nothing_staged: '没有已暂存的改动，请先暂存文件。',
  git_output_limit: '仓库变更条目过多，请缩小范围或分批处理后再试。',
  git_write_failed: '操作未能完成，请刷新并检查仓库状态（如分支尚未合并）。',
  git_timeout: '操作超时，请刷新状态后重试。',
  invalid_git_argument: '参数无效，请检查输入内容后再试。',
};

export function describeWorktreeProtectCode(
  code: string,
  fallbackText?: string,
): string {
  if (Object.hasOwn(errorMessages, code)) return errorMessages[code];
  return fallbackText || '该工作树受保护，暂不能移除。';
}

export function gitErrorInfo(error: unknown): GitErrorInfo {
  const data = (
    error as { response?: { data?: { code?: string; error?: { code?: string } } } }
  )?.response?.data;
  const code = data?.code ?? data?.error?.code;
  if (code && Object.hasOwn(errorMessages, code)) {
    return { code, text: errorMessages[code] };
  }
  const status = (error as { response?: { status?: number } })?.response
    ?.status;
  switch (status) {
    case 401:
      return { code, text: '登录已过期，请重新登录后重试。' };
    case 403:
      return {
        code,
        text: '当前账号无法执行此操作，请联系工作区管理员开通权限。',
      };
    case 404:
      return {
        code,
        text: '找不到可查看的版本、分支或工作树，请刷新列表后重试。',
      };
    case 504:
      return { code, text: '读取或操作仓库超时，请缩小范围或重试。' };
    case 503:
      return {
        code,
        text: '仓库暂时不可用，请确认项目目录和 Git 安装后重试。',
      };
    default:
      return {
        code,
        text: '暂时无法完成请求，请检查网络或刷新仓库状态后重试。',
      };
  }
}

export function gitError(error: unknown) {
  const data = (error as { response?: { data?: { code?: string } } })?.response
    ?.data;
  if (data?.code && Object.hasOwn(errorMessages, data.code)) {
    return errorMessages[data.code];
  }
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
