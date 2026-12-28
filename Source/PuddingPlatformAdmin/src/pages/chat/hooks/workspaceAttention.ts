import type { AttentionInboxDto } from '@/services/mobileApi';
import { watchTasks } from '@/services/platform/taskWatch';
import {
  type AttentionEventInput,
  attentionCenter,
} from '@/utils/attentionCenter';

/** The board may replay its entire history, including on a first visit. */
export function watchTaskCompletions(workspaceId: string) {
  const controller = new AbortController();
  const started = Date.now();
  const key = `pudding:attentionCursor:${workspaceId}`;
  let cursor = '0';
  try {
    cursor = sessionStorage.getItem(key) ?? cursor;
  } catch {
    // The time boundary also protects tabs without storage.
  }
  void watchTasks({
    workspaceId,
    afterId: cursor,
    signal: controller.signal,
    onEvent(event, id) {
      if (controller.signal.aborted) return;
      cursor = id;
      if (
        event.eventType !== 'task.completed' ||
        !(Date.parse(event.createdAtUtc) > started)
      )
        return;
      attentionCenter.notify({
        eventKey: `task:${workspaceId}:${event.taskId}:${id}`,
        priority: 'p2',
        completion: 'task',
        workspaceId,
        sessionId: event.sessionId,
        title: '任务已完成',
        body: '可在任务看板查看结果。',
      });
    },
  }).catch(() => {
    // The stream retries transient failures. No permission to watch the board
    // must not interrupt chat notifications.
  });
  // Reloading a tab does not guarantee a React unmount. Remember the cursor
  // on pagehide too, without writing to storage for each replayed event.
  const saveCursor = () => {
    try {
      sessionStorage.setItem(key, cursor);
    } catch {
      // Storage is optional.
    }
  };
  window.addEventListener('pagehide', saveCursor);
  return () => {
    controller.abort();
    window.removeEventListener('pagehide', saveCursor);
    saveCursor();
  };
}

/** One snapshot per workspace, shared by the question dock and the sound policy. */
export function createInboxObserver(workspaceId: string) {
  let previous: Set<string> | undefined;
  return (inbox: AttentionInboxDto) => {
    const events: AttentionEventInput[] = [];
    for (const approval of inbox.approvals) {
      events.push({
        eventKey: `approval:${workspaceId}:${approval.approvalId}`,
        priority: 'p0',
        workspaceId,
        sessionId: approval.sessionId,
        title: '需要你审批工具操作',
        body: approval.description || '请在对话中查看并确认。',
      });
    }
    for (const question of inbox.questions) {
      if (question.status !== 'pending') continue;
      events.push({
        eventKey: `question:${question.questionId}`,
        priority: 'p0',
        workspaceId,
        sessionId: question.sessionId,
        title: `${question.agentName || '智能体'} 询问了一个问题`,
        body: question.title,
      });
    }
    for (const item of inbox.taskConfirmations) {
      events.push({
        eventKey: `confirm:${workspaceId}:${item.confirmationId ?? item.taskId}`,
        priority: 'p0',
        workspaceId,
        sessionId: item.sessionId,
        title: '任务需要你确认',
        body: item.title,
      });
    }
    for (const item of inbox.blockedAlerts) {
      events.push({
        eventKey: `blocked:${workspaceId}:${item.alertId ?? item.taskId}`,
        priority: 'p1',
        workspaceId,
        title: '任务受阻',
        body: item.title,
      });
    }
    const current = new Set(events.map((event) => event.eventKey));
    if (!previous) {
      attentionCenter.markBaselineKeys([...current]);
    } else {
      for (const event of events) {
        if (!previous.has(event.eventKey)) {
          attentionCenter.notify({ ...event, pendingCount: current.size });
        }
      }
    }
    previous = current;
  };
}
