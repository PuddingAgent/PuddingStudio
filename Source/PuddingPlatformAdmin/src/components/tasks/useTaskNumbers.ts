import { createContext, useContext } from 'react';
import { formatTaskDisplayKey, type TaskKeyLike } from './taskNumber';
import { useTaskDag } from './useTaskDag';

export const TaskNumbersContext = createContext<{
  workspace: string;
  tasks: ReadonlyMap<string, TaskKeyLike>;
  nodes?: ReadonlyMap<string, TaskKeyLike>;
} | null>(null);

// Reuse the workbench graph. Standalone Studio views and Modal.confirm have no
// provider, so resolve their references in one graph request, never one per row.
export function useTaskNumbers(workspace: string, ids: (string | null | undefined)[]) {
  const context = useContext(TaskNumbersContext);
  const shared = context?.workspace === workspace ? context : undefined;
  const missing = !shared?.nodes && ids.some(id => id && !formatTaskDisplayKey(shared?.tasks.get(id)));
  const fallback = useTaskDag(workspace, missing);
  const nodes = shared?.nodes ?? fallback.nodes;
  return (id: string) => formatTaskDisplayKey(shared?.tasks.get(id), nodes.get(id));
}
