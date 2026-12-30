export type AgentStatusChipProjection = {
  status: 'idle' | 'running' | 'waiting' | 'failed' | 'offline';
  summary?: string;
};
