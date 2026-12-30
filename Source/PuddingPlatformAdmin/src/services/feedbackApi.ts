import { request } from '@umijs/max';
import type { TaskDto } from '@/contracts/tasks';

type TriageRequest =
  | { action: 'accept'; targetKind?: 'defect' | 'requirement' }
  | { action: 'need_info' | 'reject'; reason: string };

type VerificationRequest =
  | { decision: 'passed'; fixedInReleaseId?: string }
  | { decision: 'rejected'; reason: string };

export function submitFeedbackDecision(
  workspaceId: string,
  task: Pick<TaskDto, 'taskId' | 'version'>,
  body: TriageRequest | VerificationRequest,
): Promise<void> {
  const command = 'action' in body ? 'triage' : 'qa-verify';
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(task.taskId)}/${command}`,
    {
      method: 'POST',
      data: { ...body, expectedVersion: task.version },
      skipErrorHandler: true,
    },
  );
}
