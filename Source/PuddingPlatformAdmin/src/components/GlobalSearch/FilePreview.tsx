import { Spin } from 'antd';
import React, { useEffect, useState } from 'react';
import { loadFile, type Preview } from '@/pages/chat/documents/previewFile';
import { Highlight, SearchPreview } from './SearchPreview';
import type { FileMatch } from './workspaceSearch';
import './search.less';

// Remount for each path. The existing preview service rechecks access and
// validates image data. Do not render arbitrary file markup or fetch links.
export function FilePreview({
  workspaceId,
  file,
  term,
}: {
  workspaceId: string;
  file: FileMatch;
  term: string;
}) {
  const [preview, setPreview] = useState<Preview | 'failed'>();
  const [retry, setRetry] = useState(0);
  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    const timer = window.setTimeout(() => {
      loadFile(workspaceId, file.path, signal).then(
        (value) => {
          if (!signal.aborted) setPreview(value);
        },
        () => {
          if (!signal.aborted) setPreview('failed');
        },
      );
    }, 120);
    return () => {
      window.clearTimeout(timer);
      controller.abort();
    };
  }, [workspaceId, file.path, retry]);
  return (
    <>
      <div className="pf-path">
        <Highlight text={file.path} term={term} />
      </div>
      {!preview ? (
        <Spin aria-label="读取文件" />
      ) : preview === 'failed' ? (
        <div role="alert" className="pf-warning">
          文件可能已移动、无权访问或暂不支持预览。
          <button
            type="button"
            onClick={() => {
              setPreview(undefined);
              setRetry((n) => n + 1);
            }}
          >
            重新读取
          </button>
        </div>
      ) : preview.kind === 'image' ? (
        <img src={preview.content} alt={file.path} />
      ) : preview.kind === 'markdown' && preview.content.length <= 100000 ? (
        <SearchPreview text={preview.content} term={term} />
      ) : (
        <pre>{preview.content || '（空文件）'}</pre>
      )}
    </>
  );
}
