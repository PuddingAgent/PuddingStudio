/**
 * WorkspacePathPicker 的纯逻辑：校验结果解释、提交载荷构造、错误信息提取。
 *
 * 设计约束：
 * 1. 即时校验永远以 createDirectoryIfMissing=false 调用服务端（否则会在输入过程中真的建目录）；
 *    「目录不存在但可创建」由 canCreate + 用户勾选「自动创建」共同决定，提交时才随请求带 true。
 * 2. 服务端 PUT /api/workspaces/{id} 是整体覆盖语义：projectBasePath 缺省会清空已有值，
 *    因此编辑表单必须用 resolveEditProjectBasePath 回填，用户显式清空时才发送 null。
 * 3. 校验接口仅 Admin 可用；403/404/网络错误 → 降级为「无法在线校验」，不阻塞提交（服务端仍会强校验）。
 */
import {
  validateDirectory,
  type ValidateDirectoryResponse,
} from '@/services/platform/api';

export type PathCheckStatus =
  | 'idle' // 空值：使用系统默认目录
  | 'checking'
  | 'valid'
  | 'will-create' // 目录不存在，已勾选自动创建
  | 'needs-create' // 目录不存在，可创建但尚未勾选
  | 'invalid'
  | 'unavailable'; // 无法在线校验（非管理员 / 接口不可用），降级为纯文本输入

export interface PathCheckResult {
  status: PathCheckStatus;
  message?: string;
  normalizedPath?: string | null;
  isGitRepo?: boolean;
  /** 已绑定到其他工作区（提示用，不阻塞） */
  boundWorkspaceIds?: string[];
}

/** 把服务端校验响应解释成 UI 状态。 */
export function interpretValidation(
  res: ValidateDirectoryResponse,
  createIfMissing: boolean,
): PathCheckResult {
  const base = {
    normalizedPath: res.normalizedPath,
    isGitRepo: res.isGitRepo,
    boundWorkspaceIds: res.boundWorkspaceIds ?? [],
  };
  if (res.isValid) {
    return { ...base, status: 'valid', message: res.isGitRepo ? '目录可用（Git 仓库）' : '目录可用' };
  }
  if (!res.exists && res.canCreate) {
    return createIfMissing
      ? { ...base, status: 'will-create', message: '目录不存在，保存时将自动创建' }
      : { ...base, status: 'needs-create', message: '目录不存在，请勾选「目录不存在时自动创建」' };
  }
  return { ...base, status: 'invalid', message: res.message || '路径不可用' };
}

/** 请求失败（403/404/网络）时的降级结果。 */
export function unavailableResult(): PathCheckResult {
  return { status: 'unavailable', message: '暂时无法在线校验，将在保存时由服务端校验' };
}

export function isBlockingStatus(status: PathCheckStatus): boolean {
  return status === 'invalid' || status === 'needs-create';
}

/** 带降级的即时校验：永远 createDirectoryIfMissing=false。 */
export async function checkWorkspacePath(
  path: string | null | undefined,
  options: { createIfMissing?: boolean; excludeWorkspaceId?: string; signal?: AbortSignal } = {},
): Promise<PathCheckResult> {
  const trimmed = (path ?? '').trim();
  if (!trimmed) return { status: 'idle', message: '留空则使用系统默认工作区目录' };
  try {
    const res = await validateDirectory(
      {
        path: trimmed,
        createDirectoryIfMissing: false,
        excludeWorkspaceId: options.excludeWorkspaceId ?? null,
      },
      { signal: options.signal },
    );
    return interpretValidation(res, Boolean(options.createIfMissing));
  } catch {
    return unavailableResult();
  }
}

/** 创建场景：从表单值构造 projectBasePath / createDirectoryIfMissing 载荷。 */
export function buildCreateProjectBasePathPayload(values: {
  projectBasePath?: string | null;
  createDirectoryIfMissing?: boolean;
}): { projectBasePath?: string; createDirectoryIfMissing?: boolean } {
  const path = (values.projectBasePath ?? '').trim();
  if (!path) return {};
  return {
    projectBasePath: path,
    createDirectoryIfMissing: Boolean(values.createDirectoryIfMissing),
  };
}

/**
 * 编辑场景：防覆盖清空。
 * - 表单字段 undefined（未接入/未触碰）→ 回填工作区当前值；
 * - 用户显式清空（'' / 全空白）→ null（恢复系统默认目录）；
 * - 其余 → trim 后的路径。
 */
export function resolveEditProjectBasePath(
  formValue: string | null | undefined,
  current: string | null | undefined,
): string | null {
  if (formValue === undefined) return current?.trim() ? current : null;
  const trimmed = (formValue ?? '').trim();
  return trimmed ? trimmed : null;
}

/** 编辑场景完整载荷。路径未变化时不再要求 createDirectoryIfMissing。 */
export function buildEditProjectBasePathPayload(
  values: { projectBasePath?: string | null; createDirectoryIfMissing?: boolean },
  current: string | null | undefined,
): { projectBasePath: string | null; createDirectoryIfMissing: boolean } {
  const projectBasePath = resolveEditProjectBasePath(values.projectBasePath, current);
  return {
    projectBasePath,
    createDirectoryIfMissing: projectBasePath !== null && Boolean(values.createDirectoryIfMissing),
  };
}

/** 从 umi-request / axios 风格错误中尽量取出服务端 message。 */
export function extractApiErrorMessage(err: unknown, fallback: string): string {
  const e = err as {
    response?: { data?: { message?: string } };
    data?: { message?: string };
    info?: { errorMessage?: string };
    message?: string;
  } | null;
  const candidate =
    e?.response?.data?.message ?? e?.data?.message ?? e?.info?.errorMessage ?? undefined;
  if (typeof candidate === 'string' && candidate.trim()) return candidate;
  if (typeof e?.message === 'string' && e.message.trim() && !/^Request failed with status code/.test(e.message)) {
    return e.message;
  }
  return fallback;
}
