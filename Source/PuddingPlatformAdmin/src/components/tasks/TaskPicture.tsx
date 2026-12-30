import { Image } from 'antd';
import React from 'react';
import { useProtectedImage } from '@/hooks/usePrivateImage';
import { visionArtifactPath } from '@/utils/visionArtifact';
import './taskPictures.less';

export function TaskPicture({ workspaceId, src, alt }: { workspaceId: string; src?: string; alt?: string }) {
  const path = src && workspaceId && visionArtifactPath(src, workspaceId);
  const image = useProtectedImage(path || undefined);
  if (!path) return <span>仅显示当前工作区的图片</span>;
  if (image.status === 'error') {
    return <button type="button" onClick={image.retry}>图片加载失败，点击重试</button>;
  }
  if (!image.url) return <span>图片加载中…</span>;
  return (
    <span className="task-picture">
      <Image src={image.url} alt={alt || '任务图片'} onError={image.onError} loading="lazy"
        preview={{ mask: '查看大图' }} />
    </span>
  );
}

export function TaskPictureGroup({ children }: React.PropsWithChildren) {
  return <Image.PreviewGroup><div className="task-pictures">{children}</div></Image.PreviewGroup>;
}
