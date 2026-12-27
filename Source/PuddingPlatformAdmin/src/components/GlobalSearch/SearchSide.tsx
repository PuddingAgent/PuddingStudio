import { CloseOutlined } from '@ant-design/icons';
import { Spin } from 'antd';
import React, { useEffect, useState } from 'react';
import { createPortal } from 'react-dom';
import { loadFile, type Preview } from '@/pages/chat/documents/previewFile';
import type { SearchScope } from './index';
import { labels, type Hit } from './searchModel';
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

export default function SearchSide({
  scope,
  pane,
  hit,
  term,
  onClose,
}: {
  scope: SearchScope;
  pane?: HTMLElement;
  hit: Hit;
  term: string;
  onClose: () => void;
}) {
  return createPortal(
    <div
      className={
        'pudding-finder pf-panel pf-side' + (pane ? '' : ' pf-floating')
      }
    >
      <aside className="pf-preview" aria-label="并排预览">
        <div className="pf-caption">
          {labels[hit.kind]} · {scope.workspaceId}
          <button type="button" aria-label="关闭并排预览" onClick={onClose}>
            <CloseOutlined />
          </button>
        </div>
        <div className="pf-preview-text" key={hit.id}>
          <h3>{hit.title}</h3>
          <small>{hit.meta}</small>
          {hit.file ? (
            <FilePreview
              workspaceId={scope.workspaceId}
              file={hit.file}
              term={term}
            />
          ) : (
            <SearchPreview text={hit.detail} term={term} />
          )}
        </div>
        {scope.quote && hit.quote && (
          <div className="pf-actions">
            <button
              type="button"
              className="pf-primary"
              onClick={() => {
                scope.quote?.(hit.quote!);
                onClose();
              }}
            >
              添加到对话
            </button>
          </div>
        )}
      </aside>
    </div>,
    pane ?? document.body,
  );
}
