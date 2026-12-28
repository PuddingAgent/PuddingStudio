import { Spin } from 'antd';
import React, { useEffect, useState } from 'react';
import { buildAuthHeaders } from './documentSource';
import { usePreviewStyles } from './preview.styles';
import { type MediaPreview, PreviewError } from './previewFile';

async function requestStream(
  workspaceId: string,
  path: string,
  rootId: string | undefined,
  signal: AbortSignal,
) {
  const base = `/api/workspaces/${encodeURIComponent(workspaceId)}/files`;
  const requestedAt = Date.now();
  const response = await fetch(`${base}/download-ticket`, {
    method: 'POST',
    headers: { ...buildAuthHeaders(), 'Content-Type': 'application/json' },
    body: JSON.stringify({ path, rootId, disposition: 'inline' }),
    cache: 'no-store',
    signal,
  });
  if (!response.ok) throw new Error();
  const { ticket, disposition, expiresIn } = await response.json();
  if (
    disposition !== 'inline' ||
    typeof ticket !== 'string' ||
    !ticket.trim() ||
    !Number.isFinite(expiresIn) ||
    expiresIn <= 0
  )
    throw new Error();
  // 让原生控件按需发 Range 请求。播放地址只带短效票据，不带路径或登录信息。
  return {
    src: `${base}/download?${new URLSearchParams({ ticket })}`,
    expiresAt: requestedAt + expiresIn * 1000,
  };
}

export function MediaPlayer({
  workspaceId,
  path,
  rootId,
  preview,
  onFailure,
}: {
  workspaceId: string;
  path: string;
  rootId?: string;
  preview: MediaPreview;
  onFailure: (error: PreviewError) => void;
}) {
  const { styles } = usePreviewStyles();
  const [stream, setStream] =
    useState<Awaited<ReturnType<typeof requestStream>>>();
  const [resume, setResume] = useState<{ time: number; playing: boolean }>();
  const { mediaType: Player, size } = preview;

  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    requestStream(workspaceId, path, rootId, signal).then(
      (value) => {
        if (!signal.aborted) setStream(value);
      },
      () => {
        if (!signal.aborted)
          onFailure(new PreviewError('playback', undefined, { size }));
      },
    );
    return () => controller.abort();
  }, [workspaceId, path, rootId, size, resume, onFailure]);

  if (!stream)
    return <Spin className={styles.loading} aria-label="正在准备播放" />;
  return (
    <div className={styles.image}>
      <Player
        aria-label={Player === 'audio' ? '音频播放' : '视频播放'}
        controls
        playsInline
        preload="metadata"
        src={stream.src}
        style={{
          width: '100%',
          maxHeight: '100%',
          maxWidth: Player === 'audio' ? 640 : undefined,
        }}
        onLoadedMetadata={({ currentTarget }) => {
          if (!resume) return;
          currentTarget.currentTime = resume.time;
          if (resume.playing) void currentTarget.play().catch(() => {});
        }}
        onError={({ currentTarget }) => {
          // 已建立的流可继续播放，仅在过期后重新取流失败时续签。
          if (Date.now() >= stream.expiresAt) {
            setStream(undefined);
            setResume({
              time: currentTarget.currentTime,
              playing: !currentTarget.paused,
            });
          } else {
            onFailure(new PreviewError('playback', undefined, { size }));
          }
        }}
      />
    </div>
  );
}
