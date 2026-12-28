import { useEffect, useReducer, useState } from 'react';
import { request } from '@umijs/max';
import { parseTaskError } from '@/services/platform/taskError';

export type InboxRequest = {
  kind: 'start' | 'handoff' | 'tool' | 'approval' | 'reply' | 'decision' | 'accept' | 'gap' | 'stage';
  stageId?: string;
  stageKey?: string;
  stageVersion?: number;
  round?: number;
  deliveryId?: string | null;
  reason: string;
  canRetry?: boolean;
  sinceUtc: string;
  agentId?: string;
  runId?: string;
  nodeId?: string;
  attempt?: number;
  requestId?: string;
  sessionId?: string;
  evidenceRefs?: string[];
  expiresAtUtc?: string;
};
export type InboxReview = InboxRequest & { version: number; workspace: string };
export type InboxRow = {
  taskId: string;
  title: string;
  version: number;
  priority: string;
  workItemKind?: 'requirement' | 'defect' | 'issue' | 'task';
  dueAtUtc?: string;
  requests: InboxRequest[];
};
type Snapshot = { isComplete: boolean; items: InboxRow[] };

export function useTaskInbox(workspace: string) {
  const [revision, retry] = useReducer((n) => n + 1, 0);
  const [state, setState] = useState<{ workspace: string; data?: Snapshot; failed: boolean }>();
  useEffect(() => {
    if (!workspace) return;
    let alive = true;
    let timer: number;
    const poll = async () => {
      try {
        const data = await request<Snapshot>(
          '/api/workspaces/' + encodeURIComponent(workspace) + '/tasks/inbox',
          { method: 'GET', skipErrorHandler: true },
        );
        if (!Array.isArray(data?.items) || data.items.some((row) => !row.requests?.length))
          throw new Error('Incomplete task inbox');
        if (alive) setState({ workspace, data, failed: !data.isComplete });
      } catch (error) {
        const unavailable = parseTaskError(error).httpStatus === 404;
        if (alive) setState((old) => ({
          workspace, failed: true,
          data: !unavailable && old?.workspace === workspace ? old.data : undefined,
        }));
      } finally {
        if (alive) timer = window.setTimeout(poll, 15000);
      }
    };
    void poll();
    return () => { alive = false; window.clearTimeout(timer); };
  }, [workspace, revision]);
  const current = state?.workspace === workspace ? state : undefined;
  const rows = current?.data?.items ?? [];
  const complete = !!current?.data?.isComplete && !current.failed;
  return {
    rows, complete,
    count: complete ? rows.length : '同步中',
    failed: current?.failed,
    retry,
  };
}
