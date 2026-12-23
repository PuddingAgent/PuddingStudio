import { request } from '@umijs/max';
import type { CreateTaskRequest, TaskLaunch } from '@/pages/workspace-tasks/types';

export async function launchTask(workspace: string, fields: CreateTaskRequest): Promise<TaskLaunch> {
  // A dedicated owner has no scheduler, preferred contact or fallback routing.
  const { title, description, acceptanceCriteria, priority, taskType, workItemKind,
    moduleId, milestoneId, defectSeverity, dueAtUtc, repositoryId, writeScopes, worktree, branch } = fields;
  try {
    return await request<TaskLaunch>(`/api/workspaces/${encodeURIComponent(workspace)}/tasks/launch`, {
      method: 'POST', skipErrorHandler: true,
      data: { title, description, acceptanceCriteria, priority, taskType, workItemKind,
        moduleId, milestoneId, defectSeverity, dueAtUtc, repositoryId, writeScopes, worktree, branch },
    });
  } catch (error) {
    // A dead dispatch has already committed the card. Never fall back to a second create.
    const { response } = error as { response?: { status: number; data?: TaskLaunch } };
    const saved = response?.data;
    if (response?.status === 409 && saved?.dispatchStatus === 'dead' &&
        saved.task?.workspaceId === workspace && saved.task.taskId && saved.sessionId && saved.agentId)
      return saved;
    throw error;
  }
}
