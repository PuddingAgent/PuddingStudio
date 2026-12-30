import { request } from '@umijs/max';
import { subscribeSessionEvents } from './events';

// ─── Chat types ───────────────────────────────────────────────

export interface AdminChatSteeringRequest {
  messageText: string;
  agentId?: string;
  sourceQueueItemId?: string;
  priority?: number;
}

export interface AdminChatSteeringResponse {
  steeringId: string;
}

export interface MessageAddressDto {
  kind: string;
  id: string;
  workspaceId?: string;
  displayName?: string;
}

export interface WorkspaceMessageSendRequest {
  content: string;
  roomId?: string;
  conversationId?: string;
  replyToMessageId?: string;
  targetAgentIds?: string[];
  audience?: 'direct' | 'room' | 'broadcast' | string;
  visibility?: 'public' | 'private' | 'system' | string;
  intent?: string;
  priority?: number;
  metadata?: Record<string, string>;
}

export interface MessageSendResult {
  messageId: string;
  roomId?: string;
  deliveryIds: string[];
}

export interface AgentMessageQueueItem {
  deliveryId: string;
  queueKind: 'message_delivery' | 'chat_turn' | string;
  messageId: string;
  workspaceId: string;
  roomId?: string;
  from: MessageAddressDto;
  target: MessageAddressDto;
  content: string;
  audience?: string;
  visibility?: string;
  messageType?: string;
  contentType?: string;
  status: 'queued' | 'delivering' | 'retrying' | 'delivered' | 'dead_letter' | 'failed' | 'cancelled' | 'expired' | string;
  priority: number;
  attemptCount: number;
  createdAt: number;
  availableAt?: number;
  leaseUntil?: number;
  readAt?: number;
  ackAt?: number;
  claimedByExecutionId?: string;
  lastError?: string;
  // ── Phase 2 投影字段（后端 commit 22f5b0bb，契约已锁定）──
  substate?: 'fresh' | 'waiting' | 'retrying' | 'delivered' | 'dead_letter' | 'failed' | 'cancelled' | 'expired' | string;
  deferCount?: number;
  executionState?: string; // 结构化 executionState（Busy/Failed/…），从 lastErrorState 列派生
  position?: number; // 队列序（0-based，priority desc + createdAt asc）
}

export interface AgentMessageQueueSnapshot {
  workspaceId: string;
  agentId: string;
  roomId?: string;
  items: AgentMessageQueueItem[];
}

export interface TurnStep {
  round: number;
  /** CONTINUE / DONE / WAIT / FAILED / CANCELLED */
  status: string;
  messageSummary?: string;
  toolName?: string;
  toolArgs?: string;
  toolSuccess?: boolean;
  toolError?: string;
  durationMs?: number;
}

export interface ConversationRecipientRequest {
  type: 'agent';
  agentIds: string[];
}

export type ConversationContentPart =
  | { type: 'text'; text: string }
  | { type: 'image'; artifactId: string; detail?: 'original' | 'low' | 'high' | 'auto' };

/** ADR-077：服务端 authoritative 内容部件安全摘要（回放用，不含字节/路径）。 */
export interface ConversationContentPartView {
  type: string;
  artifactId?: string | null;
  detail?: string | null;
}

export interface SubmitConversationTurnRequest {
  clientRequestId: string;
  clientMessageId: string;
  recipients: ConversationRecipientRequest;
  content: ConversationContentPart[];
  metadata?: Record<string, string>;
}

export interface ConversationAcceptanceResult {
  conversationId: string;
  messageId: string;
  turnIds: string[];
  commandIds: string[];
  acceptedSequence: number;
}

export interface VisionArtifactUploadResponse {
  artifactId: string;
  mimeType: string;
  width?: number;
  height?: number;
  capturedAt: number;
}

// ─── Chat API ─────────────────────────────────────────────────

export async function sendWorkspaceMessage(
  workspaceId: string,
  req: WorkspaceMessageSendRequest,
): Promise<MessageSendResult> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/messages`, {
    method: 'POST',
    data: req,
  });
}

export async function getAgentMessageQueue(
  workspaceId: string,
  agentId: string,
  params?: {
    roomId?: string;
    limit?: number;
    includeTerminal?: boolean;
    includeSystem?: boolean;
  },
): Promise<AgentMessageQueueSnapshot> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/message-queue`,
    {
      method: 'GET',
      params,
    },
  );
}

/** Canonical Conversation command endpoint. HTTP 202 means accepted, never completed. */
export async function submitConversationTurn(
  workspaceId: string,
  conversationId: string,
  req: SubmitConversationTurnRequest,
  signal?: AbortSignal,
): Promise<ConversationAcceptanceResult> {
  return request(
    `/api/v1/conversations/${encodeURIComponent(conversationId)}/turns`,
    {
      method: 'POST',
      data: req,
      headers: { 'X-Workspace-Id': workspaceId },
      signal,
    },
  );
}

export interface ExecuteSystemCommandRequest {
  agentId: string;
  clientRequestId: string;
  clientMessageId: string;
  responseMessageId: string;
  commandText: string;
}

export interface SystemCommandResult {
  conversationId: string;
  clientMessageId: string;
  responseMessageId: string;
  command: string;
  message: string;
  runtimeMode: string;
}

/** Executes a system-owned command without creating an Agent turn. */
export async function executeConversationSystemCommand(
  workspaceId: string,
  conversationId: string,
  req: ExecuteSystemCommandRequest,
): Promise<SystemCommandResult> {
  return request(
    `/api/v1/conversations/${encodeURIComponent(conversationId)}/system-commands`,
    {
      method: 'POST',
      data: req,
      headers: { 'X-Workspace-Id': workspaceId },
    },
  );
}

export async function awaitConversationTurn(
  conversationId: string,
  turnId: string,
  afterSequence: number,
  timeoutMs = 120_000,
): Promise<{ reply: string }> {
  const controller = new AbortController();
  let accumulatedReply = '';

  return new Promise((resolve, reject) => {
    const finish = (action: () => void) => {
      window.clearTimeout(timeout);
      controller.abort();
      action();
    };
    const timeout = window.setTimeout(
      () => finish(() => reject(new Error('等待智能体回复超时'))),
      timeoutMs,
    );

    subscribeSessionEvents(
      conversationId,
      (event) => {
        const eventTurnId = 'turnId' in event ? event.turnId : undefined;
        if (eventTurnId && eventTurnId !== turnId) return;

                if (event.type === 'message.content.appended') {
          accumulatedReply += event.delta;
          return;
        }
        if (event.type === 'turn.completed') {
          finish(() => resolve({
            reply: event.reply?.trim() || accumulatedReply.trim(),
          }));
          return;
        }
        if (event.type === 'turn.failed') {
          finish(() => reject(new Error(event.message || '智能体执行失败')));
          return;
        }
        if (event.type === 'turn.cancelled') {
          finish(() => reject(new Error(event.message || '智能体执行已取消')));
        }
      },
      controller.signal,
      {
        afterSequence,
        onError: (error) => finish(() => reject(error)),
      },
    );
  });
}

export interface CancelConversationTurnResult {
  conversationId: string;
  turnId: string;
  status: string;
}

/**
 * ADR-059：请求协作式取消正在运行的 canonical Turn。
 * 服务端在下一个执行边界消费 CancelRequested 控制命令；返回 200 仅代表
 * “取消已受理”，实际中断由 turn.cancelled 事件投影确认。Turn 不存在或
 * 已结束时返回 400，由调用方按竞态处理。
 */
export async function cancelConversationTurn(
  workspaceId: string,
  conversationId: string,
  turnId: string,
): Promise<CancelConversationTurnResult> {
  return request(
    `/api/v1/conversations/${encodeURIComponent(conversationId)}/turns/${encodeURIComponent(turnId)}/cancel`,
    {
      method: 'POST',
      headers: { 'X-Workspace-Id': workspaceId },
    },
  );
}

export async function createChatSteeringMessage(
  workspaceId: string,
  conversationId: string,
  turnId: string,
  req: AdminChatSteeringRequest,
): Promise<AdminChatSteeringResponse> {
  return request(
    `/api/v1/conversations/${encodeURIComponent(conversationId)}/turns/${encodeURIComponent(turnId)}/steering`,
    {
      method: 'POST',
      data: {
        text: req.messageText,
        priority: req.priority,
        agentId: req.agentId,
        sourceQueueItemId: req.sourceQueueItemId,
      },
      headers: { 'X-Workspace-Id': workspaceId },
    },
  );
}

export async function uploadVisionArtifact(
  workspaceId: string,
  file: Blob,
  metadata?: { width?: number; height?: number; capturedAt?: number },
  signal?: AbortSignal,
): Promise<VisionArtifactUploadResponse> {
  const form = new FormData();
  form.append('file', file, 'camera-frame.jpg');
  if (metadata?.width != null) form.append('width', String(metadata.width));
  if (metadata?.height != null) form.append('height', String(metadata.height));
  if (metadata?.capturedAt != null) form.append('capturedAt', String(metadata.capturedAt));

  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/vision-artifacts`, {
    method: 'POST',
    data: form,
    signal,
  });
}
