import type { TaskDagNodeDto, TaskDagResponseDto } from '@/services/taskDagApi';

export type Vertex = {
  id: string;
  position: { x: number; y: number };
  task?: TaskDagNodeDto;
  label?: string;
};
export type Link = {
  id: string;
  source: string;
  target: string;
  editable: boolean;
  broken?: boolean;
  dashed?: boolean;
};
export type DagFilters = { unfinished: boolean; critical: boolean; virtual: boolean };

export const cardWidth = 246;
export const cardHeight = 148;

export function taskDagLayout(graph: TaskDagResponseDto, filters: DagFilters) {
  const nodes: Vertex[] = [];
  const edges: Link[] = [];
  const waves = new Map<number, TaskDagNodeDto[]>();
  const visible = new Map<string, TaskDagNodeDto>();
  const critical = new Set(graph.criticalPath);
  for (const task of graph.nodes) {
    if (filters.critical && !task.onCriticalPath && !critical.has(task.taskId)) continue;
    if (filters.unfinished && ['completed', 'terminal_other'].includes(task.dagState)) continue;
    visible.set(task.taskId, task);
    const column = task.isExternalAnchor ? -1 : task.waveIndex;
    if (!waves.has(column)) waves.set(column, []);
    waves.get(column)!.push(task);
  }
  if (!visible.size) return { nodes, edges };
  const columnWidth = cardWidth + 112;
  const rowHeight = cardHeight + 48;
  const compare = (a?: string | null, b?: string | null) => (a || '').localeCompare(b || '');
  const columns = [...waves.keys()].sort((a, b) => a - b);
  // Align shorter branches with the same rows across waves. Otherwise the final card
  // moves into the horizontal path followed by an earlier leaf on its way to Join.
  const rows = columns.reduce((max, wave) => Math.max(max, waves.get(wave)!.length), 0);
  columns.forEach((wave, index) => {
    const column = waves.get(wave)!;
    column.sort((a, b) => compare(a.parallelGroup, b.parallelGroup) ||
      compare(a.parentTaskId, b.parentTaskId) || compare(a.title, b.title) || compare(a.taskId, b.taskId));
    column.forEach((task, row) => nodes.push({
      id: task.taskId, task,
      position: { x: index * columnWidth, y: (row - (rows - 1) / 2) * rowHeight },
    }));
  });

  const incoming = new Set<string>();
  const outgoing = new Set<string>();
  for (const edge of graph.edges) {
    const { predecessorTaskId: source, successorTaskId: target } = edge;
    if (!visible.has(source) || !visible.has(target)) continue;
    const external = visible.get(source)?.isExternalAnchor || visible.get(target)?.isExternalAnchor;
    edges.push({ id: edge.dependencyId, source, target, broken: edge.broken,
      editable: !external, dashed: external });
    incoming.add(target);
    outgoing.add(source);
  }
  if (filters.virtual) {
    const join = graph.forkJoin;
    const end = columns.length * columnWidth;
    const virtual = (id: string, label: string, x: number) =>
      nodes.push({ id, label, position: { x, y: cardHeight / 2 - 26 } });
    const link = (source: string, target: string) =>
      edges.push({ id: source + ':' + target, source, target, editable: false, dashed: true });
    virtual(':start', 'Start · 开始', -372);
    virtual(':fork', 'Fork · 分叉', -198);
    virtual(':join', 'Join · 汇合 ' + join.completedLeafCount + '/' + join.totalLeafCount, end);
    virtual(':end', join.allJoined ? 'End · 已汇合' : 'End · 待汇合', end + 190);
    link(':start', ':fork');
    // In a filtered projection reconnect the visible branch ends, never invent task-to-task edges.
    const projected = filters.critical || filters.unfinished;
    const entries = new Set(join.entryTaskIds);
    const leaves = new Set(join.terminalTaskIds);
    for (const [id, task] of visible) {
      if (task.isExternalAnchor || task.isContainer) continue;
      if (projected ? !incoming.has(id) : entries.has(id)) link(':fork', id);
      if (projected ? !outgoing.has(id) : leaves.has(id)) link(id, ':join');
    }
    link(':join', ':end');
  }
  return { nodes, edges };
}
