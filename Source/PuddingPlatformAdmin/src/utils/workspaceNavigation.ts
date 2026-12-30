import { canDevelop, workspaceRoleFor } from '@/contracts/workspaceRole';

export type WorkspaceAccessLevel = 'ReadOnly' | 'Write' | 'Manage' | 'Admin';

export interface WorkspaceRouteContext {
  workspaceId?: string;
  agentId?: string;
  sessionId?: string | null;
}

export interface WorkspaceRoutePatch {
  workspaceId?: string | null;
  agentId?: string | null;
  sessionId?: string | null;
}

export interface WorkspaceNavigationItem {
  workspaceId: string;
  name?: string;
  teamName?: string;
  currentUserAccessLevel?: WorkspaceAccessLevel;
  currentUserRole?: string | null;
  isEnabled?: boolean;
  isFrozen?: boolean;
}

export interface WorkspaceRecentVisit {
  userId: string;
  workspaceId: string;
  agentId?: string;
  visitedAt: number;
}

export type WorkspaceAccessStatus = 'ok' | 'denied' | 'empty';

export interface WorkspaceAccessResolution<
  T extends WorkspaceNavigationItem = WorkspaceNavigationItem,
> {
  status: WorkspaceAccessStatus;
  workspace?: T;
  requestedWorkspaceId?: string;
  availableWorkspaces: T[];
}

export const RECENT_WORKSPACE_VISIT_KEY = 'pudding:recentWorkspaceVisit';
export const ADMIN_WORKSPACES_PATH = '/workspace';
export const PUDDING_WORKSPACES_PATH = ADMIN_WORKSPACES_PATH;

function appendQuery(path: string, params: URLSearchParams): string {
  const query = params.toString();
  return query ? `${path}?${query}` : path;
}

function clean(value?: string | null): string | undefined {
  return typeof value === 'string' ? value.trim() || undefined : undefined;
}

function canUseWorkspace(workspace: WorkspaceNavigationItem): boolean {
  return workspace.isEnabled !== false && workspace.isFrozen !== true;
}

export function getCurrentUserCacheKey(user?: {
  userid?: string;
  name?: string;
} | null): string | undefined {
  return clean(user?.userid);
}

export function getWorkspaceAccessLevelLabel(
  level?: WorkspaceAccessLevel,
): string {
  switch (level) {
    case 'Admin':
    case 'Manage':
      return '可管理';
    case 'Write':
      return '可读写';
    case 'ReadOnly':
      return '只读';
    default:
      return '';
  }
}

export function getWorkspaceAccessLevelColor(
  level?: WorkspaceAccessLevel,
): string {
  switch (level) {
    case 'Admin':
    case 'Manage':
      return 'purple';
    case 'Write':
      return 'green';
    case 'ReadOnly':
      return 'blue';
    default:
      return 'default';
  }
}

export function isReadOnlyWorkspaceAccess(
  level?: WorkspaceAccessLevel,
): boolean {
  return level === 'ReadOnly';
}

export function canWriteWorkspaceAccess(
  level?: WorkspaceAccessLevel,
): boolean {
  return level !== 'ReadOnly';
}

export function canManageWorkspaceAccess(
  level?: WorkspaceAccessLevel,
  isGlobalAdmin = false,
): boolean {
  if (isGlobalAdmin) return true;
  if (level === 'Manage' || level === 'Admin') return true;
  if (level === 'ReadOnly' || level === 'Write') return false;
  // 后端未返回 currentUserAccessLevel 时保持向后兼容，由服务端权限校验兜底
  return true;
}

export function buildWorkspacePath(): string {
  return PUDDING_WORKSPACES_PATH;
}

export function buildPortalPath(workspaceId: string, page: 'feedback' | 'artifacts' = 'feedback') {
  return `/workspace/${encodeURIComponent(workspaceId)}/${page}`;
}

export function workspaceLandingPath(workspace: WorkspaceNavigationItem, agentId?: string) {
  return canDevelop(workspaceRoleFor(workspace))
    ? buildChatPath({ workspaceId: workspace.workspaceId, agentId })
    : buildPortalPath(workspace.workspaceId);
}

export function buildWorkspaceSettingsPath(workspaceId: string, tab?: string): string {
  const params = new URLSearchParams();
  if (tab) params.set('tab', tab);
  return appendQuery(`/workspace/${encodeURIComponent(workspaceId)}`, params);
}

export function buildChatPath(context: WorkspaceRouteContext = {}): string {
  const params = new URLSearchParams();
  if (context.workspaceId) params.set('workspaceId', context.workspaceId);
  if (context.agentId) params.set('agentId', context.agentId);
  if (context.sessionId) params.set('sessionId', context.sessionId);
  return appendQuery('/chat', params);
}

function applyRouteParam(params: URLSearchParams, key: string, value?: string | null): void {
  if (value === undefined) return;
  const cleaned = clean(value);
  if (cleaned) {
    params.set(key, cleaned);
  } else {
    params.delete(key);
  }
}

export function buildChatPathWithQuery(context: WorkspaceRoutePatch = {}, currentSearch = ''): string {
  const params = new URLSearchParams(currentSearch);
  applyRouteParam(params, 'workspaceId', context.workspaceId);
  applyRouteParam(params, 'agentId', context.agentId);
  applyRouteParam(params, 'sessionId', context.sessionId);
  return appendQuery('/chat', params);
}

export function buildWorkspaceChatPath(workspaceId?: string): string {
  return buildChatPath({ workspaceId });
}

export function parseWorkspaceRouteContext(search: string): WorkspaceRouteContext {
  const params = new URLSearchParams(search);
  return {
    workspaceId: clean(params.get('workspaceId')) ?? clean(params.get('workspace')),
    agentId: clean(params.get('agentId')),
    sessionId: clean(params.get('sessionId')),
  };
}

/**
 * 从站内路由路径（可含查询串）提取请求访问的工作空间 ID。
 * 兼容 /chat?workspaceId=xxx、/workspace/:id[/...]、/workflows?workspace=xxx、/workspace-tasks?workspace=xxx。
 */
export function extractWorkspaceIdFromRoute(target?: string | null): string | undefined {
  const normalized = clean(target);
  if (!normalized) return undefined;
  try {
    const url = new URL(normalized, 'http://pudding.local');
    const pathname = url.pathname.startsWith('/admin/')
      ? url.pathname.slice('/admin'.length)
      : url.pathname;
    const match = pathname.match(/^\/workspace\/([^/]+)/);
    if (match?.[1]) {
      try {
        return clean(decodeURIComponent(match[1]));
      } catch {
        return clean(match[1]);
      }
    }
    if (pathname === '/workflows' || pathname === '/workspace-tasks') {
      return clean(url.searchParams.get('workspace')) ?? clean(url.searchParams.get('workspaceId'));
    }
    return parseWorkspaceRouteContext(url.search).workspaceId;
  } catch {
    return undefined;
  }
}

/**
 * 将站内目标路径中的工作空间 ID 替换为新的有权限工作空间，并清理旧工作区的 agentId/sessionId。
 */
export function replaceWorkspaceIdInRoute(
  target: string,
  nextWorkspaceId: string,
): string {
  const cleanedNext = clean(nextWorkspaceId);
  if (!cleanedNext) return target;
  try {
    const url = new URL(target, 'http://pudding.local');
    const rawPathname = url.pathname.startsWith('/admin/')
      ? url.pathname.slice('/admin'.length)
      : url.pathname;
    let pathname = rawPathname || '/';

    if (/^\/workspace\/[^/]+/.test(pathname)) {
      pathname = pathname.replace(
        /^\/workspace\/[^/]+/,
        `/workspace/${encodeURIComponent(cleanedNext)}`,
      );
    }

    // 仅保留与旧工作空间无关的页面位置，避免带入上一个账号的会话、任务或创建指令。
    const params = new URLSearchParams();
    if (pathname.startsWith('/workspace/')) {
      const tab = url.searchParams.get('tab');
      if (tab) params.set('tab', tab);
    } else if (pathname === '/workflows' || pathname === '/workspace-tasks') {
      params.set('workspace', cleanedNext);
    } else {
      return buildWorkspaceChatPath(cleanedNext);
    }
    return appendQuery(pathname, params);
  } catch {
    return buildWorkspaceChatPath(cleanedNext);
  }
}

export function resolveDefaultWorkspace(
  workspaces: WorkspaceNavigationItem[],
  requestedWorkspaceId?: string,
): string | undefined {
  if (requestedWorkspaceId) {
    const requested = workspaces.find((workspace) => workspace.workspaceId === requestedWorkspaceId);
    if (requested && canUseWorkspace(requested)) return requested.workspaceId;
  }

  const writable = workspaces.filter((item) => canUseWorkspace(item) && canDevelop(workspaceRoleFor(item)));
  return writable.find((workspace) => workspace.workspaceId === 'default')?.workspaceId
    ?? writable[0]?.workspaceId
    ?? workspaces.find((workspace) => workspace.workspaceId === 'default' && canUseWorkspace(workspace))?.workspaceId
    ?? workspaces.find(canUseWorkspace)?.workspaceId
    ?? workspaces.find((workspace) => workspace.workspaceId === 'default')?.workspaceId
    ?? workspaces[0]?.workspaceId;
}

/**
 * 统一解析当前账号对目标工作空间的访问结果：
 * - `empty`: 当前账号无任何有权限的工作空间（0 个）
 * - `denied`: 指定了 requestedWorkspaceId，但当前账号有权限的工作空间列表中不包含该工作空间
 * - `ok`: 匹配到目标工作空间（或未指定时选出默认可用工作空间）
 */
export function resolveWorkspaceAccess<T extends WorkspaceNavigationItem>(
  workspaces: T[],
  requestedWorkspaceId?: string,
): WorkspaceAccessResolution<T> {
  const requested = clean(requestedWorkspaceId);
  if (!workspaces || workspaces.length === 0) {
    return {
      status: 'empty',
      requestedWorkspaceId: requested,
      availableWorkspaces: [],
    };
  }

  const usable = workspaces.filter(canUseWorkspace);
  const availableWorkspaces = usable.length > 0 ? usable : workspaces;

  if (requested) {
    const matched = workspaces.find((workspace) => workspace.workspaceId === requested);
    if (matched) {
      return {
        status: 'ok',
        workspace: matched,
        requestedWorkspaceId: requested,
        availableWorkspaces,
      };
    }
    return {
      status: 'denied',
      requestedWorkspaceId: requested,
      availableWorkspaces,
    };
  }

  const fallbackId = resolveDefaultWorkspace(workspaces);
  const fallback =
    workspaces.find((workspace) => workspace.workspaceId === fallbackId) ??
    availableWorkspaces[0];

  if (!fallback) {
    return {
      status: 'empty',
      availableWorkspaces: [],
    };
  }

  return {
    status: 'ok',
    workspace: fallback,
    availableWorkspaces,
  };
}

/** 登录和工作台入口共用。多个候选时保留受保护的目标，由守卫展示选择列表。 */
export function resolveWorkspaceRedirect(
  workspaces: WorkspaceNavigationItem[],
  target: string,
): { target: string; notice?: string } {
  const requested = extractWorkspaceIdFromRoute(target);
  if (!requested) return { target };
  const access = resolveWorkspaceAccess(workspaces, requested);
  if (access.status === 'empty') return { target: '/welcome' };
  if (access.workspace) {
    if (!canDevelop(workspaceRoleFor(access.workspace)) &&
        !/^\/(?:admin\/)?workspace\/[^/]+\/(feedback|artifacts)\/?(?:[?#]|$)/.test(target)) {
      return { target: buildPortalPath(access.workspace.workspaceId) };
    }
    return { target };
  }
  const [only] = access.availableWorkspaces;
  if (access.availableWorkspaces.length === 1 && canUseWorkspace(only)) {
    return {
      target: canDevelop(workspaceRoleFor(only))
        ? replaceWorkspaceIdInRoute(target, only.workspaceId)
        : buildPortalPath(only.workspaceId),
      notice: `原工作空间暂不可访问，已切换至「${only.name || only.workspaceId}」。`,
    };
  }
  const path = target.split(/[?#]/)[0];
  return {
    target: ['/chat', '/workflows', '/workspace-tasks'].includes(path) || path.startsWith('/workspace/')
      ? target
      : buildWorkspaceChatPath(requested),
  };
}

export function resolveDefaultAgent<T extends { agentId: string; isEnabled?: boolean; isFrozen?: boolean }>(
  agents: T[],
  requestedAgentId?: string,
): string | undefined {
  if (requestedAgentId) {
    const requested = agents.find((agent) => agent.agentId === requestedAgentId);
    if (requested && requested.isEnabled !== false && requested.isFrozen !== true) return requested.agentId;
  }

  return agents.find((agent) => agent.isEnabled !== false && agent.isFrozen !== true)?.agentId
    ?? agents.find((agent) => agent.isEnabled !== false)?.agentId
    ?? agents[0]?.agentId;
}

export function readRecentWorkspaceVisit(
  currentUserId?: string,
): WorkspaceRecentVisit | undefined {
  if (typeof window === 'undefined') return undefined;
  const expectedUserId = clean(currentUserId);
  if (!expectedUserId) return undefined;
  try {
    const raw = window.localStorage.getItem(RECENT_WORKSPACE_VISIT_KEY);
    if (!raw) return undefined;
    const parsed = JSON.parse(raw) as Partial<WorkspaceRecentVisit>;
    const workspaceId = clean(parsed.workspaceId);
    if (!workspaceId || clean(parsed.userId) !== expectedUserId) {
      clearRecentWorkspaceVisit();
      return undefined;
    }
    return {
      userId: expectedUserId,
      workspaceId,
      agentId: clean(parsed.agentId),
      visitedAt: typeof parsed.visitedAt === 'number' ? parsed.visitedAt : 0,
    };
  } catch {
    clearRecentWorkspaceVisit();
    return undefined;
  }
}

export function rememberWorkspaceVisit(
  visit: Pick<WorkspaceRecentVisit, 'workspaceId'> & Partial<WorkspaceRecentVisit>,
): void {
  if (typeof window === 'undefined') return;
  const workspaceId = clean(visit.workspaceId);
  if (!workspaceId) return;
  const userId = clean(visit.userId);
  if (!userId) return;
  const payload: WorkspaceRecentVisit = {
    userId,
    workspaceId,
    agentId: clean(visit.agentId),
    visitedAt: visit.visitedAt ?? Date.now(),
  };
  try {
    window.localStorage.setItem(RECENT_WORKSPACE_VISIT_KEY, JSON.stringify(payload));
  } catch {
    // localStorage can be unavailable in privacy modes; routing still works without recents.
  }
}

export function clearRecentWorkspaceVisit(): void {
  if (typeof window === 'undefined') return;
  try {
    window.localStorage.removeItem(RECENT_WORKSPACE_VISIT_KEY);
  } catch {
    // ignore storage failures
  }
}

export function resolveWorkspaceEntryPath(
  workspaces: WorkspaceNavigationItem[],
  recentVisit?: Pick<WorkspaceRecentVisit, 'workspaceId' | 'agentId'>,
): string {
  if (recentVisit?.workspaceId) {
    const recent = workspaces.find((workspace) => workspace.workspaceId === recentVisit.workspaceId);
    if (recent && canUseWorkspace(recent)) {
      return workspaceLandingPath(recent, recentVisit.agentId);
    }
  }

  const available = workspaces.filter(canUseWorkspace);
  if (available.length === 1) {
    return workspaceLandingPath(available[0]);
  }

  const writable = available.filter((item) => canDevelop(workspaceRoleFor(item)));
  if (!writable.length && available.length) return buildPortalPath(available[0].workspaceId);
  if (writable.length === 1) return buildWorkspaceChatPath(writable[0].workspaceId);
  return buildWorkspacePath();
}
