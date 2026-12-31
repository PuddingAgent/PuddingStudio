import { request } from '@umijs/max';
import { reviewTaskResources } from './taskResourcesApi';
import type {
  PipelineApprovalGateMode,
  PipelineCatalogComponent,
  PipelineCatalogNode,
  PipelineCatalogPort,
  PipelineGraphDocument,
  PipelineTriggerDispatchResult,
  PipelineTriggerSourceKind,
  TaskPipelineCustomEventRecord,
  TaskPipelineCustomHookRecord,
  TaskPipelineDefinitionRecord,
  TaskPipelineHandoffRecord,
  TaskPipelineRunRecord,
  TaskPipelineTriggerDeliveryRecord,
  TaskPipelineTriggerRecord,
} from './pipelineTypes';

function baseUrl(workspaceId: string): string {
  return `/api/workspaces/${encodeURIComponent(workspaceId)}/pipelines`;
}

export async function listPipelineDefinitions(
  workspaceId: string,
  includePlaybooks = false,
): Promise<TaskPipelineDefinitionRecord[]> {
  return request(`${baseUrl(workspaceId)}/definitions`, {
    method: 'GET',
    ...(includePlaybooks ? { params: { includePlaybooks: true } } : {}),
  });
}

export async function savePipelineDsl(
  workspaceId: string,
  body: {
    source: string;
    language?: 'auto' | 'yaml' | 'json' | 'js';
    expectedCurrentRevision?: number;
  },
): Promise<TaskPipelineDefinitionRecord> {
  return request(`${baseUrl(workspaceId)}/definitions`, {
    method: 'POST',
    data: body,
  });
}

export async function deletePipelineDefinition(
  workspaceId: string,
  graphId: string,
): Promise<void> {
  await request(
    `${baseUrl(workspaceId)}/definitions/${encodeURIComponent(graphId)}`,
    { method: 'DELETE' },
  );
}

export async function convertPipelineDsl(
  workspaceId: string,
  body: {
    source: string;
    sourceLanguage?: 'auto' | 'yaml' | 'json' | 'js';
    targetLanguage?: 'yaml' | 'json';
  },
): Promise<{
  document: PipelineGraphDocument;
  json: string;
  yaml: string;
  output: string;
}> {
  return request(`${baseUrl(workspaceId)}/dsl/convert`, {
    method: 'POST',
    data: body,
  });
}

export async function seedIssueToCommitTemplate(
  workspaceId: string,
): Promise<TaskPipelineDefinitionRecord> {
  return request(`${baseUrl(workspaceId)}/templates/issue-to-commit`, {
    method: 'POST',
  });
}

export async function seedMainAgentDirectTemplate(
  workspaceId: string,
): Promise<TaskPipelineDefinitionRecord> {
  return request(`${baseUrl(workspaceId)}/templates/main-agent-direct`, {
    method: 'POST',
  });
}

export async function listPipelineRuns(
  workspaceId: string,
  taskId?: string,
  limit = 50,
  rootSessionId?: string,
): Promise<TaskPipelineRunRecord[]> {
  return request(`${baseUrl(workspaceId)}/runs`, {
    method: 'GET',
    params: { taskId, limit, rootSessionId },
  });
}

export async function getPipelineRun(
  workspaceId: string,
  runId: string,
): Promise<TaskPipelineRunRecord> {
  return request(`${baseUrl(workspaceId)}/runs/${encodeURIComponent(runId)}`, {
    method: 'GET',
  });
}

export async function startPipelineRun(
  workspaceId: string,
  body: {
    graphId: string;
    requestId?: string;
    taskId?: string;
    rootSessionId?: string;
    title?: string;
    inputPayloadJson?: string;
    initialPrompt?: string;
    defaultNodeRouteKey?: string;
    defaultCheckerRouteKey?: string;
  },
  review?: 'inline',
): Promise<TaskPipelineRunRecord> {
  if (body.taskId && !review) await reviewTaskResources(workspaceId, body.taskId);
  return request(`${baseUrl(workspaceId)}/runs`, {
    method: 'POST',
    data: body,
  });
}

export async function pausePipelineRun(
  workspaceId: string,
  runId: string,
): Promise<TaskPipelineRunRecord> {
  return request(
    `${baseUrl(workspaceId)}/runs/${encodeURIComponent(runId)}/pause`,
    { method: 'POST' },
  );
}

export async function resumePipelineRun(
  workspaceId: string,
  runId: string,
): Promise<TaskPipelineRunRecord> {
  return request(
    `${baseUrl(workspaceId)}/runs/${encodeURIComponent(runId)}/resume`,
    { method: 'POST' },
  );
}

export async function cancelPipelineRun(
  workspaceId: string,
  runId: string,
): Promise<TaskPipelineRunRecord> {
  return request(
    `${baseUrl(workspaceId)}/runs/${encodeURIComponent(runId)}/cancel`,
    { method: 'POST' },
  );
}

export async function stepPipelineRun(
  workspaceId: string,
  runId: string,
): Promise<TaskPipelineRunRecord> {
  return request(
    `${baseUrl(workspaceId)}/runs/${encodeURIComponent(runId)}/step`,
    { method: 'POST' },
  );
}

export async function rollbackPipelineRun(
  workspaceId: string,
  runId: string,
  targetNodeId: string,
  reason?: string,
): Promise<TaskPipelineRunRecord> {
  return request(
    `${baseUrl(workspaceId)}/runs/${encodeURIComponent(runId)}/rollback`,
    {
      method: 'POST',
      data: { targetNodeId, reason },
    },
  );
}

export async function updatePipelineNodeGate(
  workspaceId: string,
  runId: string,
  nodeId: string,
  mode: PipelineApprovalGateMode,
): Promise<TaskPipelineRunRecord> {
  return request(
    `${baseUrl(workspaceId)}/runs/${encodeURIComponent(runId)}/nodes/${encodeURIComponent(nodeId)}/gate`,
    {
      method: 'PATCH',
      data: { mode },
    },
  );
}

export async function approvePipelineNode(
  workspaceId: string,
  runId: string,
  nodeId: string,
  body?: { note?: string; updatedDownstreamMessage?: string },
): Promise<TaskPipelineRunRecord> {
  return request(
    `${baseUrl(workspaceId)}/runs/${encodeURIComponent(runId)}/nodes/${encodeURIComponent(nodeId)}/approve`,
    {
      method: 'POST',
      data: body ?? {},
    },
  );
}

export async function rejectPipelineNode(
  workspaceId: string,
  runId: string,
  nodeId: string,
  reason: string,
): Promise<TaskPipelineRunRecord> {
  return request(
    `${baseUrl(workspaceId)}/runs/${encodeURIComponent(runId)}/nodes/${encodeURIComponent(nodeId)}/reject`,
    {
      method: 'POST',
      data: { reason },
    },
  );
}

export async function sendPipelineNodeMessage(
  workspaceId: string,
  runId: string,
  nodeId: string,
  content: string,
  resumeIfWaiting = true,
): Promise<TaskPipelineRunRecord> {
  return request(
    `${baseUrl(workspaceId)}/runs/${encodeURIComponent(runId)}/nodes/${encodeURIComponent(nodeId)}/messages`,
    {
      method: 'POST',
      data: { content, resumeIfWaiting },
    },
  );
}

export async function escalatePipelineNodeToMainAgent(
  workspaceId: string,
  runId: string,
  nodeId: string,
  reason?: string,
): Promise<TaskPipelineRunRecord> {
  return request(
    `${baseUrl(workspaceId)}/runs/${encodeURIComponent(runId)}/nodes/${encodeURIComponent(nodeId)}/escalate-main-agent`,
    {
      method: 'POST',
      data: { reason },
    },
  );
}

export async function editPipelineHandoff(
  workspaceId: string,
  runId: string,
  fromNodeId: string,
  body: {
    expectedVersion?: number;
    summaryMarkdown?: string;
    downstreamContextMode?: 'append' | 'replace';
    downstreamMessageMarkdown: string;
    comment?: string;
  },
): Promise<TaskPipelineHandoffRecord> {
  return request(
    `${baseUrl(workspaceId)}/runs/${encodeURIComponent(runId)}/handoffs/${encodeURIComponent(fromNodeId)}`,
    {
      method: 'PUT',
      data: body,
    },
  );
}

export async function listPipelineTriggers(
  workspaceId: string,
): Promise<TaskPipelineTriggerRecord[]> {
  return request(`${baseUrl(workspaceId)}/triggers`, { method: 'GET' });
}

export async function upsertPipelineTrigger(
  workspaceId: string,
  trigger: Partial<TaskPipelineTriggerRecord> & {
    triggerId: string;
    graphId: string;
    eventType: string;
  },
): Promise<TaskPipelineTriggerRecord> {
  return request(`${baseUrl(workspaceId)}/triggers`, {
    method: 'PUT',
    data: {
      workspaceId,
      sourceKind: 'internalDomain',
      sourceAdapter: 'task_ledger',
      filter: {},
      enabled: true,
      ...trigger,
    },
  });
}

export async function deletePipelineTrigger(
  workspaceId: string,
  triggerId: string,
): Promise<void> {
  await request(
    `${baseUrl(workspaceId)}/triggers/${encodeURIComponent(triggerId)}`,
    { method: 'DELETE' },
  );
}

export async function dispatchPipelineEvent(
  workspaceId: string,
  body: {
    sourceKind?: PipelineTriggerSourceKind;
    sourceAdapter?: string;
    eventType: string;
    idempotencyKey?: string;
    taskId?: string;
    payload?: unknown;
    attributes?: Record<string, string>;
  },
): Promise<PipelineTriggerDispatchResult> {
  return request(`${baseUrl(workspaceId)}/events/dispatch`, {
    method: 'POST',
    data: body,
  });
}

export async function listPipelineDeliveries(
  workspaceId: string,
  limit = 50,
): Promise<TaskPipelineTriggerDeliveryRecord[]> {
  return request(`${baseUrl(workspaceId)}/events/deliveries`, {
    method: 'GET',
    params: { limit },
  });
}

export async function listCustomEvents(
  workspaceId: string,
): Promise<TaskPipelineCustomEventRecord[]> {
  return request(`${baseUrl(workspaceId)}/custom-events`, { method: 'GET' });
}

export async function upsertCustomEvent(
  workspaceId: string,
  record: Omit<TaskPipelineCustomEventRecord, 'workspaceId'>,
): Promise<TaskPipelineCustomEventRecord> {
  return request(`${baseUrl(workspaceId)}/custom-events`, {
    method: 'PUT',
    data: { workspaceId, ...record },
  });
}

export async function deleteCustomEvent(
  workspaceId: string,
  eventType: string,
): Promise<void> {
  await request(
    `${baseUrl(workspaceId)}/custom-events/${encodeURIComponent(eventType)}`,
    { method: 'DELETE' },
  );
}

export async function listCustomHooks(
  workspaceId: string,
): Promise<TaskPipelineCustomHookRecord[]> {
  return request(`${baseUrl(workspaceId)}/custom-hooks`, { method: 'GET' });
}

export async function upsertCustomHook(
  workspaceId: string,
  record: Omit<TaskPipelineCustomHookRecord, 'workspaceId'>,
): Promise<TaskPipelineCustomHookRecord> {
  return request(`${baseUrl(workspaceId)}/custom-hooks`, {
    method: 'PUT',
    data: { workspaceId, ...record },
  });
}

export async function deleteCustomHook(
  workspaceId: string,
  hookId: string,
): Promise<void> {
  await request(
    `${baseUrl(workspaceId)}/custom-hooks/${encodeURIComponent(hookId)}`,
    { method: 'DELETE' },
  );
}

/**
 * 订阅指定 Run 的实时 SSE 推送流（携带 localStorage JWT，自动解析 run_update 帧）。
 */
export function subscribePipelineRunStream(
  workspaceId: string,
  runId: string,
  onUpdate: (run: TaskPipelineRunRecord) => void,
): () => void {
  const controller = new AbortController();
  const token =
    typeof window !== 'undefined'
      ? localStorage.getItem('pudding_token') ||
        localStorage.getItem('token') ||
        ''
      : '';
  const url = `${baseUrl(workspaceId)}/runs/${encodeURIComponent(runId)}/stream`;

  (async () => {
    try {
      const resp = await fetch(url, {
        method: 'GET',
        headers: token ? { Authorization: `Bearer ${token}` } : undefined,
        signal: controller.signal,
      });
      if (!resp.ok || !resp.body) return;

      const reader = resp.body.getReader();
      const decoder = new TextDecoder('utf-8');
      let buffer = '';
      while (!controller.signal.aborted) {
        const { done, value } = await reader.read();
        if (done) break;
        buffer += decoder.decode(value, { stream: true });
        const frames = buffer.split('\n\n');
        buffer = frames.pop() ?? '';
        for (const frame of frames) {
          const dataLines = frame
            .split('\n')
            .filter((l) => l.startsWith('data:'))
            .map((l) => l.slice(5).trim());
          if (dataLines.length === 0) continue;
          try {
            const parsed = JSON.parse(dataLines.join('\n'));
            if (parsed && parsed.runId) {
              onUpdate(parsed as TaskPipelineRunRecord);
            }
          } catch {
            // 忽略心跳或非 JSON 帧
          }
        }
      }
    } catch {
      // 取消或断连静默退出
    }
  })();

  return () => controller.abort();
}

export function getPipelineCatalog(workspaceId: string): Promise<PipelineCatalogComponent[]> {
  return request(`${baseUrl(workspaceId)}/component-catalog`);
}

export function resolvePipelinePorts(workspaceId: string, nodes: PipelineCatalogNode[]): Promise<Record<string, PipelineCatalogPort[]>> {
  return request(`${baseUrl(workspaceId)}/component-catalog/resolve`, { method: 'POST', data: nodes });
}
