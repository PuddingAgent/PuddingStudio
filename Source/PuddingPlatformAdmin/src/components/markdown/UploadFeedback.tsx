import React, { createContext, useContext } from 'react';
import { imageTypes, type ImageUploadState } from './useOptimisticImageUpload';

const selectionHints = {
  unsupported: '这里仅支持图片，请重新选择。',
  size: '每次可插入 1 至 4 张 PNG、JPEG、WebP 或 GIF 图片，单张不超过 10 MB，合计不超过 20 MB。',
  limit: '已达到字数上限，请精简正文后重新选择图片。',
};
const retryHints = {
  limit: '图片链接超过字数上限，请精简正文后重试',
  upload: '图片上传失败，请检查网络或图片格式',
};

export const ImageUploads = createContext<ImageUploadState | null>(null);

export function ImagePicker({ uploads }: { uploads: ImageUploadState }) {
  return (
    <input
      type="file"
      hidden
      ref={uploads.picker}
      multiple
      accept={imageTypes.join(',')}
      disabled={uploads.disabled}
      onChange={(event) => {
        uploads.receive(event.target.files ?? []);
        event.target.value = '';
      }}
    />
  );
}

function UploadItem({
  uploads,
  src,
  thumbnail,
}: {
  uploads: ImageUploadState;
  src: string;
  thumbnail?: boolean;
}) {
  const item = uploads.items.find((file) => file.src === src);
  const failed = !item || !!item.failure;
  return (
    <span className="task-picture-note" role={failed ? 'alert' : 'status'}>
      {thumbnail && item?.url && (
        <span className="task-picture-thumb" aria-busy={!failed}>
          <img src={item.url} alt={item.file.name} />
        </span>
      )}
      {item ? (
        <span>
          {item.file.name} ·{' '}
          {item.failure ? retryHints[item.failure] : '上传中…'}
        </span>
      ) : (
        '临时图片已失效，请移除后重新插入。'
      )}
      {item?.failure && (
        <button
          type="button"
          disabled={uploads.disabled}
          onClick={() => uploads.retry(src)}
        >
          重试
        </button>
      )}
      <button
        type="button"
        disabled={uploads.disabled}
        onClick={() => uploads.remove(src)}
      >
        移除占位
      </button>
    </span>
  );
}

export function UploadThumbnail({ src }: { src: string }) {
  const uploads = useContext(ImageUploads);
  return uploads ? (
    <UploadItem uploads={uploads} src={src} thumbnail />
  ) : (
    <span>临时图片不可用</span>
  );
}

export function UploadStatus({ uploads }: { uploads: ImageUploadState }) {
  return (
    <>
      {uploads.issue && (
        <span className="task-picture-note" role="alert">
          {selectionHints[uploads.issue]}
          <button
            type="button"
            disabled={uploads.disabled}
            onClick={uploads.choose}
          >
            重新选择
          </button>
        </span>
      )}
      {[...uploads.items.map((item) => item.src), ...uploads.missing].map(
        (src) => (
          <UploadItem key={src} uploads={uploads} src={src} />
        ),
      )}
    </>
  );
}
