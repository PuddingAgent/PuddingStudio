import type {
  AssignTaskRequest,
  BatchUpdateTasksRequest,
  BatchUpdateTasksResult,
  CommandTaskRequest,
  ConvertTaskRequest,
  ConvertTaskResult,
  CreateTaskCommentRequest,
  CreateTaskRequest,
  ListTasksParams,
  TaskCatalogParams,
  TaskCatalogPage,
  PatchTaskRequest,
  RunNowTaskRequest,
  TaskCommentDto,
  TaskDeleteResult,
  TaskDto,
  TaskPageDto,
  TaskAutoDispatchCandidateDecisionDto,
  TaskSchedulerActionResultDto,
  TaskSchedulerPolicyUpdateRequest,
  TaskSchedulerStatusDto,
} from '@/contracts/tasks';
import { request } from '@umijs/max';
import { reviewTaskResources } from '@/services/platform/taskResourcesApi';

// ─── WorkspaceTask API（TB-04 §5.1，对齐 TB-03 冻结端点）─────────────────
// URL 基座：/api/workspaces/{workspaceId}/tasks（TaskController）
// GET 用 params、写操作用 data；路径段 encodeURIComponent。

export { taskOrganization } from '@/services/platform/taskOrganizationApi';

export async function listTaskCatalog(workspaceId: string, params: TaskCatalogParams): Promise<TaskCatalogPage> {
  return request('/api/workspaces/' + encodeURIComponent(workspaceId) + '/tasks/catalog', {
    method: 'GET',
    params,
  });
}

export async function listTasks(
  workspaceId: string,
  params: ListTasksParams,
): Promise<TaskPageDto> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/tasks`, {
    method: 'GET',
    params,
  });
}

export async function getTaskSchedulerStatus(
  workspaceId: string,
): Promise<TaskSchedulerStatusDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/task-scheduling/auto-dispatch/status`,
    { method: 'GET' },
  );
}

export async function updateTaskSchedulerPolicy(
  workspaceId: string,
  body: TaskSchedulerPolicyUpdateRequest,
): Promise<TaskSchedulerStatusDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/task-scheduling/auto-dispatch/policy`,
    { method: 'PUT', data: body },
  );
}

export async function executeTaskSchedulerAction(
  workspaceId: string,
  action: 'pause' | 'resume',
  expectedRevision: number,
): Promise<TaskSchedulerStatusDto>;
export async function executeTaskSchedulerAction(
  workspaceId: string,
  action: 'scan' | 'repair',
): Promise<TaskSchedulerActionResultDto>;
export async function executeTaskSchedulerAction(
  workspaceId: string,
  action: 'pause' | 'resume' | 'scan' | 'repair',
  expectedRevision?: number,
): Promise<TaskSchedulerStatusDto | TaskSchedulerActionResultDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/task-scheduling/auto-dispatch/actions/${action}`,
    {
      method: 'POST',
      data:
        typeof expectedRevision === 'number'
          ? { expectedRevision }
          : {},
    },
  );
}

export async function evaluateTaskAutoDispatch(
  workspaceId: string,
  limit = 100,
): Promise<TaskAutoDispatchCandidateDecisionDto[]> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/task-scheduling/auto-dispatch/evaluate`,
    { method: 'GET', params: { limit } },
  );
}

export async function createTask(
  workspaceId: string,
  body: CreateTaskRequest,
): Promise<TaskDto> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/tasks`, {
    method: 'POST',
    data: body,
  });
}

export async function getTask(
  workspaceId: string,
  taskId: string,
): Promise<TaskDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}`,
    { method: 'GET' },
  );
}

export async function updateTask(
  workspaceId: string,
  taskId: string,
  body: PatchTaskRequest,
): Promise<TaskDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}`,
    { method: 'PATCH', data: body },
  );
}

export async function deleteTask(
  workspaceId: string,
  taskId: string,
): Promise<TaskDeleteResult> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}`,
    { method: 'DELETE' },
  );
}

export async function convertTask(
  workspaceId: string,
  taskId: string,
  body: ConvertTaskRequest,
): Promise<ConvertTaskResult> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/convert`,
    { method: 'POST', data: body },
  );
}

export async function getConvertedFromTask(
  workspaceId: string,
  taskId: string,
): Promise<{ sourceTaskId?: string }> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/converted-from`,
    { method: 'GET' },
  );
}

export async function batchUpdateTasks(
  workspaceId: string,
  body: BatchUpdateTasksRequest,
): Promise<BatchUpdateTasksResult> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/batch`,
    { method: 'POST', data: body },
  );
}

export async function assignTask(
  workspaceId: string,
  taskId: string,
  body: AssignTaskRequest,
  review?: 'inline',
): Promise<TaskDto> {
  if (!review) await reviewTaskResources(workspaceId, taskId);
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/assign`,
    { method: 'POST', data: body },
  );
}

export async function runNowTask(
  workspaceId: string,
  taskId: string,
  body: RunNowTaskRequest,
  review?: 'inline',
): Promise<TaskDto> {
  if (!review) await reviewTaskResources(workspaceId, taskId);
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/run-now`,
    { method: 'POST', data: body },
  );
}

export async function taskConclusionAction(
  workspaceId: string,
  taskId: string,
  action: 'accept' | 'resolve-discussion' | 'stop-execution' | 'complete-todo' | 'undo-complete-todo',
  expectedVersion: number,
  expectedVerificationId?: string,
): Promise<TaskDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/${action}`,
    { method: 'POST', data: { expectedVersion, expectedVerificationId }, skipErrorHandler: true },
  );
}

export async function closeTask(
  workspaceId: string,
  taskId: string,
  body: CommandTaskRequest,
): Promise<TaskDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/close`,
    { method: 'POST', data: body },
  );
}

export async function cancelTask(
  workspaceId: string,
  taskId: string,
  body: CommandTaskRequest,
): Promise<TaskDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/cancel`,
    { method: 'POST', data: body },
  );
}

export async function reopenTask(
  workspaceId: string,
  taskId: string,
  body: CommandTaskRequest,
): Promise<TaskDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/reopen`,
    { method: 'POST', data: body },
  );
}

export async function archiveTask(
  workspaceId: string,
  taskId: string,
  body: CommandTaskRequest,
): Promise<TaskDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/archive`,
    { method: 'POST', data: body },
  );
}

export async function markFailedTask(
  workspaceId: string,
  taskId: string,
  body: CommandTaskRequest,
): Promise<TaskDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/mark-failed`,
    { method: 'POST', data: body },
  );
}

export async function resumeTask(
  workspaceId: string,
  taskId: string,
  body: CommandTaskRequest,
): Promise<TaskDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/resume`,
    { method: 'POST', data: body },
  );
}

export async function requeueTask(
  workspaceId: string,
  taskId: string,
  body: CommandTaskRequest,
): Promise<TaskDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/requeue`,
    { method: 'POST', data: body },
  );
}

export async function listTaskComments(
  workspaceId: string,
  taskId: string,
): Promise<TaskCommentDto[]> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/comments`,
    { method: 'GET' },
  );
}

export async function createTaskComment(
  workspaceId: string,
  taskId: string,
  body: CreateTaskCommentRequest,
): Promise<TaskCommentDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/comments`,
    { method: 'POST', data: body },
  );
}
