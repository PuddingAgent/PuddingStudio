import { request } from '@umijs/max';
import type {
  AgentConversationView,
  AgentStatusProjection,
  MessageProcessDetailsView,
} from './types';
import type { PermissionMode } from '../types/chatStateTypes';
import { PERMISSION_MODES } from '../types/chatStateTypes';
import { getAgentConversationFromSnapshot as buildConversationFromSnapshot } from './conversationSnapshotAdapter';

export async function listAgentStatuses(
  workspaceId: string,
): Promise<AgentStatusProjection[]> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/agents/status`,
    { method: 'GET' },
  );
}

const isNotModifiedResponse = (error: unknown): boolean => {
  const responseStatus = (error as { response?: { status?: unknown } })
    ?.response?.status;
  const status = responseStatus ?? (error as { status?: unknown })?.status;
  return Number(status) === 304;
};

const isNotFoundResponse = (error: unknown): boolean => {
  const responseStatus = (error as { response?: { status?: unknown } })
    ?.response?.status;
  const status = responseStatus ?? (error as { status?: unknown })?.status;
  return Number(status) === 404 || Number(status) === 410;
};

export async function getAgentConversation(
  workspaceId: string,
  agentId: string,
  knownCursor?: number,
  signal?: AbortSignal,
): Promise<AgentConversationView | null> {
  const qs =
    knownCursor && knownCursor > 0 ? `?knownCursor=${knownCursor}` : '';
  const url = `/api/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/conversation${qs}`;
  const options: { method: 'GET'; skipErrorHandler: true; signal?: AbortSignal } =
    { method: 'GET', skipErrorHandler: true };
  if (signal) options.signal = signal;
  try {
    return await request(url, options);
  } catch (error) {
    if (isNotModifiedResponse(error)) return null;
    throw error;
  }
}

/**
 * 阶段 D2c：优先用统一打开快照构造现有渲染契约；新端点不可用或活动 Turn
 * 未终态时由适配层回退旧投影（过渡期兼容，D3c 退役）。
 */
export async function getAgentConversationFromSnapshot(
  workspaceId: string,
  agentId: string,
  ownerUserId = 'single-user',
  signal?: AbortSignal,
): Promise<AgentConversationView | null> {
  return buildConversationFromSnapshot(workspaceId, agentId, ownerUserId, signal, {
    getLegacyConversation: (ws, ag, legacySignal) =>
      getAgentConversation(ws, ag, undefined, legacySignal),
  });
}

/** 明细请求选项（F01/AU-F01-1）：外部取消信号 + 有界超时。 */
export interface AgentMessageProcessItemsOptions {
  /** 调度器持有的取消信号：会话切换/卸载时由 AbortController 触发。 */
  signal?: AbortSignal;
  /** 有界超时（毫秒）；到时主动 abort，真实终止底层 transport。 */
  timeoutMs?: number;
}

export async function getAgentMessageProcessItems(
  workspaceId: string,
  agentId: string,
  messageId: string,
  options?: AgentMessageProcessItemsOptions,
): Promise<MessageProcessDetailsView> {
  const external = options?.signal;
  // 内部 controller 统一承载两类取消：外部 signal（会话切换/卸载）与
  // 超时定时器。abort 直接作用于传给 transport 的 signal，HTTP 请求被
// 真实终止；不用 Promise.race 把仍在跑的请求从并发计数里摘掉。
  const controller = new AbortController();
  const abortFromExternal = () => controller.abort();
  if (external) {
    if (external.aborted) controller.abort();
    else external.addEventListener('abort', abortFromExternal, { once: true });
  }
  const timer =
    options?.timeoutMs && options.timeoutMs > 0
      ? setTimeout(() => controller.abort(), options.timeoutMs)
      : null;
  try {
    return await request(
      `/api/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/conversation/messages/${encodeURIComponent(messageId)}/process-items`,
      { method: 'GET', skipErrorHandler: true, signal: controller.signal },
    );
  } catch (error) {
    // 失效/已清理的 stale messageId（404/410）静默降级为空明细，
    // 配合 skipErrorHandler 避免全局错误拦截器弹出红色错误 toast。
    if (isNotFoundResponse(error)) {
      return { messageId, runId: null, processItems: [] };
    }
    throw error;
  } finally {
    if (timer) clearTimeout(timer);
    if (external) external.removeEventListener('abort', abortFromExternal);
  }
}

// ─── Agent 级访问级别 REST（用户 2026-09-19）─────────────
// 权限配置跟随 **Agent** 主体（不是工作区、不是全局），契约对齐后端
// WorkspaceAgentApiController：
//   GET /api/workspaces/{workspaceId}/agents/{agentId}/access-level
//     → { agentId, level: "auto"|"full", fullAccessActive, expiresAtUtc, temporary }
//   PUT 同路径 body { level, durationSeconds? }（留空=持久、非空=临时）[需 admin]
// 读失败返回 null（不伪造状态，调用方保持现值）；写失败返回 false 由调用方回读后端。

/** 后端访问级别读结果（已做过期回落：level 不会返回陈旧的 full）。 */
export interface AgentAccessLevelState {
  mode: PermissionMode;
  /** 仅 fullTemporary 有值；用于安排到期后的自动刷新。 */
  expiresAtUtc: string | null;
}

/** 「完全访问（5 分钟）」的时长，与后端一致。 */
const TEMPORARY_DURATION_SECONDS = 300;

function toAgentAccessLevelState(data: unknown): AgentAccessLevelState | null {
  if (!data || typeof data !== 'object') return null;
  const raw = data as {
    level?: unknown;
    fullAccessActive?: unknown;
    expiresAtUtc?: unknown;
    temporary?: unknown;
  };
  const level = typeof raw.level === 'string' ? raw.level.toLowerCase() : null;
  if (level !== 'auto' && level !== 'full') return null;
  if (raw.fullAccessActive === false || level === 'auto') {
    return { mode: 'auto', expiresAtUtc: null };
  }
  const expiresAtUtc =
    typeof raw.expiresAtUtc === 'string' && raw.expiresAtUtc.length > 0
      ? raw.expiresAtUtc
      : null;
  const mode: PermissionMode =
    raw.temporary === true || expiresAtUtc ? 'fullTemporary' : 'full';
  return PERMISSION_MODES.includes(mode) ? { mode, expiresAtUtc } : null;
}

/** 读取指定 Agent 的访问级别；端点不可用/网络失败时返回 null。 */
export async function loadAgentAccessLevel(
  workspaceId: string,
  agentId: string,
): Promise<AgentAccessLevelState | null> {
  try {
    const data = await request<unknown>(
      `/api/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/access-level`,
      { method: 'GET', skipErrorHandler: true },
    );
    return toAgentAccessLevelState(data);
  } catch {
    return null;
  }
}

/** 写回指定 Agent 的访问级别（幂等 PUT）；成功返回 true。 */
export async function saveAgentAccessLevel(
  workspaceId: string,
  agentId: string,
  mode: PermissionMode,
): Promise<boolean> {
  try {
    await request(
      `/api/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/access-level`,
      {
        method: 'PUT',
        data: {
          level: mode === 'auto' ? 'auto' : 'full',
          durationSeconds:
            mode === 'fullTemporary' ? TEMPORARY_DURATION_SECONDS : undefined,
        },
        skipErrorHandler: true,
      },
    );
    return true;
  } catch {
    return false;
  }
}

/** 服务端日志级别快照（Debug 按钮的数据源；接口见 PuddingHost 的 DiagnosticsLogLevelController）。 */
export interface ServerLogLevelSnapshot {
  /** 当前生效级别（Serilog 正式名）。 */
  level: string;
  /** 是否处于会放大日志量的档位（Verbose/Debug）。 */
  isVerbose: boolean;
  /** 可切换的级别。 */
  supportedLevels: string[];
  /** 持久化文件路径（便于用户知道改到哪去了）。 */
  configFile: string;
}

/** 读取服务端日志级别。 */
export async function loadServerLogLevel(): Promise<ServerLogLevelSnapshot> {
  return request('/api/admin/diagnostics/log-level', { method: 'GET' });
}

/**
 * 切换服务端日志级别。
 * 服务端"先落盘、后生效"：失败会返回错误，且不会出现"界面显示已开启、实际没生效"的假象。
 */
export async function setServerLogLevel(
  level: string,
): Promise<ServerLogLevelSnapshot> {
  return request('/api/admin/diagnostics/log-level', {
    method: 'PUT',
    data: { level },
  });
}

// ── Agent 级思考强度 REST ─────────────────────────
// 后端真源是 Agent 实例 manifest 的 reasoningEffort（聊天执行的 profile resolver 只读它），
// 改完后飞书等不带 metadata 的渠道会自动继承：
//   GET /api/workspaces/{ws}/agents/{id} → WorkspaceAgentDto.reasoningEffort: "high"|"max"|null
//   PUT /api/workspaces/{ws}/agents/{id}/reasoning-effort  body { reasoningEffort }
// 读失败返回 null（不伪造状态）；写失败返回 false 由调用方回读。

export type AgentReasoningEffort = 'high' | 'max';

/** 归一化后端返回值：只认 high/max，其余（null、旧值、未知）一律视为“无显式配置”。 */
function toAgentReasoningEffort(data: unknown): AgentReasoningEffort | null {
  if (!data || typeof data !== 'object') return null;
  const raw = (data as { reasoningEffort?: unknown }).reasoningEffort;
  if (typeof raw !== 'string') return null;
  const value = raw.toLowerCase();
  return value === 'high' || value === 'max' ? value : null;
}

/** 读取该 Agent 的持久化思考强度；null = 无显式配置或端点不可用。 */
export async function loadAgentReasoningEffort(
  workspaceId: string,
  agentId: string,
): Promise<AgentReasoningEffort | null> {
  try {
    const data = await request<unknown>(
      `/api/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}`,
      { method: 'GET', skipErrorHandler: true },
    );
    return toAgentReasoningEffort(data);
  } catch {
    return null;
  }
}

/**
 * 写回该 Agent 的思考强度（幂等 PUT）；成功返回 true。
 * 后端拒绝非法档位（400）——调用方不应静默忽略 false，否则界面会说谎。
 */
export async function saveAgentReasoningEffort(
  workspaceId: string,
  agentId: string,
  effort: AgentReasoningEffort,
): Promise<boolean> {
  try {
    await request(
      `/api/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/reasoning-effort`,
      {
        method: 'PUT',
        data: { reasoningEffort: effort },
        skipErrorHandler: true,
      },
    );
    return true;
  } catch {
    return false;
  }
}
