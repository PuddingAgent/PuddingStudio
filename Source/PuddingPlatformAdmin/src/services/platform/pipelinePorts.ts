import type { PipelineEdgeSpec } from '@/pages/workspace-tasks/pipelineTypes';

export function effectivePort(edge: PipelineEdgeSpec) {
  return edge.sourcePort?.trim() || edge.outcome || 'completed';
}

export function isReturnEdge(edge: PipelineEdgeSpec) {
  return (
    edge.isLoopback ||
    edge.targetPort === 'feedback' ||
    effectivePort(edge) === 'rejected'
  );
}
