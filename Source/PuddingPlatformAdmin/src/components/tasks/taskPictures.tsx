import { PictureOutlined } from '@ant-design/icons';
import type { TextAreaRef } from 'antd/es/input/TextArea';
import React, { useRef, useState } from 'react';
import {
  ImagePicker,
  UploadStatus,
} from '@/components/markdown/UploadFeedback';
import { useOptimisticImageUpload } from '@/components/markdown/useOptimisticImageUpload';
import './taskPictures.less';

export function usePictureQueue() {
  const [count, setCount] = useState(0);
  const pending = React.useCallback(
    (delta: number) => setCount((n) => n + delta),
    [],
  );
  return { uploading: count > 0, pending };
}

// Each editor reports its own count. Forms can have several active fields.
export function usePictureCount(pending?: (delta: number) => void) {
  const last = useRef(0);
  return React.useCallback(
    (count: number) => {
      const delta = count - last.current;
      last.current = count;
      if (delta) pending?.(delta);
    },
    [pending],
  );
}

type Options = {
  workspaceId: string;
  input: React.RefObject<TextAreaRef | null>;
  value: string;
  disabled?: boolean;
  onFile?: (file: File) => void;
  onInsert: (text: string, caret: number, end: number, focus: boolean) => void;
  pending?: (delta: number) => void;
};

// Studio's textarea keeps its invitation/selection logic until the discussion
// workspace switches to CodeMirror. Both surfaces share the same upload queue.
export function useTaskPictures({
  input,
  workspaceId,
  disabled,
  pending,
  value,
  onInsert,
  onFile,
}: Options) {
  const current = useRef(value);
  current.current = value;
  const onPendingUploadsChange = usePictureCount(pending);
  const field = () => input.current?.resizableTextArea?.textArea;
  const uploads = useOptimisticImageUpload({
    workspaceId,
    value,
    disabled,
    onPendingUploadsChange,
    onFileAttachment: onFile,
    read: () => ({
      text: current.current,
      from: field()?.selectionStart ?? 0,
      to: field()?.selectionEnd ?? 0,
    }),
    apply(changes, selectEnd) {
      const target = field();
      let start = target?.selectionStart ?? 0;
      let end = target?.selectionEnd ?? 0;
      for (const { from, to, insert } of [...changes].reverse()) {
        const map = (pos: number) =>
          pos <= from ? pos : Math.max(from, pos - to + from) + insert.length;
        start = selectEnd ? from + insert.length : map(start);
        end = selectEnd ? start : map(end);
        current.current =
          current.current.slice(0, from) + insert + current.current.slice(to);
      }
      onInsert(
        current.current,
        start,
        end,
        selectEnd || document.activeElement === target,
      );
    },
  });
  const receive = (files: FileList, event: React.SyntheticEvent) => {
    if (!files?.length) return;
    event.preventDefault();
    uploads.receive(files);
  };
  return {
    uploads,
    handlers: {
      onPaste: (event: React.ClipboardEvent<HTMLTextAreaElement>) =>
        receive(event.clipboardData.files, event),
      onDragOver: (event: React.DragEvent<HTMLTextAreaElement>) => {
        if (event.dataTransfer.types.includes('Files')) event.preventDefault();
      },
      onDrop: (event: React.DragEvent<HTMLTextAreaElement>) =>
        receive(event.dataTransfer.files, event),
    },
    button: (
      <>
        <ImagePicker uploads={uploads} />
        <button
          type="button"
          className="task-picture-add"
          aria-label="插入图片"
          title="插入图片，也可粘贴截图或拖入图片"
          disabled={disabled}
          onMouseDown={(e) => e.preventDefault()}
          onClick={uploads.choose}
        >
          <PictureOutlined />
        </button>
      </>
    ),
    status: <UploadStatus uploads={uploads} />,
  };
}
