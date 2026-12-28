import { message } from 'antd';
import { useState } from 'react';
import { errorContent } from '@/components/RecoveryMessage';
import { sanitizeFilename, triggerDownload } from '../markdown/download';
import { buildAuthHeaders } from './documentSource';
import { PreviewError } from './previewFile';

type FileOptions = {
  fallbackName?: string;
  signal?: AbortSignal;
} & (
  | { archive: true; rootId: string; disposition?: never }
  | { archive?: false; rootId?: string; disposition?: 'attachment' | 'inline' }
);

const PDF_LIMIT = 32 * 1024 * 1024;

function attachmentName(disposition: string | null, fallback: string) {
  const encoded = disposition?.match(
    /(?:^|;)\s*filename\*=UTF-8''([^;]+)/i,
  )?.[1];
  if (encoded) {
    try {
      return sanitizeFilename(decodeURIComponent(encoded.trim()));
    } catch {
      // 文件名编码损坏时仍可按原路径保存文件。
    }
  }
  const plain = disposition?.match(
    /(?:^|;)\s*filename\s*=\s*(?:"([^"]+)"|([^;]+))/i,
  );
  return sanitizeFilename(plain?.[1] || plain?.[2] || fallback);
}

// 限定内嵌对象为经服务端允许且文件头有效的 PDF，禁止把降级附件当作网页打开。
async function inlinePdf(response: Response, disposition: string | null) {
  const size = Number(
    response.headers.get('Content-Range')?.split('/').pop() ??
      response.headers.get('Content-Length'),
  );
  const tooLarge = () => new PreviewError(413, 'PDF 超过 32 MiB，无法在线预览');
  const invalid = () =>
    new PreviewError(415, '无法在线预览此 PDF，请下载后查看');
  if (
    size > PDF_LIMIT ||
    (disposition && !/^inline(?:;|$)/i.test(disposition))
  ) {
    await response.body?.cancel();
    throw size > PDF_LIMIT ? tooLarge() : invalid();
  }
  const blob = await response.blob();
  if (blob.size > PDF_LIMIT) throw tooLarge();
  if (response.status === 206 && blob.size !== size) throw invalid();
  const mime = response.headers.get('Content-Type') || blob.type;
  if (!/^application\/pdf(?:;|$)/i.test(mime)) throw invalid();
  const signature = await new Promise<string>((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => resolve(String(reader.result));
    reader.onerror = () => reject(invalid());
    reader.readAsText(blob.slice(0, 5));
  });
  if (signature !== '%PDF-') throw invalid();
  return blob.slice(0, blob.size, 'application/pdf');
}

/** 默认保存原件，inline 仅返回经过校验的 PDF，不触发浏览器下载。 */
export async function downloadWorkspaceFile(
  workspaceId: string,
  path: string,
  { rootId, fallbackName, disposition, signal, archive }: FileOptions = {},
) {
  if (archive && !rootId?.trim())
    throw new PreviewError(409, '目录已变更，请刷新文件列表后重试');
  const query = new URLSearchParams({ path });
  if (rootId) query.set('rootId', rootId);
  if (disposition) query.set('disposition', disposition);
  const headers = buildAuthHeaders();
  // 多取一个字节即可识别超限，避免无长度响应把整份大文件读进内存。
  if (disposition === 'inline') headers.Range = `bytes=0-${PDF_LIMIT}`;
  const response = await fetch(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/files/${archive ? 'archive' : 'download'}?${query}`,
    { headers, cache: 'no-store', signal },
  );
  if (!response.ok) {
    if (archive && response.status === 429)
      throw new PreviewError(429, '正在打包其他文件，请稍后重试');
    const detail = await response.json().catch(() => null);
    throw new PreviewError(
      response.status,
      typeof detail?.message === 'string' && detail.message.trim()
        ? detail.message
        : response.status === 409
          ? '工作区目录已变更，请刷新文件列表后重试'
          : '无法下载文件，请检查文件路径和访问权限后重试',
    );
  }
  const hint = response.headers?.get('Content-Disposition');
  if (disposition === 'inline') return inlinePdf(response, hint);
  const blob = await response.blob();
  triggerDownload({
    filename: attachmentName(
      hint,
      (fallbackName || path) + (archive ? '.zip' : ''),
    ),
    blob,
  });
  return blob;
}

export function useDeliverableDownload(
  workspaceId: string,
  path: string | undefined,
  name: string,
  rootId?: string,
  archive = false,
) {
  const [downloading, setDownloading] = useState(false);
  const download = async () => {
    if (!path || downloading) return;
    setDownloading(true);
    try {
      await downloadWorkspaceFile(
        workspaceId,
        path,
        archive
          ? { archive, rootId: rootId ?? '', fallbackName: name }
          : { rootId, fallbackName: name },
      );
    } catch (error) {
      message.error(
        errorContent(
          error instanceof TypeError ? undefined : error,
          '下载失败，请检查网络后重试',
        ),
      );
    } finally {
      setDownloading(false);
    }
  };
  return { downloading, download };
}
