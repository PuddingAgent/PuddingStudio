import { useLayoutEffect, useRef, useState } from 'react';
import { uploadVisionArtifact } from '@/services/domains/sessions/conversation';
import { getVisionArtifactUrl } from '@/utils/visionArtifact';

export const imageTypes = [
  'image/png',
  'image/jpeg',
  'image/webp',
  'image/gif',
];
export const isPicture = (file: File) =>
  file.type.startsWith('image/') ||
  (!file.type && /\.(png|jpe?g|webp|gif)$/i.test(file.name));

type Change = { from: number; to: number; insert: string };
type Options = {
  workspaceId: string;
  value: string;
  disabled?: boolean;
  maxLength?: number;
  onPendingUploadsChange?: (count: number) => void;
  onFileAttachment?: (file: File) => void;
  read: () => { text: string; from: number; to: number };
  apply: (changes: Change[], selectEnd: boolean) => void;
};
type Upload = {
  src: string;
  url: string;
  file: File;
  controller: AbortController;
  failure?: 'limit' | 'upload';
};
export type ImageUploadState = ReturnType<typeof useOptimisticImageUpload>;

function markers(text: string) {
  return [
    ...text.matchAll(/!\[([^\]\n]*)\]\((uploading:\/\/[a-zA-Z0-9-]+)\)/g),
  ];
}

// The queue belongs to one editor. A completion always reads the live document,
// never the text or cursor captured when the file picker opened.
export function useOptimisticImageUpload(options: Options) {
  const { workspaceId, value, disabled, maxLength = 32000 } = options;
  const latest = useRef(options);
  latest.current = options;
  const queue = useRef(new Map<string, Upload>()).current;
  const [items, setItems] = useState<Upload[]>([]);
  const [issue, setIssue] = useState<'unsupported' | 'size' | 'limit'>();
  const picker = useRef<HTMLInputElement>(null);
  const choose = () => picker.current?.click();

  function release(item: Upload) {
    item.controller.abort();
    if (item.url) URL.revokeObjectURL(item.url);
    queue.delete(item.src);
  }

  useLayoutEffect(
    () => () => {
      queue.forEach(release);
      latest.current.onPendingUploadsChange?.(0);
    },
    [queue, workspaceId],
  );

  // Deleting a marker (including undo) cancels that file only.
  const present = new Set(markers(value).map((match) => match[2]));
  const missing = [...present].filter((src) => !queue.has(src));
  useLayoutEffect(() => {
    const size = queue.size;
    queue.forEach((item) => {
      if (!present.has(item.src)) release(item);
    });
    if (size !== queue.size) setItems([...queue.values()]);
  }, [value, queue]);
  useLayoutEffect(() => {
    latest.current.onPendingUploadsChange?.(present.size);
  }, [present.size, workspaceId]);

  function replace(src: string, link?: string) {
    const { read, apply } = latest.current;
    const { text } = read();
    const changes = markers(text)
      .filter((match) => match[2] === src)
      .map((match) => ({
        from: match.index!,
        to: match.index! + match[0].length,
        insert: link
          ? '![' +
            (match[1] === '上传中...' ? '图片' : match[1]) +
            '](' +
            link +
            ')'
          : '',
      }));
    if (
      link &&
      text.length +
        changes.reduce((n, c) => n + c.insert.length - (c.to - c.from), 0) >
        maxLength
    ) {
      return false;
    }
    if (changes.length) apply(changes, false);
    const current = queue.get(src);
    if (current) release(current);
    setItems([...queue.values()]);
    return true;
  }

  async function upload(item: Upload) {
    const { signal } = item.controller;
    try {
      const { artifactId } = await uploadVisionArtifact(
        workspaceId,
        item.file,
        undefined,
        signal,
      );
      if (signal.aborted) return;
      if (!/^vision-[a-f0-9]{32}$/.test(artifactId)) throw new Error();
      if (replace(item.src, getVisionArtifactUrl(workspaceId, artifactId)))
        return;
      item.failure = 'limit';
    } catch {
      if (signal.aborted) return;
      item.failure = 'upload';
    }
    setItems([...queue.values()]);
  }

  function receive(files: ArrayLike<File>, at?: number) {
    if (disabled || !files.length) return;
    const list = Array.from(files);
    const photos = list.filter(isPicture);
    const attachments = list.filter((file) => !isPicture(file));
    setIssue(undefined);
    if (attachments.length && !options.onFileAttachment)
      setIssue('unsupported');
    attachments.forEach((file) => options.onFileAttachment?.(file));
    if (!photos.length) return;
    if (
      photos.length > 4 ||
      photos.some(
        (file) =>
          (file.type && !imageTypes.includes(file.type)) ||
          !file.size ||
          file.size > 10 * 1024 ** 2,
      ) ||
      photos.reduce((sum, file) => sum + file.size, 0) > 20 * 1024 ** 2
    ) {
      setIssue('size');
      return;
    }
    const { text, from, to } = options.read();
    const start = at ?? from;
    const end = at ?? to;
    const batch = photos.map((file) => ({
      src:
        'uploading://' + crypto.getRandomValues(new Uint32Array(4)).join('-'),
      file,
      controller: new AbortController(),
      url: '',
    }));
    const insert =
      (start && text[start - 1] !== '\n' ? '\n\n' : '') +
      batch.map((item) => '![上传中...](' + item.src + ')').join(' ') +
      (text[end] === '\n' ? '' : '\n\n');
    if (text.length + start - end + insert.length > maxLength) {
      setIssue('limit');
      return;
    }
    for (const item of batch) {
      item.url = URL.createObjectURL(item.file);
      queue.set(item.src, item);
    }
    options.apply([{ from: start, to: end, insert }], true);
    setItems([...queue.values()]);
    batch.forEach((item) => void upload(item));
  }

  function retry(src: string) {
    const item = queue.get(src);
    if (!item?.failure || disabled) return;
    item.failure = undefined;
    setItems([...queue.values()]);
    void upload(item);
  }

  return {
    items,
    issue,
    missing,
    picker,
    choose,
    receive,
    retry,
    disabled,
    pending: present.size,
    remove: (src: string) => {
      if (!disabled) replace(src);
    },
  };
}
