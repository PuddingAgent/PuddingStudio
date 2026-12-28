import { approvalOptions } from './types';
import {
  cancelConversationTurn, createChatSteeringMessage, decideSessionApproval, decideSessionPlan,
  submitConversationTurn, uploadVisionArtifact, type ConversationContentPart,
} from '@/services/platform/api';
import type { ChatTurn } from '../types';
import type { ChatSessionClient, SessionFrame } from '../surface/useChatSessionRuntime';
import { mergeProjectedMessageIntoTurns } from '../components/MessageList';
import { createId, createTurnStartedRow } from '../utils/chatStateUtils';
import { chronologicalHistory, mapSnapshotHistoryItem } from './conversationSnapshotAdapter';
import type { ConversationHistoryPage, ConversationOpenSnapshot } from './conversationOpenTypes';
import { ensureScopedSession, getConversationHistory } from './conversationOpenApi';
import { subscribeScopedFrames } from './surfaceTransport';

export type OwnerTurn = ChatTurn & {
  ownerPhase?: 'queued' | 'generating' | 'tool' | 'cancelling' | 'recovering';
  pendingTools?: number;
};

function page(history: ConversationHistoryPage, snapshot?: ConversationOpenSnapshot, stopped = false) {
  const turns: OwnerTurn[] = [];
  const summaries = new Map(snapshot?.visibleTurns.map(t => [t.turnId, t]));
  const active = snapshot?.activeTurn;
  if (active && !summaries.get(active.turnId)?.terminalState) summaries.set(active.turnId, active);
  for (const item of chronologicalHistory(history.items)) {
    const message = mapSnapshotHistoryItem(item, summaries.get(item.turnId ?? ''));
    if (message.role === 'system') continue;
    // History-only pages have no run summary. Group the two halves by turn.
    message.runId ??= item.turnId ?? null;
    mergeProjectedMessageIntoTurns(turns, message, '任务负责人');
  }
  if (active?.terminalState === 0 && summaries.get(active.turnId)?.terminalState === 0) {
    const turn: OwnerTurn = turns.find(t => t.turnId === active.turnId) ??
      createTurnStartedRow({ turnId: active.turnId, sourceName: '任务负责人' });
    if (!turns.includes(turn)) turns.push(turn);
    const process = active.process;
    turn.pendingTools = Math.max(0, (process.toolCallRequestedCount ?? 0)
      - (process.toolCallCompletedCount ?? 0) - (process.toolCallFailedCount ?? 0));
    turn.ownerPhase = stopped ? undefined : turn.pendingTools ? 'tool'
      : active.rootRunId || active.activePreview ? 'generating' : 'queued';
    turn.assistant = { ...turn.assistant, isStreaming: !stopped, isPlaceholder: false,
      status: stopped ? 'cancelled' : 'streaming',
      executionError: stopped ? '本轮执行已停止，已保留中断前的内容。' : undefined,
      answerMarkdown: active.activePreview || turn.assistant.answerMarkdown };
  }
  const { hasMore, nextBeforeCreatedAt, nextBeforeMessageId } = history;
  const older = hasMore && nextBeforeCreatedAt != null && nextBeforeMessageId
    ? { beforeCreatedAt: nextBeforeCreatedAt, beforeMessageId: nextBeforeMessageId } : undefined;
  return { turns, older };
}

export function projectTaskFrame(turns: OwnerTurn[], frame: SessionFrame): OwnerTurn[] {
  const { type, turnId, delta } = frame;
  if (typeof turnId !== 'string' || !turnId) return turns;
  const index = turns.findIndex(t => t.turnId === turnId);
  const timestamp = Date.parse(String(frame.occurredAt)) || Date.now();
  const turn: OwnerTurn = turns[index] ?? createTurnStartedRow({ turnId, occurredAtMs: timestamp, sourceName: '任务负责人' });
  const assistant = { ...turn.assistant, isPlaceholder: false };
  let { ownerPhase, pendingTools = 0 } = turn;
  switch (type) {
    case 'turn.accepted':
    case 'turn.started':
      ownerPhase = type === 'turn.accepted' ? 'queued' : 'generating';
      pendingTools = 0;
      assistant.status = 'thinking';
      assistant.isStreaming = true;
      break;
    case 'turn.waiting_for_tool':
      ownerPhase = 'tool';
      break;
    case 'turn.cancel.requested':
      ownerPhase = 'cancelling';
      break;
    case 'run.lease_lost':
      ownerPhase = 'recovering';
      break;
    case 'message.content.appended':
      if (typeof delta !== 'string') return turns;
      ownerPhase = pendingTools ? 'tool' : 'generating';
      assistant.answerMarkdown += delta;
      assistant.status = 'streaming';
      assistant.isStreaming = true;
      break;
    case 'message.thinking_summary.appended':
    case 'tool.call.requested':
    case 'tool.call.completed':
    case 'tool.call.failed': {
      const thinking = type === 'message.thinking_summary.appended';
      if (!thinking) pendingTools = Math.max(0, pendingTools + (type === 'tool.call.requested' ? 1 : -1));
      ownerPhase = pendingTools ? 'tool' : 'generating';
      assistant.status = pendingTools ? 'executing' : 'thinking';
      assistant.timelineItems = [...assistant.timelineItems, {
        id: String(frame.eventId ?? frame.sequenceNum), timestamp, collapsed: true,
        type: thinking ? 'thinking' : type === 'tool.call.requested' ? 'tool_call' : 'tool_result',
        text: typeof delta === 'string' ? delta : undefined,
        name: typeof frame.name === 'string' ? frame.name : undefined,
        toolCallId: typeof frame.toolCallId === 'string' ? frame.toolCallId : undefined,
        arguments: typeof frame.arguments === 'string' ? frame.arguments : undefined,
        output: typeof frame.output === 'string' ? frame.output : undefined,
        exitCode: typeof frame.exitCode === 'number' ? frame.exitCode : undefined,
        message: typeof frame.error === 'string' ? frame.error : undefined,
      }];
      break;
    }
    case 'approval.requested':
      if (typeof frame.approvalId !== 'string') return turns;
      assistant.approvalCard = {
        approvalId: frame.approvalId, status: 'pending', requestedAt: new Date(timestamp).toISOString(),
        toolName: String(frame.toolName ?? ''), description: String(frame.description ?? ''),
        ...approvalOptions(frame),
        riskLevel: frame.riskLevel === 'low' || frame.riskLevel === 'medium' || frame.riskLevel === 'high'
          ? frame.riskLevel : 'critical',
        arguments: frame.arguments && typeof frame.arguments === 'object'
          ? frame.arguments as Record<string, unknown> : undefined,
      };
      break;
    case 'approval.resolved':
      if (assistant.approvalCard?.approvalId !== frame.approvalId) return turns;
      assistant.approvalCard = undefined;
      break;
    case 'plan.proposal':
      if (typeof frame.planId !== 'string' || !Array.isArray(frame.steps)) return turns;
      assistant.planCard = { planId: frame.planId, status: 'pending', requestedAt: new Date(timestamp).toISOString(),
        summary: String(frame.summary ?? ''), steps: frame.steps.map((step, i) => ({
          id: String(step?.id ?? i), title: String(step?.title ?? ''), description: String(step?.description ?? ''),
        })) };
      break;
    case 'plan.finalized':
      if (assistant.planCard?.planId !== frame.planId) return turns;
      assistant.planCard = undefined;
      break;
    case 'turn.completed':
    case 'turn.failed':
    case 'turn.cancelled':
      ownerPhase = undefined;
      pendingTools = 0;
      assistant.isStreaming = false;
      assistant.status = type === 'turn.completed' ? 'success' : type === 'turn.failed' ? 'error' : 'cancelled';
      if (typeof frame.reply === 'string' && frame.reply) assistant.answerMarkdown = frame.reply;
      if (type === 'turn.failed') assistant.executionError = '本次处理失败，请检查任务进度后重试。';
      assistant.approvalCard = undefined;
      assistant.planCard = undefined;
      break;
    default:
      return turns;
  }
  const next = turns.slice();
  if (ownerPhase && turn.ownerPhase === 'cancelling') ownerPhase = 'cancelling';
  next[index < 0 ? turns.length : index] = { ...turn, assistant, ownerPhase, pendingTools };
  return next;
}

export function taskChatClient(
  workspaceId: string, taskId: string, agentId: string,
  accepted: (turn: OwnerTurn) => void,
  stopped: (turnId: string) => boolean = () => false,
): ChatSessionClient<OwnerTurn> {
  return {
    async ensureScoped(target, signal) {
      if (target.scope !== 'task' || target.taskId !== taskId || target.workspaceId !== workspaceId ||
          target.agentId !== agentId) throw new Error('Invalid task target');
      const result = await ensureScopedSession(target, signal);
      const { snapshot } = result;
      const interrupted = !!snapshot.activeTurn && stopped(snapshot.activeTurn.turnId);
      return { ...result, snapshot: { ...snapshot, ...page(snapshot.history, snapshot, interrupted) } };
    },
    subscribe: subscribeScopedFrames,
    project: projectTaskFrame,
    async history(id, before, signal) {
      return page(await getConversationHistory(id, { ...before, signal }));
    },
    async command(id, action, signal) {
      try {
        switch (action.kind) {
          case 'approval': await decideSessionApproval(id, action.request); return;
          case 'plan': await decideSessionPlan(id, action.request); return;
          case 'cancel': await cancelConversationTurn(workspaceId, id, action.turnId); return;
          case 'steer': await createChatSteeringMessage(workspaceId, id, action.turnId,
            { messageText: action.text, agentId }); return;
          case 'send': {
            const { text, images } = action.draft;
            const content: ConversationContentPart[] = text ? [{ type: 'text', text }] : [];
            for (const file of images) {
              const { artifactId } = await uploadVisionArtifact(workspaceId, file, undefined, signal);
              content.push({ type: 'image', artifactId });
            }
            const receipt = await submitConversationTurn(workspaceId, id, {
              clientRequestId: createId(), clientMessageId: createId(),
              recipients: { type: 'agent', agentIds: [agentId] }, content,
            }, signal);
            if (receipt.conversationId !== id || !receipt.turnIds[0]) throw new Error('Invalid turn receipt');
            if (signal.aborted) return;
            const row = createTurnStartedRow({ turnId: receipt.turnIds[0], sourceId: agentId, sourceName: '任务负责人' });
            row.userMessage = { ...row.userMessage, id: receipt.messageId, text, contentParts: content };
            accepted({ ...row, ownerPhase: 'queued' });
          }
        }
      } catch (error) {
        const { response } = error as { response?: { status: number; data?: { code?: string } } };
        if (response) throw { httpStatus: response.status, code: response.data?.code, response };
        throw error;
      }
    },
  };
}
