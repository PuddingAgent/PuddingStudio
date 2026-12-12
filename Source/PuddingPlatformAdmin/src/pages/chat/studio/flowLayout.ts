import type {
  PipelineEdgeSpec,
  TaskPipelineRunRecord as Run,
} from '../../workspace-tasks/pipelineTypes';

// Rank by the longest upstream path. Retry edges must not turn the first step
// into a descendant of the last. Keep dangling and cyclic nodes inspectable.
export function layoutFlow(
  run: Pick<Run, 'definition'> & { nodes: { nodeId: string }[] },
) {
  const nodes = new Map(run.nodes.map((n) => [n.nodeId, n]));
  const parents = new Map(run.nodes.map((n) => [n.nodeId, new Set<string>()]));
  const edges: PipelineEdgeSpec[] = [];
  for (const edge of run.definition?.edges ?? []) {
    if (
      edge.isLoopback ||
      !nodes.has(edge.fromNodeId) ||
      !nodes.has(edge.toNodeId)
    )
      continue;
    const prior = parents.get(edge.toNodeId)!;
    if (!prior.has(edge.fromNodeId)) edges.push(edge);
    prior.add(edge.fromNodeId);
  }
  const columns: string[][] = [];
  while (parents.size) {
    const ready = Array.from(parents.keys()).filter(
      (id) => !parents.get(id)!.size,
    );
    if (!ready.length) {
      columns.push(Array.from(parents.keys()));
      break;
    }
    columns.push(ready);
    for (const id of ready) {
      parents.delete(id);
      for (const pending of parents.values()) pending.delete(id);
    }
  }
  const rows = Math.max(1, ...columns.map((col) => col.length));
  const positions = new Map<string, { x: number; y: number }>();
  columns.forEach((col, x) =>
    col.forEach((id, i) => {
      positions.set(id, { x, y: i + (rows - col.length) / 2 });
    }),
  );
  return { positions, rows, count: Math.max(columns.length, 1), edges };
}
