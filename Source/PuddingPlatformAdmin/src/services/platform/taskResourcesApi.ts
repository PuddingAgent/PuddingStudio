import { request } from '@umijs/max';
import { confirmConflicts } from '@/components/tasks/ConflictSummary';

export interface AgentTaskActivity {
  agentId: string;
  activeTaskId: string;
  activeTaskTitle: string;
  worktree?: string;
  branch?: string;
  startedAtUtc: string;
}

export interface TaskResourceConflict {
  taskId: string;
  title: string;
  paths: string[];
  worktree?: string;
  branch?: string;
}

const root = (workspace: string) => '/api/workspaces/' + encodeURIComponent(workspace) + '/tasks';

export function getAgentActivity(workspace: string): Promise<AgentTaskActivity[]> {
  return request(root(workspace) + '/agent-activity', { method: 'GET', skipErrorHandler: true });
}

export function getTaskConflicts(workspace: string, taskId: string): Promise<TaskResourceConflict[]> {
  return request(root(workspace) + '/' + encodeURIComponent(taskId) + '/conflicts',
    { method: 'GET', skipErrorHandler: true });
}

// Callers without the board's inline preview (including Studio) still review before POST.
export async function reviewTaskResources(workspace: string, id: string) {
  let hits = await getTaskConflicts(workspace, id);
  while (hits.length) {
    if (!await confirmConflicts(workspace, hits)) throw new Error('已取消本次操作');
    const latest = await getTaskConflicts(workspace, id);
    if (JSON.stringify(latest) === JSON.stringify(hits)) return;
    hits = latest;
  }
}
