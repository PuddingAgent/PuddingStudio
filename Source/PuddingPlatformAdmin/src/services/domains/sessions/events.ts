import { request } from '@umijs/max';
import { recordPerfEvent } from '@/utils/perfEventRuntime';
import type {
  ActiveCompactionSnapshot,
  ContextCompactionLevel,
  ContextCompactionMode,
  ContextCompactionResult,
  ContextHealthState,
  TokenUsageDto,
} from './context';

// ── ADR-056: projected cursor ──────────────────────────────────

export interface ProjectedCursor {
  sessionId: string;
  projectedThroughSequence: number;
}

/** 获取会话的投影游标（ChatMessages 已物化到该 Sequence）。 */
export async function getProjectedCursor(sessionId: string): Promise<ProjectedCursor> {
  return request(`/api/sessions/${encodeURIComponent(sessionId)}/projected-cursor`, {
    method: 'GET',
  });
}

// ── P0: Conversation Bootstrap ─────────────────────────────────

export interface ConversationBootstrapResponse {
  conversation: { conversationId: string; sessionId: string };
  turns: Array<{
    turnId: string;
    status: 'active' | 'completed' | 'failed' | 'cancelled';
    userMessageId: string;
    assistantMessageId: string;
    createdAt: number;
    terminalSequence?: number | null;
    errorCode?: string | null;
    errorMessage?: string | null;
  }>;
  messages: Array<{
    id: number;
    role: string;
    content: string;
    createdAt: number;
  }>;
  lifecycleEvents: unknown[];
  /** 服务端权威的压缩运行态（会话预初始化）。缺失 = 旧后端，客户端退回事件推断。 */
  compactionRunning?: boolean;
  activeCompaction?: ActiveCompactionSnapshot | null;
  subAgentEvents: unknown[];
  snapshotCursor: number;
  hasMoreHistory: boolean;
  historyCursor: string | null;
}

/** P0: 初始化加载 — 获取 conversation 快照、turns、messages、cursor。 */
export async function getConversationBootstrap(
  conversationId: string,
  messageLimit?: number,
): Promise<ConversationBootstrapResponse> {
  const params = new URLSearchParams();
  if (messageLimit) params.set('messageLimit', String(messageLimit));
  const qs = params.toString();
  return request(`/api/conversations/${encodeURIComponent(conversationId)}/bootstrap${qs ? `?${qs}` : ''}`, {
    method: 'GET',
  });
}

/** ADR-057: 查询会话事件（用于 gap recovery）。 */
export async function getSessionEvents(
  sessionId: string,
  options?: { afterSequence?: number; limit?: number },
): Promise<{ events: unknown[]; hasMore: boolean }> {
  const params = new URLSearchParams();
  if (options?.afterSequence != null) params.set('from', String(options.afterSequence));
  if (options?.limit) params.set('limit', String(options.limit));
  const qs = params.toString();
  return request(`/api/sessions/${encodeURIComponent(sessionId)}/events${qs ? `?${qs}` : ''}`, {
    method: 'GET',
  });
}

/** Explicit expansion of persisted failure details; never load full events on chat open. */
export async function getTurnErrorDiagnostic(sessionId: string, turnId: string): Promise<Record<string, unknown>> {
  return request(`/api/conversations/${encodeURIComponent(sessionId)}/turns/${encodeURIComponent(turnId)}/diagnostic`, {
    method: 'GET',
  });
}

// ── TR-01 / CU-02: canonical 轨迹合同（消息 UI 方案 §7.1 冻结）──
// 服务端 SessionEventsController 对 SSE/replay/bootstrap 三路径下发同一
// canonical 信封：eventId/sequence/type/occurredAt/runId/turnId/…/payload。
// 前端只消费 canonical 事件名（ConversationEventTypes），不存在
// canonical → legacy 映射；缺失必需字段按协议错误暴露（见 canonicalEvents.ts）。

/** 冻结的执行事件最小公共字段（消息 UI 方案 §7.1）。 */
export interface ExecutionEventDto {
  eventId: string;
  sequence: number;
  occurredAt: string;
  runId: string;
  turnId: string;
  step?: number;
  requestId?: string;
  type: string;
}

/** Tool-owned presentation 八类 intent（Core ToolPresentationIntentKind）。 */
export type ToolPresentationKind =
  | 'generic'
  | 'terminal'
  | 'diff'
  | 'search'
  | 'read'
  | 'web'
  | 'delegation'
  | 'job';

export interface ToolPresentationDto {
  kind: ToolPresentationKind;
  meta?: Record<string, unknown>;
}

/** 工具事件扩展字段：toolCallId 必填；缺失即协议错误。 */
export interface ToolExecutionEventDto extends ExecutionEventDto {
  toolCallId: string;
  parentToolCallId?: string;
  durationMs?: number;
  presentation?: ToolPresentationDto;
}

/** SSE 信封身份字段（canonical；voice/camera 等非信封帧可能不携带）。 */
interface ConversationEventEnvelopeBase {
  /** Redacted runtime failure report, persisted with turn.failed. */
  diagnostic?: Record<string, unknown>;
  eventId?: string;
  sequence?: number;
  /** 前端游标锚点：SSE id（committed sequence）。 */
  sequenceNum?: number;
  occurredAt?: string;
  conversationId?: string;
  commandId?: string;
  turnId?: string;
  runId?: string;
  messageId?: string;
  schemaVersion?: number;
}

export function projectConversationEventEnvelope(
  data: Record<string, unknown>,
  rawType: string,
  sequenceNum?: number,
): AdminChatStreamEvent {
  const payload =
    data.payload &&
    typeof data.payload === 'object' &&
    !Array.isArray(data.payload)
      ? (data.payload as Record<string, unknown>)
      : {};
  const terminalMessage =
    rawType === 'turn.failed' &&
    typeof payload.errorMessage === 'string'
      ? payload.errorMessage
      : undefined;
  return {
    ...data,
    ...payload,
    ...(data.conversationId != null ? { conversationId: data.conversationId } : {}),
    type: rawType as AdminChatStreamEvent['type'],
    ...(terminalMessage ? { message: terminalMessage } : {}),
    ...(sequenceNum !== undefined ? { sequenceNum } : {}),
  } as AdminChatStreamEvent;
}

/**
 * 从错误响应体里取出结构化 `code`。
 *
 * 这是区分「可恢复」与「终态」的唯一依据：SSE 的 410 既可能是
 * `snapshot_required`（服务端要求重取快照，可恢复），也可能是
 * `conversation_frozen`（会话终态）。只看状态码会让两者不可区分，
 * 于是可恢复的情况会被误当成「会话消失」。
 *
 * 读失败（非 JSON、body 已消费、测试替身无 json()）一律返回 undefined，
 * 由调用方按原有状态码逻辑处理——不得因解析失败而改变错误分类。
 */
async function readStreamErrorCode(
  resp: { json?: () => Promise<unknown> },
): Promise<string | undefined> {
  try {
    if (typeof resp.json !== 'function') return undefined;
    const body = (await resp.json()) as { code?: unknown } | null;
    return typeof body?.code === 'string' ? body.code : undefined;
  } catch {
    return undefined;
  }
}

/** SSE 订阅会话事件流（含 subagent.spawned / subagent.completed）。
 * P0 v3: 支持 Last-Event-ID 重连、generation token、cursor 校验。
 */
export function subscribeSessionEvents(
  sessionId: string,
  onEvent: (ev: AdminChatStreamEvent) => void,
  signal?: AbortSignal,
  options?: {
    onError?: (error: Error, httpStatus?: number, code?: string) => void;
    /** SSE 响应头已通过、流可读（连接健康事实）。 */
    onOpen?: () => void;
    /** SSE 注释心跳只证明连接存活，不产生会话事件或推进游标。 */
    onHeartbeat?: () => void;
    /** 流正常结束（非 abort）；调用方决定是否重连。 */
    onClose?: () => void;
    afterSequence?: number;
    generation?: number;
  },
): void {
  const onError = options?.onError;
  const generation = options?.generation;
  const url = `/api/sessions/${encodeURIComponent(sessionId)}/events/stream`;
  const token = localStorage.getItem('pudding_token');
  const headers: Record<string, string> = {};
  if (token) headers.Authorization = `Bearer ${token}`;

  // S3（时效语义）：游标是「客户端已应用到哪」的唯一权威表述，必须显式下发（含 0）。
  // 此前只在 >0 时发送，导致「显式 0（有意全量回放）」与「无游标（客户端没有权威位置）」
  // 在协议上不可区分；而服务端现在对无游标只推实时帧（fail-safe）。
  if (options?.afterSequence != null) {
    headers['Last-Event-ID'] = String(Math.max(0, options.afterSequence));
  }

  const startedAt = performance.now();
  recordPerfEvent('chat.sse.fetchStart', { sessionId, url, afterSequence: options?.afterSequence, generation });

  fetch(url, { headers, signal })
    .then(async (resp) => {
      recordPerfEvent('chat.sse.response', {
        sessionId,
        status: resp.status,
        ok: resp.ok,
        hasBody: Boolean(resp.body),
        contentType: resp.headers.get('content-type') ?? undefined,
        elapsedMs: Math.round(performance.now() - startedAt),
      });
      if (!resp.ok || !resp.body) {
        const httpStatus = resp.status;
        const code = await readStreamErrorCode(resp);
        recordPerfEvent('chat.sse.error', { sessionId, status: httpStatus, code });
        const msg = `SSE stream failed: HTTP ${httpStatus} for session ${sessionId}`;
        onError?.(new Error(msg), httpStatus, code);
        return;
      }

      const reader = resp.body.getReader();
      options?.onOpen?.();
      const decoder = new TextDecoder();
      let buf = '';
      let chunkCount = 0;
      let eventCount = 0;
      let lastEventType = '';
      let lastEventId = '';
      let lastSequenceNum = options?.afterSequence ?? 0;

      while (true) {
        const { done, value } = await reader.read();
        if (done) break;
        chunkCount++;
        const chunkText = decoder.decode(value, { stream: true });
        buf += chunkText;
        recordPerfEvent('chat.sse.chunk', {
          sessionId,
          chunkCount,
          bytes: value.byteLength,
          chars: chunkText.length,
          bufferedChars: buf.length,
        });
        const lines = buf.split('\n');
        buf = lines.pop() || '';
        for (const line of lines) {
          if (line.startsWith(':')) {
            options?.onHeartbeat?.();
          } else if (line.startsWith('id: ')) {
            // ADR-056: SSE id field carries the committed sequence number.
            lastEventId = line.slice(4).trim();
          } else if (line.startsWith('event: ')) {
            lastEventType = line.slice(7).trim();
          } else if (line.startsWith('data: ')) {
            let data: Record<string, unknown>;
            try {
              const parsed: unknown = JSON.parse(line.slice(6));
              if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) {
                throw new Error('Expected a session event object');
              }
              data = parsed as Record<string, unknown>;
            } catch (error) {
              recordPerfEvent('chat.sse.parseError', {
                sessionId,
                eventType: lastEventType,
                sseId: lastEventId || undefined,
                lineChars: line.length,
                error: error instanceof Error ? error.message : String(error),
              });
              continue;
            }

            // P0: Extract sequence from SSE id (primary) or data payload (fallback)
            const seqNum = /^\d+$/.test(lastEventId) ? Number(lastEventId) : (data.sequenceNum ?? data.sequence ?? undefined);
            const seq = typeof seqNum === 'number' && Number.isFinite(seqNum) ? seqNum : undefined;

            // P0: Validate SSE id == envelope sequence (if both present)
            if (seq !== undefined && data.sequence !== undefined && String(seq) !== String(data.sequence)) {
              recordPerfEvent('chat.sse.sequenceMismatch', {
                sessionId,
                sseId: lastEventId,
                dataSequence: data.sequence,
                eventType: lastEventType,
              });
            }

            // A failed consumer must not acknowledge the frame or read past it.
            try {
              await onEvent(projectConversationEventEnvelope(data, lastEventType, seq));
            } catch (error) {
              void reader.cancel().catch(() => undefined);
              throw error;
            }
            eventCount++;
            if (seq !== undefined && seq > lastSequenceNum) {
              lastSequenceNum = seq;
            }

            recordPerfEvent('chat.sse.event', {
              sessionId,
              eventType: lastEventType,
              eventCount,
              sequenceNum: seq,
              sseId: lastEventId || undefined,
              dataChars: line.length,
            });
          }
        }
      }
      recordPerfEvent('chat.sse.complete', {
        sessionId,
        chunkCount,
        eventCount,
        lastSequenceNum,
        bufferedChars: buf.length,
        elapsedMs: Math.round(performance.now() - startedAt),
      });
      options?.onClose?.();
    })
    .catch((error) => {
      recordPerfEvent('chat.sse.error', {
        sessionId,
        error: error instanceof Error ? error.message : String(error),
        aborted: signal?.aborted === true,
        elapsedMs: Math.round(performance.now() - startedAt),
      });
      if (!signal?.aborted) {
        onError?.(error instanceof Error ? error : new Error(String(error)));
      }
    });
}

export type AdminChatStreamEvent = ConversationEventEnvelopeBase &
  (
  | {
      type: 'metadata';
      messageId: string;
      sessionId: string;
      routeDecisionId?: string;
      source_type?: string;
      source_id?: string;
      source_name?: string;
      agent_id?: string;
      audience?: 'agent' | 'all';
      target_agent_ids?: string;
      avatar_url?: string;
      fanout_index?: string;
      fanout_count?: string;
      inputMode?: string;
      cameraSessionId?: string;
      visionArtifactId?: string;
      visualProvider?: string;
      visualModel?: string;
      omniSessionId?: string;
      omniProvider?: string;
      omniModel?: string;
    }
  // ── canonical 事件名（ConversationEventTypes；TR-01 硬切后唯一消费名）──
  | { type: 'message.content.appended'; delta: string }
  | { type: 'message.thinking_summary.appended'; delta: string }
  | { type: 'message.completed'; reply?: string; [key: string]: unknown }
  | { type: 'message.failed'; message?: string; errorMessage?: string; errorCode?: string; [key: string]: unknown }
  | { type: 'voice_capture_status'; messageId?: string; sessionId?: string; voiceSessionId?: string; status: string; text?: string; transcript?: string; error?: string; [key: string]: unknown }
  | { type: 'voice_playback_status'; messageId?: string; sessionId?: string; voiceSessionId?: string; status: string; audioBase64?: string; sampleRate?: number; error?: string; [key: string]: unknown }
  | { type: 'camera_capture_status'; sessionId?: string; status: string; artifactId?: string; error?: string; [key: string]: unknown }
  | { type: 'visual_reasoning_status'; sessionId?: string; status: string; artifactId?: string; error?: string; [key: string]: unknown }
  | { type: 'tool.call.requested'; name: string; arguments: string; toolCallId: string; parentToolCallId?: string; presentation?: ToolPresentationDto }
  | { type: 'tool.call.completed'; name: string; exitCode: number; output: string; error?: string; toolCallId: string; parentToolCallId?: string; durationMs?: number; presentation?: ToolPresentationDto }
  | { type: 'tool.call.failed'; name: string; exitCode?: number; output?: string; error?: string; toolCallId: string; parentToolCallId?: string; durationMs?: number; presentation?: ToolPresentationDto }
  | { type: 'step'; status?: string; message?: string; [key: string]: unknown }
  | { type: 'usage.recorded'; usage: TokenUsageDto; [key: string]: unknown }
  | { type: 'context.health'; state?: ContextHealthState; usedTokens?: number; effectiveWindowTokens?: number; usageRatio?: number; [key: string]: unknown }
  | { type: 'context.compaction.started'; compactionId?: string; sessionId?: string; mode?: ContextCompactionMode; level?: ContextCompactionLevel; reason?: string; [key: string]: unknown }
  | { type: 'context.compaction.completed'; compactionId?: string; sessionId?: string; sourceSessionId?: string; newSessionId?: string; newSessionTitle?: string; compaction?: ContextCompactionResult; [key: string]: unknown }
  | { type: 'context.compaction.failed'; compactionId?: string; sessionId?: string; error?: string; errorType?: string; [key: string]: unknown }
  | { type: 'context.compaction.skipped'; compactionId?: string; sessionId?: string; reason?: string; [key: string]: unknown }
  | { type: 'turn.accepted'; turnId?: string; userMessageId?: string; assistantMessageId?: string; [key: string]: unknown }
  | { type: 'message.created'; role?: string; notification?: boolean; content?: string; messageId?: string }
  | { type: 'turn.started'; [key: string]: unknown }
  | { type: 'turn.waiting_for_tool'; [key: string]: unknown }
  | { type: 'turn.completed'; reply?: string; usage?: TokenUsageDto; traceId?: string; sessionId?: string; [key: string]: unknown }
  | { type: 'turn.failed'; message?: string; errorMessage?: string; errorCode?: string; [key: string]: unknown }
  | { type: 'turn.cancelled'; message?: string }
  | { type: 'subconscious_step'; status: 'loading' | 'thinking' | 'done'; message: string; [key: string]: unknown }
  // T-102: 子代理事件（ADR-016）
  | { type: 'subagent.spawned'; sub_agent_id: string; template?: string; model?: string; task?: string; [key: string]: unknown }
  | { type: 'subagent.delta'; sub_agent_id?: string; delta?: string; data?: string; [key: string]: unknown }
  | { type: 'subagent.thinking'; sub_agent_id?: string; delta?: string; [key: string]: unknown }
  | { type: 'subagent.tool_call'; sub_agent_id?: string; name?: string; arguments?: string; [key: string]: unknown }
  | { type: 'subagent.tool_result'; sub_agent_id?: string; name?: string; exitCode?: number; output?: string; error?: string; [key: string]: unknown }
    | { type: 'subagent.completed'; sub_agent_id: string; success?: boolean; reply?: string; error?: string; result_summary?: string; [key: string]: unknown }
  // P0#1: 工具审批事件（后端原始类型原样透传）
  | { type: 'approval.requested'; approvalId?: string; toolName?: string; tool_name?: string; riskLevel?: string; description?: string; arguments?: Record<string, unknown>; requestedAt?: string; expiresAt?: string; [key: string]: unknown }
  | { type: 'approval.resolved'; approvalId?: string; status?: string; decision?: 'allow_once' | 'always_allow' | 'deny'; reason?: string; [key: string]: unknown }
  // P1#5: Plan 模式事件（EditablePlanCard）。payload 经 projectConversationEventEnvelope 展开
  | { type: 'plan.proposal'; planId?: string; summary?: string; steps?: Array<{ id?: string; title?: string; description?: string; [key: string]: unknown }>; requestedAt?: string; [key: string]: unknown }
  | { type: 'plan.finalized'; planId?: string; decision?: 'approve_and_build' | 'manual' | 'keep_planning'; steps?: Array<{ id?: string; title?: string; description?: string; [key: string]: unknown }>; decidedBy?: string; decidedAt?: string; [key: string]: unknown }
    // T-102: 会话关闭事件（ADR-016）
  | { type: 'session.closed'; sessionId: string }
  );
