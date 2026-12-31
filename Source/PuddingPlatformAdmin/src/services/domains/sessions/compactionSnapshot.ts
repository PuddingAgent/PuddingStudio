import { request } from '@umijs/max';

export interface SnapshotMessage {
  role: string;
  providerRole?: string;
  isContextSummary?: boolean;
  sequence?: number;
  content?: string | null;
  toolName?: string;
  toolCallId?: string;
  toolCalls?: unknown[];
  contentParts?: unknown[];
}

export interface SnapshotTool {
  name: string;
  description?: string;
  parameters?: unknown;
}

export interface CompactionSnapshotStage {
  kind: string;
  atUtc: string;
  detail: {
    messages?: SnapshotMessage[];
    agentWorkSummary?: string;
    preCompactionFacts?: string[];
    summary?: string;
    summaryMarkdown?: string;
    summaryFallbackUsed?: boolean;
    summarySucceeded?: boolean;
    applied?: boolean;
    outcome?: string;
    reason?: string;
    errorType?: string;
    errorCode?: string;
    phase?: string;
    nextSessionId?: string;
    modelId?: string;
    initialUsedTokens?: number;
    beforeTokens?: number;
    afterTokens?: number;
    durationMs?: number;
    omittedKind?: string;
    tools?: (string | SnapshotTool)[];
  };
}

export async function getCompactionSnapshot(
  workspaceId: string,
  sessionId: string,
  compactionId: string,
  signal: AbortSignal,
) {
  const response = await request<{ stages: CompactionSnapshotStage[] }>(
    `/api/sessions/${encodeURIComponent(sessionId)}/compaction-snapshot`,
    {
      method: 'GET',
      params: { workspaceId, compactionId },
      signal,
      skipErrorHandler: true,
    },
  );
  return response.stages;
}
