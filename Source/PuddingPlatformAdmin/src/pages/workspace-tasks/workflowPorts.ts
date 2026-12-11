import type { Connection } from '@xyflow/react';
import type { PipelineCatalogPort, PipelineEdgeSpec } from './pipelineTypes';

export function effectivePort(e: PipelineEdgeSpec) { return e.sourcePort?.trim() || e.outcome || 'completed'; }
export function isReturnEdge(e: PipelineEdgeSpec) {
  return e.isLoopback || e.targetPort === 'feedback' || effectivePort(e) === 'rejected';
}

export function createPortEdge(connection: Connection, ports: PipelineCatalogPort[]): PipelineEdgeSpec | null {
  const { source, target, sourceHandle, targetHandle } = connection;
  if (!source || !target || !sourceHandle || !ports.some(p => p.id === sourceHandle)) return null;
  const loop = targetHandle === 'feedback' || source === target || sourceHandle === 'rejected';
  return {
    edgeId: crypto.randomUUID(), fromNodeId: source, toNodeId: target, kind: 'control',
    outcome: sourceHandle, sourcePort: sourceHandle, targetPort: targetHandle || 'in',
    condition: sourceHandle === 'completed' ? 'onSuccess' : 'on_' + sourceHandle,
    isLoopback: loop, maxRetries: loop ? 2 : 1,
  };
}
