// ── 聊天页共享类型 ─────────────────────────────────────────────
import type {
  TokenUsageDto,
  ToolPresentationDto,
} from '@/services/platform/api';
import type {
  ApprovalCardData,
  ConversationProcessSummary,
  PlanCardData,
} from './client/types';
import { formatGoalContinuationMessage } from './utils/goalContinuationMessage';

export type MessageStatus = 'sending' | 'success' | 'error';
export type AssistantStatus =
  | 'thinking'
  | 'executing'
  | 'streaming'
  | 'success'
  | 'error'
  | 'cancelled';
export type ChatMessageStatus =
  | 'sending'
  | 'thinking'
  | 'streaming'
  | 'success'
  | 'error'
  | 'cancelled';

/** 被折叠的未改动压缩检查记录（收进详情，不单独成卡）。 */
export interface CompactionSkippedRecord {
  id: string;
  reason?: string;
  startedAt?: number;
  endedAt?: number;
}

/** 统一时间线条目：思考 / 工具调用 / 工具结果 / 潜意识步骤 / 子代理 */
export interface CompactionPresentation {
  id: string;
  /** The same completion event is replayed on the successor. Snapshots belong to the source. */
  sourceSessionId?: string;
  state: 'checking' | 'running' | 'completed' | 'failed' | 'unknown' | 'skipped';
  startedAt?: number;
  verifiedAt?: number;
  endedAt?: number;
  stage?: 'preparing' | 'prepared' | 'waiting' | 'applying';
  background?: boolean;
  manual?: boolean;
  completedParts?: number;
  totalParts?: number;
  merging?: boolean;
  beforeTokens?: number;
  afterTokens?: number;
  durableCheckpoint?: boolean;
  summaryMarkdown?: string;
  summaryTokens?: number;
  summaryBudgetTokens?: number;
  summaryBytes?: number;
  summaryBudgetTextBytes?: number;
  effectiveInputLimit?: number;
  previousFailures?: CompactionSkippedRecord[];
  /** 仅在聊天视口里合并显示，保留各请求自己的时间和文案。 */
  relatedRequests?: {
    id: string;
    state: 'checking' | 'running' | 'unknown';
    timestamp: number;
    message?: string;
  }[];
  /** 折叠归并到本卡「详情」中的未改动检查记录（按 compaction id 去重，最新在前）。 */
  skippedRecords?: CompactionSkippedRecord[];
}

export interface TimelineItem {
  compaction?: CompactionPresentation;
  id: string;
  /** canonical 事件 ID（服务端事实；重放幂等与深链用）。 */
  eventId?: string;
  /** CU-03：gap replay 中 tool result 先于 started 到达时创建的占位调用；
   *  started 到达后补全并清除该标记（不生成本地事件事实）。 */
  placeholder?: boolean;
  /** 工具调用身份（后端 toolCallId；tool_call/tool_result 精确配对用） */
  toolCallId?: string;
  /** 父调用 ID；仅在明确存在时构成调用树（TR-01 冻结字段）。 */
  parentToolCallId?: string;
  /** 工具调用耗时（服务端事实）。 */
  durationMs?: number;
  /** Tool-owned presentation intent；缺失时由 renderer registry 回落 generic。 */
  presentation?: ToolPresentationDto;
  type:
    | 'thinking'
    | 'tool_call'
    | 'tool_result'
    | 'subconscious_step'
    | 'subagent_spawned'
    | 'subagent_progress'
    | 'subagent_completed';
  text?: string;
  status?: string;
  name?: string;
  arguments?: string;
  output?: string;
  exitCode?: number;
  message?: string;
  timestamp: number;
  collapsed: boolean;
}

export interface ChatTurn {
  turnId: string;
  /** 消息来源（agent / system command / websocket / webhook / email / mqtt） */
  source?: ChatSource;
  userMessage: {
    id: string;
    text: string;
    timestamp: number;
    status: MessageStatus;
    metadata?: Record<string, string>;
    /** ChatMessages.Id — 用于引用回复的结构化消息ID */
    dbMessageId?: number;
    /** ADR-077：typed 内容部件（图片回放/乐观渲染的 authoritative 来源）。 */
    contentParts?: { type: string; artifactId?: string | null; detail?: string | null }[];
    expandMessageId?: string;
  };
  assistant: {
    id: string;
    status: AssistantStatus;
    /** 用户消息已物化，但还没有助手消息或 Turn 终态；success 仅用于隐藏空占位。 */
    isPlaceholder?: boolean;
    /** 统一时间线：按 Agent 实际执行顺序排列 */
    timelineItems: TimelineItem[];
    /** 历史过程的轻量统计；完整事件仅在用户展开时加载。 */
    processSummary?: ConversationProcessSummary;
    /** 用于按需加载历史过程事件的持久化消息 ID。 */
    processMessageId?: string;
    answerMarkdown: string;
    expandMessageId?: string;
    executionError?: string;
    errorDiagnostic?: Record<string, unknown>;
    isStreaming: boolean;
    usage?: TokenUsageDto;
    providerTtftMs?: number;
    renderMode: 'legacy' | 'structured' | 'inbound' | 'heartbeat';
    quotedMessage?: ChatQuotedMessage;
    /** Agent 主动 TTS 标记：{ enabled: true, tts_text?: string } */
    voice?: { enabled?: boolean; tts_text?: string };
    /** 工具审批卡片（P0#1）。由 approval.requested / approval.resolved 事件投影。 */
    approvalCard?: ApprovalCardData;
    /** 计划卡片（P1#5 Plan 模式）。由 plan.proposal / plan.finalized 事件投影。 */
    planCard?: PlanCardData;
  };
}

export interface ChatQuotedMessage {
  sourceId: string;
  sourceName: string;
  sourceKind: 'user' | 'agent' | 'system';
  messageType?: string;
  peerStatus?: string;
  content: string;
  createdAt: number;
}

// ── Message viewport row ViewModel ───────────────────────────

/**
 * ADR: Chat Message Interaction Redesign
 * IM-style 消息块，由 buildMessageBlocks 从 ChatTurn[] 转换而来。
 * 每个块对应一条独立的消息气泡。
 */
export interface ChatMessageBlock {
  expandMessageId?: string;
  executionError?: string;
  errorDiagnostic?: Record<string, unknown>;
  id: string;
  turnId: string;
  role: 'user' | 'agent' | 'system' | 'heartbeat';
  content: string;
  status: ChatMessageStatus;
  createdAt: number;
  metadata?: Record<string, string>;
  modality?: 'text' | 'voice' | 'camera' | 'image';
  /** 视觉制品 ID（image/camera modality），用于从后端加载图片 */
  visionArtifactId?: string;
  /** 同一条消息的全部视觉制品 ID。 */
  visionArtifactIds?: string[];

  /** 用户信息（仅 role='user' 时有效） */
  userName?: string;
  userAvatarUrl?: string;
  /**
   * 用户消息携带的技能（前端在发送时当作文本附加到消息末尾，展示层剥离后渲染为徽标）。
   * 见 splitSkillHint —— 正文保持干净，技能以胶囊呈现。
   */
  skillBadges?: string[];

  /** Agent 信息（仅 role='agent' 时有效） */
  agentId?: string;
  sourceType?: ChatSource['sourceType'];
  agentName?: string;
  agentAvatarUrl?: string;
  agentAvatarColor?: string;
  agentAvatarEmoji?: string;

  /** 执行过程（默认折叠） */
  processItems?: TimelineItem[];
  processSummary?: ConversationProcessSummary;
  processMessageId?: string;
  /** Token 用量 */
  usage?: TokenUsageDto;
  providerTtftMs?: number;
  /** 是否与上一条消息同 Agent（视觉分组） */
  groupedWithPrevious?: boolean;
  /** Agent 回复引用的入站消息，例如另一个 Agent 发来的任务/问题。 */
  quotedMessage?: ChatQuotedMessage;

  /** 流式渲染标记 */
  isStreaming?: boolean;
  /** 工具审批卡片（P0#1）。非空时在消息下方渲染 <ApprovalCard>。 */
  approvalCard?: ApprovalCardData;
  /** 计划卡片（P1#5 Plan 模式）。非空时在消息下方渲染 <EditablePlanCard>。 */
  planCard?: PlanCardData;
}

function isAssistantInProgress(status: AssistantStatus): boolean {
  return (
    status === 'thinking' || status === 'executing' || status === 'streaming'
  );
}

/**
 * 从 ChatTurn[] 转换为 IM-style ChatMessageBlock[]
 * 拆分规则：
 * 1. 每次用户输入至少生成一个 AgentMessage
 * 2. 同一个 Agent 连续消息可分组
 * 3. 不同 Agent 必须分开显示
 * 4. 工具过程不作为消息气泡
 */
/**
 * ADR-077：优先从 typed contentParts 取图片；camera/旧数据回退 metadata。
 */
export function extractVisionArtifactIds(
  turn: Pick<ChatTurn, 'userMessage'>,
): string[] {
  const parts = turn.userMessage.contentParts ?? [];
  const fromParts = parts
    .filter((p) => p.type === 'image' && p.artifactId)
    .map((p) => p.artifactId as string);
  if (fromParts.length > 0) return fromParts;
  const raw =
    turn.userMessage.metadata?.visionArtifactIds ??
    turn.userMessage.metadata?.visionArtifactId ??
    '';
  return raw
    .split(',')
    .map((id) => id.trim())
    .filter(Boolean);
}

/**
 * 拆出“本轮请使用技能”提示。
 *
 * 技能不是协议参数：发送时由 useChatState 的 outgoingDecoration 当作文本附加到消息
 * 末尾（形如 `（本轮请使用技能：id1、id2）`），以便 Agent 读取；展示层再把这段提示
 * 剥离开渲染为徽标，避免系统提示混进用户正文。
 * ⚠️ 正则必须与 useChatState 的 apply 保持格式一致；旧消息里的 `id（展示名）`
 *    形式也在这里被归一为 id。
 */
export function splitSkillHint(text: string): {
  text: string;
  skillIds: string[];
} {
  // 用行内贪婪匹配（.+）取到本行**最后**一个 ）：旧格式 `id（展示名）` 里嵌套了
  // 全角括号，若用 [^）]* 会在展示名的 ） 处提前截断，导致 skillId 残留展示名。
  const match = text.match(/(?:^|\n)（本轮请使用技能：(.+)）[ \t]*$/);
  if (!match) return { text, skillIds: [] };
  const skillIds = match[1]
    .split('、')
    .map((item) => item.trim().replace(/（[^）]*）$/, '').trim())
    .filter(Boolean);
  return {
    text: text.slice(0, match.index).trimEnd(),
    skillIds,
  };
}

export function buildMessageBlocks(
  turns: ChatTurn[],
  agentName?: string,
  currentUser?: { name?: string; avatar?: string },
): ChatMessageBlock[] {
  const blocks: ChatMessageBlock[] = [];

  for (let i = 0; i < turns.length; i++) {
    const turn = turns[i];

    // ── 用户消息 ──
    if (turn.userMessage.text.trim() || extractVisionArtifactIds(turn).length > 0) {
      const projected = formatGoalContinuationMessage(
        turn.userMessage.text,
        turn.userMessage.metadata,
      );
      // 技能提示从正文剥离，改由气泡以徽标呈现。
      const { text: userContent, skillIds } = splitSkillHint(projected);
      blocks.push({
        id: `${turn.userMessage.id}:user`,
        turnId: turn.turnId,
        role: 'user',
        content: userContent,
        expandMessageId: turn.userMessage.expandMessageId,
        skillBadges: skillIds.length > 0 ? skillIds : undefined,
        status: turn.userMessage.status === 'sending' ? 'sending' : 'success',
        createdAt: turn.userMessage.timestamp,
        metadata: turn.userMessage.metadata,
        modality:
          turn.userMessage.metadata?.inputMode === 'voice'
            ? 'voice'
            : turn.userMessage.metadata?.inputMode === 'camera'
              ? 'camera'
              : turn.userMessage.metadata?.inputMode === 'image' || extractVisionArtifactIds(turn).length > 0
                ? 'image'
                : 'text',
        visionArtifactId: extractVisionArtifactIds(turn)[0],
        visionArtifactIds: extractVisionArtifactIds(turn),
        userName: turn.userMessage.metadata?.gateway_channel_type === 'slack'
          ? `Slack${turn.userMessage.metadata.slack_sender_is_bot === 'true' ? ' bot' : ''} · ${turn.userMessage.metadata.slack_user_id || turn.userMessage.metadata.gateway_external_user_id || '成员'}`
          : currentUser?.name || '我',
        userAvatarUrl: turn.userMessage.metadata?.gateway_channel_type === 'slack' ? undefined : currentUser?.avatar,
      });
    }

    // ── 心跳消息（系统主动检视）──
    if (turn.assistant.renderMode === 'heartbeat') {
      blocks.push({
        id: `${turn.assistant.id}:heartbeat`,
        turnId: turn.turnId,
        role: 'heartbeat',
        expandMessageId: turn.assistant.expandMessageId,
        content: turn.assistant.answerMarkdown,
        status: toChatMessageStatus(turn.assistant.status),
        executionError: turn.assistant.executionError,
        errorDiagnostic: turn.assistant.errorDiagnostic,
        createdAt: turn.userMessage.timestamp,
      });
      continue;
    }

    // ── Agent 消息 ──
    // The incoming message and our answer may arrive on the same turn. Only
    // the answer owns the run, tools, metrics, and the local agent's avatar.
    const quote = turn.assistant.quotedMessage;
    const peer = quote?.sourceKind === 'agent' ? quote : undefined;
    if (peer) {
      const receipt = turn.userMessage.id.startsWith('fabric-receipt:') ||
        turn.turnId.startsWith('fabric-receipt:');
      blocks.push({
        id: `${turn.userMessage.id}:peer`,
        turnId: turn.turnId,
        role: 'agent',
        agentId: peer.sourceId,
        agentName: peer.sourceName,
        createdAt: peer.createdAt,
        status: 'success',
        content: '',
        quotedMessage: receipt ? { ...peer, messageType: 'agent_receipt' } : peer,
        expandMessageId: turn.userMessage.expandMessageId,
      });
    }
    const hasInboundQuoted = Boolean(quote && !peer);
    const hasContent =
      hasInboundQuoted ||
      turn.assistant.timelineItems.some((item) => Boolean(item.compaction)) ||
      Boolean(turn.assistant.answerMarkdown) ||
      turn.assistant.isStreaming ||
      isAssistantInProgress(turn.assistant.status) ||
      turn.assistant.status === 'error' ||
      turn.assistant.status === 'cancelled';

    if (hasContent) {
      const blockAgentName = turn.source?.displayName || agentName || 'Pudding';
      // 子代理高频 progress 不进主消息（托盘坞承载）；spawned/completed 是
      // 父级有界委派事实（DelegationRow 数据源），保留进主消息过程时间线。
      const mainAgentProcessItems = turn.assistant.timelineItems.filter(
        (item) => item.type !== 'subagent_progress',
      );
      const block: ChatMessageBlock = {
        id: `${turn.assistant.id}:assistant:0`,
        turnId: turn.turnId,
        role: 'agent',
        expandMessageId: turn.assistant.expandMessageId,
        executionError: turn.assistant.executionError,
        errorDiagnostic: turn.assistant.errorDiagnostic,
        content: turn.assistant.answerMarkdown,
        status: toChatMessageStatus(turn.assistant.status),
        createdAt: turn.userMessage.timestamp,
        agentId: turn.source?.sourceId,
        sourceType: turn.source?.sourceType,
        agentName: blockAgentName,
        agentAvatarUrl: turn.source?.avatarUrl,
        agentAvatarColor: turn.source?.avatarColor || '#7c3aed',
        agentAvatarEmoji: turn.source?.avatarEmoji || '🤖',
        processItems: mainAgentProcessItems.length
          ? mainAgentProcessItems
          : undefined,
        processSummary: turn.assistant.processSummary,
        processMessageId: turn.assistant.processMessageId,
        usage: turn.assistant.usage,
        providerTtftMs: turn.assistant.providerTtftMs,
        isStreaming:
          turn.assistant.isStreaming || turn.assistant.status === 'streaming',
        quotedMessage: peer ? undefined : quote,
        approvalCard: turn.assistant.approvalCard,
        planCard: turn.assistant.planCard,
      };

      // ADR: Agent 消息分组不得跨用户消息
      // 分组判断必须以 blocks 中最后一条 block（用户消息插入后）为准
      const previousVisibleBlock = blocks[blocks.length - 1];
      if (
        previousVisibleBlock?.role === 'agent' &&
        previousVisibleBlock.quotedMessage?.sourceKind !== 'agent' &&
        previousVisibleBlock.agentName === blockAgentName
      ) {
        block.groupedWithPrevious = true;
      }

      blocks.push(block);
    }
  }

  return blocks;
}

function toChatMessageStatus(s: AssistantStatus): ChatMessageStatus {
  switch (s) {
    case 'thinking':
      return 'thinking';
    case 'executing':
      return 'thinking';
    case 'streaming':
      return 'streaming';
    case 'success':
      return 'success';
    case 'error':
      return 'error';
    case 'cancelled':
      return 'cancelled';
  }
}

export interface SessionListItem {
  sessionId: string;
  title: string;
  timestamp: number;
  unreadCount?: number;
  agentTemplateId?: string;
  agentInstanceId?: string;
  channelId?: string;
  sessionRole?: string;
  principalKind?: string;
  principalId?: string;
}

export interface SessionGroup {
  label: string;
  items: SessionListItem[];
}

export interface SessionItem {
  sessionId: string;
  title: string;
  timestamp: number;
}

/** 消息来源描述（头像 + 名称 + 渠道） */
export interface ChatSource {
  sourceId: string;
  sourceType:
    | 'agent'
    | 'system_command'
    | 'websocket'
    | 'webhook'
    | 'email'
    | 'mqtt';
  displayName: string;
  avatarEmoji: string;
  avatarColor: string;
  avatarUrl?: string;
}

export const assistantStatusLabel: Record<AssistantStatus, string> = {
  thinking: '思考中',
  executing: '执行中',
  streaming: '生成中',
  success: '完成',
  error: '错误',
  cancelled: '已取消',
};

/** 子代理状态卡片 */
export type SubAgentCardStatus =
  | 'spawning'
  | 'running'
  | 'completed'
  | 'budget_exhausted'
  | 'failed'
  | 'cancelled'
  | 'timed_out'
  | 'interrupted';

export interface SubAgentActivityDetail {
  kind: 'model_message' | 'reasoning' | 'tool_input' | 'tool_output';
  label: string;
  content: string;
  truncated?: boolean;
}

/** canonical 子代理事件的有界 UI 投影，包含模型实际返回且已脱敏的推理预览。 */
export interface SubAgentActivity {
  eventId?: string;
  type: string;
  label: string;
  occurredAt: number;
  round?: number;
  toolName?: string;
  durationMs?: number;
  totalTokens?: number;
  error?: string;
  toolCallId?: string;
  details?: SubAgentActivityDetail[];
}

export interface SubAgentCard {
  /** 该子代理对应的 turnId */
  turnId: string;
  runId?: string;
  invocationId?: string;
  batchId?: string;
  subSessionId: string;
  /** 父会话 ID，用于会话切换时隔离子代理卡片 */
  parentSessionId?: string;
  parentTurnId?: string;
  parentRunId?: string;
  parentToolCallId?: string;
  templateId?: string;
  modelId?: string;
  providerId?: string;
  profileId?: string;
    originToolId?: string;
  invocationMode?: string;
  blocksParentTurn?: boolean;
  role?: string;
  /**
   * 人读名（父代理给出或会话状态层生成）。
   * 旧事件（功能上线前写入）没有该字段 ⇒ `undefined`，展示层必须兜底成非空名，
   * 不得把 `spawn_sub_agent` 这类来源工具名当标题。
   */
  displayName?: string | null;
  /** 预设图形键；为空时展示层按名字确定性生成（不用随机色）。 */
  avatarKey?: string | null;
  /** 一句话职责；为空时整行不渲染（不用占位符凑高度）。 */
  responsibility?: string | null;
  taskSummary: string;
  status: SubAgentCardStatus;
  phase?: string;
  currentRound?: number;
  maxRounds?: number;
  timeoutSeconds?: number;
  lastActivityAt?: number;
  promptTokens?: number;
  completionTokens?: number;
  totalTokens?: number;
  llmDurationMs?: number;
  toolDurationMs?: number;
  toolCount?: number;
  failedToolCount?: number;
  activeToolName?: string;
  lastToolName?: string;
  error?: string;
  spawnedAt: number;
  completedAt?: number;
  /** 子代理完成后的输出摘要 */
  output?: string;
  /** 是否成功 */
  success?: boolean;
  /** 最近的运行活动，供运行坞和详情检查器消费。 */
  activities?: SubAgentActivity[];
  /**
   * 运行事实的同步状态。
   * - `live`：由 canonical 事件（bootstrap 快照 / SSE / 缺口重放）折叠而来；
   * - `awaiting`：只有会话状态端点物化的占位，事件尚未送达 ——
   *   此时轮次 / Token / 工具数是**未知**，UI 必须显示 `—` 而不是 0。
   */
  eventSync?: 'live' | 'awaiting';
}

/** 子代理卡片注册表：turnId → SubAgentCard */
export type SubAgentCardMap = Record<string, SubAgentCard>;

/**
 * 主代理消息中的委派摘要。子代理的任务、工具与输出详情只由托盘坞展示，
 * 主消息仅消费这份有界聚合状态。
 */
export interface ParentDelegationActivity {
  activeCount: number;
  label?: string;
  /** 该委派所绑定的父 Turn（同步等待卡片严格按此匹配；缺省不绑）。 */
  turnId?: string;
  startedAt: number;
  updatedAt: number;
}
