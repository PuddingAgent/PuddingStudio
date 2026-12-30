import { request } from '@umijs/max';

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

type ConfirmConflicts = (workspace: string, hits: TaskResourceConflict[]) => Promise<boolean>;
let confirmConflicts: ConfirmConflicts | undefined;

export function registerTaskConflictConfirmation(confirm: ConfirmConflicts) {
  confirmConflicts = confirm;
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
    if (!confirmConflicts) throw new Error('无法确认任务冲突，请刷新页面后重试');
    if (!await confirmConflicts(workspace, hits)) throw new Error('已取消本次操作');
    const latest = await getTaskConflicts(workspace, id);
    if (JSON.stringify(latest) === JSON.stringify(hits)) return;
    hits = latest;
  }
}
