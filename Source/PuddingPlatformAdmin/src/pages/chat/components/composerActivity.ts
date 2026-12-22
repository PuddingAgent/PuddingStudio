import type {
  AgentConversationView,
  ProcessSummaryItem,
} from '../client/types';
import type { ChatTurn, TimelineItem } from '../types';
import { isActiveAssistantTurn } from '../utils/chatStateUtils';
import { getToolDisplayName } from './processPreview';

type Event = TimelineItem | ProcessSummaryItem;

const kind = (item: Event) => ('kind' in item ? item.kind : item.type);
const time = (value?: string | number) =>
  (typeof value === 'string' ? Date.parse(value) : value) || 0;

// 结果可能先到，并行调用也可能乱序结束。占位调用不能显示为在执行。
function currentTool(events: Event[]) {
  const finished = new Set<string>();
  for (const event of events) {
    if (kind(event) === 'tool_result' && event.toolCallId)
      finished.add(event.toolCallId);
  }
  for (let i = events.length - 1; i >= 0; i--) {
    const event = events[i];
    if (
      kind(event) !== 'tool_call' ||
      ('placeholder' in event && event.placeholder)
    )
      continue;
    if (
      event.toolCallId
        ? finished.has(event.toolCallId)
        : i !== events.length - 1
    )
      continue;
    if (
      !/^(completed|succeeded|success|failed|error|cancelled)$/i.test(
        event.status ?? '',
      )
    )
      return event;
  }
  return undefined;
}

// 只读当前运行的事件和进展标记。展示层不接收工具参数、输出或思考正文。
export function composerActivity(
  turns: ChatTurn[],
  view?: AgentConversationView | null,
) {
  const run = view?.activeRun;
  const turnId = run?.outputSnapshot.window?.turnId;
  const local = run
    ? turns.findLast((turn) => !!turnId && turn.turnId === turnId)
    : turns.findLast(isActiveAssistantTurn);
  const snapshot = run?.outputSnapshot;
  const events = snapshot?.processItems?.length
    ? snapshot.processItems
    : (local?.assistant.timelineItems ?? []);
  const last = events.at(-1);
  const tool = currentTool(events);
  const approval = snapshot?.approvalCard ?? local?.assistant.approvalCard;
  const markdown = snapshot?.markdown ?? local?.assistant.answerMarkdown;
  const status = run?.status ?? local?.assistant.status;
  const started = time(run?.startedAt ?? local?.userMessage.timestamp);
  const updated = Math.max(
    time(run?.updatedAt),
    time(last?.timestamp),
    started,
  );
  const message =
    run &&
    view?.messages.find(
      (item) =>
        item.role === 'user' &&
        (!item.sourceKind || item.sourceKind === 'user') &&
        (turnId ? item.turnId === turnId : item.runId === run.runId),
    );
  const retryText = message
    ? !message.hasMoreContent &&
      !message.contentParts?.some((part) => part.type === 'image')
      ? message.content
      : undefined
    : !local?.source &&
        !local?.userMessage.contentParts?.some((part) => part.type === 'image')
      ? local?.userMessage.text
      : undefined;
  const base = {
    id: run?.runId ?? local?.turnId,
    updated,
    progress: JSON.stringify([
      run?.eventCursor,
      last?.id,
      last?.text?.length,
      markdown?.length,
    ]),
    retryText,
  };
  if (approval?.status === 'pending') {
    return {
      ...base,
      action: '等待你审批',
      step: approval.approvalId,
      since: time(approval.requestedAt),
      waiting: true,
    };
  }
  if (tool) {
    const name = getToolDisplayName({
      id: tool.id,
      type: 'tool_call',
      name: tool.name ?? undefined,
      timestamp: time(tool.timestamp),
      collapsed: true,
    });
    return {
      ...base,
      action: `正在调用工具：${name}`,
      step: tool.toolCallId || tool.id,
      since: time(tool.timestamp),
      waiting: false,
    };
  }
  let action = status ? '正在思考' : '正在连接';
  let since = last ? 0 : started;
  if (status === 'queued') action = '等待开始';
  else if (status === 'waiting') action = '等待响应';
  else if (last?.status === 'compacting') {
    action = '正在压缩上下文';
    since = time(last.timestamp);
  } else if (markdown || status === 'streaming') {
    action = '正在生成回复';
    since = 0; // 没有首字时刻时从观察到输出开始计时。
  } else if (last && kind(last) === 'tool_result') {
    action = '正在处理工具结果';
    since = time(last.timestamp);
  } else if (status === 'executing') action = '正在执行当前步骤';
  return { ...base, action, step: action, since, waiting: false };
}

export type ComposerActivity = ReturnType<typeof composerActivity>;
