import { DownloadOutlined } from '@ant-design/icons';
import { UploadThumbnail } from '@/components/markdown/UploadFeedback';
import { Image } from 'antd';
import React from 'react';
import { useProtectedImage } from '@/hooks/usePrivateImage';
import { visionArtifactPath } from '@/utils/visionArtifact';
import './taskPictures.less';

const OpenPicture = React.createContext<
  React.MouseEventHandler<HTMLButtonElement> | undefined
>(undefined);

export function TaskPicture({
  workspaceId,
  src,
  alt,
}: {
  workspaceId: string;
  src?: string;
  alt?: string;
}) {
  const open = React.useContext(OpenPicture);
  const path = src && workspaceId && visionArtifactPath(src, workspaceId);
  const image = useProtectedImage(path || undefined);
  if (src?.startsWith('uploading://')) return <UploadThumbnail src={src} />;
  if (!path) return <span>仅显示当前工作区的图片</span>;
  if (image.status === 'error') {
    return (
      <button type="button" onClick={image.retry}>
        图片加载失败，点击重试
      </button>
    );
  }
  if (!image.url) return <span>图片加载中…</span>;
  const props = {
    src: image.url,
    alt: alt || '任务图片',
    onError: image.onError,
    loading: 'lazy' as const,
  };
  if (!open) return <Image {...props} preview={{ mask: '查看大图' }} />;
  return (
    <button type="button" className="task-picture" title="查看大图" onClick={open}>
      <img {...props} />
    </button>
  );
}

export function TaskPictureGroup({
  children,
  onAnnotate,
}: React.PropsWithChildren<{
  onAnnotate?: (imageUrl: string) => void;
}>) {
  // 认证下载的完成顺序可能和正文相反。打开时按正文顺序取快照，切图期间保持稳定。
  const [items, setItems] = React.useState<{ src: string; alt: string }[]>([]);
  const [current, setCurrent] = React.useState(0);
  const [visible, setVisible] = React.useState(false);
  const open = React.useCallback<React.MouseEventHandler<HTMLButtonElement>>(
    ({ currentTarget }) => {
      const group = currentTarget.closest('.task-pictures');
      if (!group) return;
      const images = Array.from(
        group.querySelectorAll<HTMLImageElement>('button.task-picture > img'),
      ).filter((img) => img.closest('.task-pictures') === group);
      const index = images.findIndex((img) => img.parentElement === currentTarget);
      if (index < 0) return;
      setItems(images.map(({ src, alt }) => ({ src, alt })));
      setCurrent(index);
      setVisible(true);
    },
    [],
  );
  return (
    <Image.PreviewGroup
      items={items}
      preview={{
        current,
        visible,
        onVisibleChange: setVisible,
        onChange: setCurrent,
        toolbarRender: (tools, { image }) => (
          <div className="task-picture-actions">
            {tools}
            <a
              href={image.url}
              download="任务图片"
              title="下载原图"
              aria-label="下载原图"
            >
              <DownloadOutlined />
            </a>
            {onAnnotate && (
              <button type="button" onClick={() => onAnnotate(image.url)}>
                批注
              </button>
            )}
          </div>
        ),
      }}
    >
      <OpenPicture.Provider value={open}>
        <div className="task-pictures">{children}</div>
      </OpenPicture.Provider>
    </Image.PreviewGroup>
  );
}
