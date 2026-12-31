import dayjs from 'dayjs';
import type { AgentConversationView } from '../client/types';
import type { ChatTurn } from '../types';
import { buildMessageBlocks } from '../types';
import { COMPACTION_TURN_PREFIX, foldCompactionProgress } from '../utils/chatStateUtils';
import type { VirtualMessageHeightHint, VirtualMessageItem } from './types';

export interface BuildVirtualMessageItemsInput {
  turns: ChatTurn[];
  workflows?: readonly { runId: string; createdAtUtc: string }[];
  conversationView?: AgentConversationView | null;
  agentName: string;
  sessionId?: string | null;
  hasMoreBefore?: boolean;
  currentUser?: { name?: string; avatar?: string };
  /** P2#8：Focus view 开启时每 turn 折叠为一行，高度估计统一按紧凑行处理 */
  focusView?: boolean;
}

export interface BuildVirtualMessageItemsOutput {
  items: VirtualMessageItem[];
  firstMessageItemId?: string;
  lastMessageItemId?: string;
  activeItemId?: string;
}

const getHeightHint = (
  content: string,
  streaming?: boolean,
  focusView?: boolean,
): VirtualMessageHeightHint => {
  if (focusView) return 'compact';
  if (streaming) return 'streaming';
  if (content.length > 1800 || content.includes('```')) return 'rich';
  if (content.length < 120) return 'compact';
  return 'normal';
};

/** 消息本地日历日（YYYY-MM-DD），跨天判定依据 */
const getLocalDayKey = (timestamp: number): string =>
  dayjs(timestamp).format('YYYY-MM-DD');

/** 日期分隔线标签：今天 / 昨天 / MM-DD */
const getDividerLabel = (timestamp: number): string => {
  const day = dayjs(timestamp).startOf('day');
  const diffDays = dayjs().startOf('day').diff(day, 'day');
  if (diffDays === 0) return '今天';
  if (diffDays === 1) return '昨天';
  return dayjs(timestamp).format('MM-DD');
};

const pushDayDivider = (
  items: VirtualMessageItem[],
  dayKey: string,
  dayDividerCounts: Map<string, number>,
  createdAt: number,
) => {
  const count = (dayDividerCounts.get(dayKey) ?? 0) + 1;
  dayDividerCounts.set(dayKey, count);
  items.push({
    kind: 'divider',
    // 稳定 key：同一日期唯一（divider:YYYY-MM-DD）；历史回填/活跃态重排导致
    // 同一日期在序列中再次出现时追加序号，避免 React 重复 key。
    id: count === 1 ? `divider:${dayKey}` : `divider:${dayKey}:${count}`,
    createdAt,
    label: getDividerLabel(createdAt),
    heightHint: 'compact',
  });
};

// Only private exchanges and system pulses are eligible. User input, failures,
// decisions and delivery evidence must keep their own visible row.
export function importantUpdate(text: string) {
  return /交接|交付|验收|阻塞|受阻|失败|风险|请确认|待确认|审批|决策|已完成|已提交|已合并|已暂停|打回|需要你|!\[|handoff|deliverable|blocked|approval|decision|failed/i.test(text);
}

function foldBackground(items: VirtualMessageItem[]) {
  const grouped: VirtualMessageItem[] = [];
  const peerTurns = new Set<string>();
  for (const item of items) {
    if (item.kind !== 'message') {
      grouped.push(item);
      continue;
    }
    const block = item.block;
    const peer = block.quotedMessage?.sourceKind === 'agent' ? block.quotedMessage : undefined;
    if (peer) peerTurns.add(block.turnId);
    const eligible = block.role === 'heartbeat' || (block.role === 'agent' && peerTurns.has(block.turnId));
    if (!eligible || block.status !== 'success' || block.isStreaming || block.executionError ||
      block.approvalCard || block.planCard || block.expandMessageId || block.visionArtifactId ||
      block.visionArtifactIds?.length || ['interrupted', 'failed', 'cancelled'].includes(peer?.peerStatus || '') ||
      peer?.messageType === 'agent_delivery_status' || importantUpdate(peer?.content || block.content)) {
      grouped.push(item);
      continue;
    }
    const previous = grouped.at(-1);
    if (previous?.kind === 'message' && previous.background && previous.background.length < 40)
      previous.background.push(block);
    else grouped.push({ ...item, heightHint: 'compact', background: [block] });
  }
  return grouped;
}

export function buildVirtualMessageItems(
  input: BuildVirtualMessageItemsInput,
): BuildVirtualMessageItemsOutput {
  const items: VirtualMessageItem[] = [];

  if (input.hasMoreBefore) {
    items.push({
      kind: 'loader',
      id: `loader:before:${input.sessionId ?? '__no_session__'}`,
      createdAt: Number.NEGATIVE_INFINITY,
      direction: 'before',
      heightHint: 'compact',
    });
  }

  const blocks = buildMessageBlocks(
    foldCompactionProgress(input.turns),
    input.agentName,
    input.currentUser,
  );
  const messageItemsById = new Map<string, VirtualMessageItem>();
  for (const block of blocks) {
    const prefix = block.role === 'user' ? 'message:user' : 'message:agent';
    const id = `${prefix}:${block.id}`;
    // A canonical Turn can legitimately contain more than one persisted
    // message. Virtual row identity therefore belongs to the message, not the
    // Turn. Replayed copies of the same message are idempotently replaced.
    messageItemsById.set(id, {
      kind: 'message',
      id,
      createdAt: block.createdAt,
      block,
      heightHint: getHeightHint(
        block.content,
        block.isStreaming && !block.turnId.startsWith(COMPACTION_TURN_PREFIX),
        input.focusView,
      ),
    });
  }
  // 工作流只有创建时间和会话归属。按创建时间插入相邻回合之间，
  // 不用更新时间排序，也不拆开同一回合的提问和回复。
  const flows = (input.workflows ?? [])
    .map(({ runId, createdAtUtc }) => ({ runId, createdAt: Date.parse(createdAtUtc) }))
    .filter(({ createdAt }) => Number.isFinite(createdAt))
    .sort((a, b) => a.createdAt - b.createdAt || a.runId.localeCompare(b.runId));
  let nextFlow = 0;
  let lastDayKey: string | null = null;
  const dayDividerCounts = new Map<string, number>();
  const append = (messageItem: VirtualMessageItem) => {
    const dayKey = getLocalDayKey(messageItem.createdAt);
    if (dayKey !== lastDayKey) {
      pushDayDivider(items, dayKey, dayDividerCounts, messageItem.createdAt);
      lastDayKey = dayKey;
    }
    items.push(messageItem);
  };
  const insertBefore = (time: number, historical: boolean) => {
    while (nextFlow < flows.length && flows[nextFlow].createdAt < time) {
      const flow = flows[nextFlow++];
      append({
        ...flow,
        kind: 'workflow',
        id: 'workflow:' + flow.runId,
        heightHint: historical || input.focusView ? 'compact' : 'normal',
      });
    }
  };
  let previousTurn: string | undefined;
  for (const item of messageItemsById.values()) {
    if (item.kind !== 'message') continue;
    if (previousTurn === undefined && input.hasMoreBefore) {
      // 暂未加载的历史运行等对应消息翻页后再出现，待办提醒不受分页影响。
      while (nextFlow < flows.length && flows[nextFlow].createdAt < item.createdAt)
        nextFlow++;
    }
    if (item.block.turnId !== previousTurn || item.block.role === 'user')
      insertBefore(item.createdAt, true);
    append(item);
    previousTurn = item.block.turnId;
  }
  if (messageItemsById.size || !input.hasMoreBefore)
    insertBefore(Number.POSITIVE_INFINITY, false);

  // `turns` is already the authoritative display sequence assembled by
  // MessageList (older history, canonical projection, then an unmatched live
  // run). Re-sorting the resulting blocks by their original timestamps moves
  // a long-running active status back above newer messages and also invalidates
  // the grouping metadata that buildMessageBlocks computed for this sequence.
  // Keep the supplied order so live run state remains at the current edge of
  // the conversation without changing its original timestamp/wait duration.

  const visible = foldBackground(items);
  const messageItems = visible.filter((item) => item.kind === 'message');
  const active = messageItems.find(
    (item) => item.kind === 'message' && item.block.isStreaming,
  );

  return {
    items: visible,
    firstMessageItemId: messageItems[0]?.id,
    lastMessageItemId: messageItems[messageItems.length - 1]?.id,
    activeItemId: active?.id,
  };
}
