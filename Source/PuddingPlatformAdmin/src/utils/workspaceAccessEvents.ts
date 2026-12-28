export interface WorkspaceAccessDeniedEventDetail {
  workspaceId?: string;
  message?: string;
}

export interface WorkspaceWriteDeniedErrorInfo {
  workspaceId?: string;
  requiredLevel?: string;
  message?: string;
}

export const WORKSPACE_ACCESS_DENIED_EVENT = 'pudding:workspace-access-denied';

type Listener = (detail: WorkspaceAccessDeniedEventDetail) => boolean | undefined;

const listeners = new Set<Listener>();

function clean(value: unknown): string | undefined {
  return typeof value === 'string' && value.trim() ? value.trim() : undefined;
}

function readErrorPayload(error: unknown): {
  status?: number;
  data?: Record<string, unknown>;
} {
  if (!error || typeof error !== 'object') return {};
  const err = error as Record<string, unknown>;
  const response = err.response as Record<string, unknown> | undefined;
  const statusRaw = response?.status ?? err.status;
  const status = typeof statusRaw === 'number' ? statusRaw : Number(statusRaw);
  const rawData = response?.data ?? err.data ?? err.info;
  const data =
    rawData && typeof rawData === 'object'
      ? (rawData as Record<string, unknown>)
      : undefined;
  return {
    status: Number.isFinite(status) ? status : undefined,
    data,
  };
}

export function isWorkspaceAccessDeniedError(
  error: unknown,
): WorkspaceAccessDeniedEventDetail | null {
  const { status, data } = readErrorPayload(error);
  if (status !== 403 || !data) return null;
  const code = clean(data.code) ?? clean(data.errorCode);
  if (code !== 'workspace_access_denied') return null;
  return {
    workspaceId: clean(data.workspaceId),
    message: clean(data.message) ?? clean(data.errorMessage),
  };
}

export function isWorkspaceWriteDeniedError(
  error: unknown,
): WorkspaceWriteDeniedErrorInfo | null {
  const { status, data } = readErrorPayload(error);
  if (status !== 403 || !data) return null;
  const code = clean(data.code) ?? clean(data.errorCode);
  if (code !== 'workspace_write_denied') return null;
  return {
    workspaceId: clean(data.workspaceId),
    requiredLevel: clean(data.requiredLevel),
    message: clean(data.message) ?? clean(data.errorMessage),
  };
}

/**
 * 广播 403 workspace_access_denied 事件。
 * 返回 true 表示当前已有 WorkspaceAccessGuard 正在接管展示引导页，调用方可避免重复弹出错误 toast。
 */
export function emitWorkspaceAccessDenied(
  detail: WorkspaceAccessDeniedEventDetail,
): boolean {
  const normalized: WorkspaceAccessDeniedEventDetail = {
    workspaceId: clean(detail.workspaceId),
    message: clean(detail.message),
  };
  let handled = false;
  for (const listener of Array.from(listeners)) {
    try {
      if (listener(normalized) !== false) handled = true;
    } catch {
      // ignore listener errors
    }
  }
  if (typeof window !== 'undefined' && typeof window.dispatchEvent === 'function') {
    try {
      window.dispatchEvent(
        new CustomEvent<WorkspaceAccessDeniedEventDetail>(
          WORKSPACE_ACCESS_DENIED_EVENT,
          { detail: normalized },
        ),
      );
    } catch {
      // ignore CustomEvent errors in older environments
    }
  }
  return handled;
}

export function subscribeWorkspaceAccessDenied(listener: Listener): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}
