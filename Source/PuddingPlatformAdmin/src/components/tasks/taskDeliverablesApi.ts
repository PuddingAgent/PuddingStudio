import { buildAuthHeaders } from '@/pages/chat/documents/documentSource';
import {
  sanitizeFilename,
  triggerDownload,
} from '@/pages/chat/markdown/download';

export type DeliveryScope = 'latest' | 'all';

export interface DeliverableItem {
  id: string;
  kind: 'text' | 'file' | 'directory' | 'external';
  source:
    | 'attachment'
    | 'deliverable_comment'
    | 'discussion_comment'
    | 'verification_evidence';
  label: string;
  content?: string | null;
  url?: string | null;
  path?: string | null;
  createdAtUtc: string;
  sizeBytes?: number | null;
  childCount?: number | null;
  childCountTruncated?: boolean;
  status: 'available' | 'missing' | 'unavailable';
  exists: boolean;
  downloadable: boolean;
  previewable: boolean;
  downloadTarget?:
    | { type: 'workspace_file' | 'directory_zip'; path: string }
    | { type: 'task_attachment'; commentId: string }
    | null;
}

export interface DeliverableManifest {
  workspaceId: string;
  taskId: string;
  scope: DeliveryScope;
  truncated: boolean;
  items: DeliverableItem[];
}

function base(workspaceId: string, taskId: string) {
  return `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/deliverables`;
}

export async function loadManifest(
  workspaceId: string,
  taskId: string,
  scope: DeliveryScope,
  signal: AbortSignal,
): Promise<DeliverableManifest> {
  const response = await fetch(
    `${base(workspaceId, taskId)}/manifest?scope=${scope}`,
    {
      headers: buildAuthHeaders(),
      cache: 'no-store',
      signal,
    },
  );
  if (!response.ok) throw new Error();
  const data: DeliverableManifest = await response.json();
  if (
    data.workspaceId !== workspaceId ||
    data.taskId !== taskId ||
    data.scope !== scope ||
    !Array.isArray(data.items)
  )
    throw new Error();
  return data;
}

function archiveName(disposition: string | null) {
  const encoded = disposition?.match(
    /(?:^|;)\s*filename\*=UTF-8''([^;]+)/i,
  )?.[1];
  const plain = disposition?.match(
    /(?:^|;)\s*filename\s*=\s*(?:"([^"]+)"|([^;]+))/i,
  );
  let name = plain?.[1] || plain?.[2] || '任务交付物.zip';
  if (encoded) {
    try {
      name = decodeURIComponent(encoded.trim());
    } catch {
      // 编码损坏时仍可使用普通文件名。
    }
  }
  const safe = sanitizeFilename(name).replace(
    /^task-(.+)-deliverables\.zip$/i,
    '任务$1-交付物.zip',
  );
  return /\.zip$/i.test(safe) ? safe : '任务交付物.zip';
}

export class ArchiveError extends Error {
  constructor(readonly status: number) {
    super();
  }
}

export async function downloadArchive(
  manifest: DeliverableManifest,
  itemIds: string[],
  includeTextSummary: boolean,
  signal: AbortSignal,
) {
  // 空白名单在服务端表示全部，不能把失效的选择意外扩大为整单。
  if (!itemIds.length) throw new ArchiveError(404);
  const response = await fetch(
    `${base(manifest.workspaceId, manifest.taskId)}/archive`,
    {
      method: 'POST',
      headers: { ...buildAuthHeaders(), 'Content-Type': 'application/json' },
      cache: 'no-store',
      body: JSON.stringify({
        scope: manifest.scope,
        itemIds,
        includeTextSummary,
      }),
      signal,
    },
  );
  if (!response.ok) throw new ArchiveError(response.status);
  const blob = await response.blob();
  if (!blob.size || blob.type !== 'application/zip')
    throw new ArchiveError(500);
  if (!signal.aborted)
    triggerDownload({
      blob,
      filename: archiveName(response.headers.get('Content-Disposition')),
    });
}
