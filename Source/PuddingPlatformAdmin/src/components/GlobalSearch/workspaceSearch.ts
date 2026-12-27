import { request } from '@umijs/max';
import type { TaskCatalogPage } from '@/pages/workspace-tasks/types';

export type FileMatch = { path: string; updatedAtUtc: string };
export type FileResults = { items: FileMatch[]; truncated: boolean };

export function findFiles(workspaceId: string, q: string, signal: AbortSignal) {
  return request<FileResults>(
    '/api/workspaces/' + encodeURIComponent(workspaceId) + '/files/quick-find',
    { params: { q }, signal, skipErrorHandler: true },
  );
}

// The sidebar only holds a page of active tasks. Search the complete catalog,
// including completed tasks, with the same cancellation as the other sources.
export function findTasks(workspaceId: string, q: string, signal: AbortSignal) {
  return request<TaskCatalogPage>(
    '/api/workspaces/' + encodeURIComponent(workspaceId) + '/tasks/catalog',
    { params: { q, scope: 'all', limit: 50 }, signal, skipErrorHandler: true },
  );
}
