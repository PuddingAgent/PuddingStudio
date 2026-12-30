import { PictureOutlined } from '@ant-design/icons';
import { Input } from 'antd';
import type { TextAreaRef } from 'antd/es/input/TextArea';
import React, { useEffect, useRef, useState } from 'react';
import { uploadVisionArtifact } from '@/services/domains/sessions/conversation';
import { getVisionArtifactUrl } from '@/utils/visionArtifact';
import './taskPictures.less';

export function usePictureQueue() {
  const [count, setCount] = useState(0);
  const pending = React.useCallback((delta: number) => setCount(n => n + delta), []);
  return { uploading: count > 0, pending };
}

type Options = {
  workspaceId: string;
  input: React.RefObject<TextAreaRef | null>;
  value: string;
  disabled?: boolean;
  onFile?: (file: File) => void;
  onInsert: (text: string, caret: number) => void;
  pending?: (delta: number) => void;
};

const accepted = ['image/png', 'image/jpeg', 'image/webp', 'image/gif'];
const isPicture = (file: File) => file.type.startsWith('image/') ||
  (!file.type && /\.(png|jpe?g|webp|gif)$/i.test(file.name));

export function useTaskPictures(options: Options) {
  const { input, workspaceId, disabled, pending } = options;
  const latest = useRef(options);
  latest.current = options;
  const picker = useRef<HTMLInputElement>(null);
  const active = useRef<AbortController | null>(null);
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState('');
  const [retry, setRetry] = useState<File[]>([]);

  useEffect(() => {
    setFailure('');
    setRetry([]);
    setBusy(false);
    return () => active.current?.abort();
  }, [workspaceId]);

  async function insert(files: File[]) {
    if (!files.length || disabled || active.current) return;
    setRetry([]);
    if (files.length > 4 || files.some(file => (!accepted.includes(file.type) && !(!file.type && isPicture(file))) || !file.size || file.size > 10 * 1024 ** 2) ||
        files.reduce((n, f) => n + f.size, 0) > 20 * 1024 ** 2) {
      setFailure('每次可插入 1 至 4 张 PNG、JPEG、WebP 或 GIF 图片，单张不超过 10 MB，合计不超过 20 MB。');
      return;
    }
    const field = input.current?.resizableTextArea?.textArea;
    if (!field) return;
    const { selectionStart, selectionEnd, value } = field;
    const request = new AbortController();
    active.current = request;
    setFailure('');
    setBusy(true);
    pending?.(1);
    try {
      const links: string[] = [];
      for (const file of files) {
        const { artifactId } = await uploadVisionArtifact(workspaceId, file, undefined, request.signal);
        if (request.signal.aborted) return;
        if (!/^vision-[a-f0-9]{32}$/.test(artifactId)) throw new Error();
        links.push('![图片](' + getVisionArtifactUrl(workspaceId, artifactId) + ')');
      }
      if (latest.current.value !== value || latest.current.workspaceId !== workspaceId || latest.current.disabled) {
        setFailure('编辑内容已变化，请重新选择插图位置。');
        setRetry(files);
        return;
      }
      const before = value.slice(0, selectionStart);
      const after = value.slice(selectionEnd);
      const inserted = (before && !before.endsWith('\n') ? '\n\n' : '') +
        links.join(' ') + (after.startsWith('\n') ? '' : '\n\n');
      latest.current.onInsert(before + inserted + after, before.length + inserted.length);
    } catch {
      if (!request.signal.aborted) {
        setFailure('图片上传失败，请检查图片格式和网络连接。');
        setRetry(files);
      }
    } finally {
      if (active.current === request) active.current = null;
      if (!request.signal.aborted) setBusy(false);
      pending?.(-1);
    }
  }

  function receive(files: FileList, event: React.SyntheticEvent) {
    if (!files?.length) return;
    const list = Array.from(files);
    const photos = list.filter(isPicture);
    if (!photos.length && !options.onFile) return;
    event.preventDefault();
    if (busy || disabled) return;
    const attachment = list.find(file => !isPicture(file));
    if (attachment) options.onFile?.(attachment);
    void insert(photos);
  }

  const handlers = {
    onPaste: (event: React.ClipboardEvent<HTMLTextAreaElement>) => receive(event.clipboardData.files, event),
    onDragOver: (event: React.DragEvent<HTMLTextAreaElement>) => {
      if (event.dataTransfer.types.includes('Files')) event.preventDefault();
    },
    onDrop: (event: React.DragEvent<HTMLTextAreaElement>) => {
      if (event.dataTransfer.files.length) event.preventDefault();
      receive(event.dataTransfer.files, event);
    },
    readOnly: busy,
  };

  const choose = () => picker.current?.click();
  const button = (
    <>
      <input type="file" hidden ref={picker} multiple accept={accepted.join(',')}
        onChange={e => { void insert(Array.from(e.target.files || [])); e.target.value = ''; }} />
      <button type="button" className="task-picture-add" aria-label="插入图片" title="插入图片，也可粘贴截图或拖入图片"
        disabled={disabled || busy} onMouseDown={e => e.preventDefault()} onClick={choose}>
        <PictureOutlined />
      </button>
    </>
  );
  const status = busy ? (
    <span className="task-picture-note" role="status">正在上传图片…</span>
  ) : failure ? (
    <span className="task-picture-note" role="alert">
      {failure}
      {retry.length > 0 && <button type="button" onClick={() => void insert(retry)}>重试</button>}
      <button type="button" onClick={choose}>重新选择</button>
    </span>
  ) : null;

  return { handlers, button, status, busy };
}

export function TaskPictureField({
  workspaceId, pending, value = '', onChange, ...props
}: Omit<React.ComponentProps<typeof Input.TextArea>, 'value' | 'onChange'> & {
  workspaceId: string;
  pending: (delta: number) => void;
  value?: string;
  onChange?: (value: string) => void;
}) {
  const input = useRef<TextAreaRef>(null);
  const pictures = useTaskPictures({
    input, workspaceId, pending, value, disabled: props.disabled,
    onInsert(text, caret) {
      onChange?.(text);
      requestAnimationFrame(() => {
        const field = input.current?.resizableTextArea?.textArea;
        field?.focus();
        field?.setSelectionRange(caret, caret);
      });
    },
  });
  return (
    <div style={{ display: props.style?.display }}>
      <Input.TextArea {...props} {...pictures.handlers} ref={input} value={value} onChange={e => onChange?.(e.target.value)} />
      <div className="task-picture-tools">
        {pictures.button}
        {pictures.status || <span>可粘贴截图或拖入图片</span>}
      </div>
    </div>
  );
}
