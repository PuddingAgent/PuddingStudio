import { PictureOutlined, ReloadOutlined } from '@ant-design/icons';
import { Alert, Button, Select, Space, Upload, message } from 'antd';
import React, { useEffect, useState } from 'react';
import { type FeedbackTarget, loadFeedbackTargets } from '@/services/artifactsApi';
import type { TaskDto } from '@/contracts/tasks';
import { taskPosts } from '../tasks/taskPosts';

function targetKey(target: FeedbackTarget) {
  return JSON.stringify([target.foundInReleaseId, target.foundInArtifactId]);
}

export function VersionPicker({
  workspaceId, releaseOnly, value, onChange,
}: {
  workspaceId: string;
  releaseOnly?: boolean;
  value?: FeedbackTarget;
  onChange?: (target?: FeedbackTarget) => void;
}) {
  const [items, setItems] = useState<FeedbackTarget[]>([]);
  const [status, setStatus] = useState<'loading' | 'error' | 'ready'>('loading');
  const [revision, retry] = React.useReducer((n) => n + 1, 0);
  useEffect(() => {
    let live = true;
    setStatus('loading');
    loadFeedbackTargets(workspaceId).then(
      targets => {
        if (!live) return;
        setItems(targets);
        setStatus('ready');
      },
      () => live && setStatus('error'),
    );
    return () => { live = false; };
  }, [workspaceId, revision]);

  const seen = new Set<string>();
  const choices = (value ? [value, ...items] : items).filter(item => {
    const key = releaseOnly ? item.foundInReleaseId : targetKey(item);
    if (!key || seen.has(key)) return false;
    seen.add(key);
    return true;
  });
  return (
    <Space.Compact block>
      <Select
        aria-label={releaseOnly ? '修复版本' : '发现版本'}
        allowClear showSearch optionFilterProp="label" style={{ flex: 1, minWidth: 0 }}
        loading={status === 'loading'}
        placeholder={releaseOnly ? '选择复测通过的版本（可选）' : '选择版本或制成品（可选）'}
        options={choices.map(item => ({ label: item.label, value: targetKey(item) }))}
        value={value && targetKey(value)}
        onChange={key => onChange?.(choices.find(item => targetKey(item) === key))}
        notFoundContent={<Button type="link" onClick={retry}>未找到匹配的版本，重新加载</Button>}
      />
      {(status === 'error' || (status === 'ready' && !choices.length)) &&
        <Button icon={<ReloadOutlined />} onClick={retry}>
          {status === 'error' ? '获取失败，重试' : '暂无版本，刷新'}
        </Button>}
    </Space.Compact>
  );
}

export function useScreenshotPicker(busy: boolean) {
  const [file, setFile] = useState<File>();
  function select(image: File) {
    if (!/^image\/(png|jpeg|webp|gif)$/i.test(image.type) || !image.size || image.size > 8 * 1024 ** 2) {
      message.warning('请选择不超过 8 MB 的 PNG、JPEG、WebP 或 GIF 图片。');
      return;
    }
    setFile(image);
  }

  return {
    file, clear: () => setFile(undefined),
    onPaste(event: React.ClipboardEvent) {
      const image = Array.from(event.clipboardData.files).find(item => item.type.startsWith('image/'));
      if (image && !busy) {
        event.preventDefault();
        select(image);
      }
    },
    field: (
      <Upload
        accept="image/png,image/jpeg,image/webp,image/gif"
        disabled={busy}
        maxCount={1}
        fileList={file ? [{ uid: 'screenshot', name: file.name }] : []}
        onRemove={() => setFile(undefined)}
        beforeUpload={image => { select(image); return false; }}
      >
        <Button disabled={busy} icon={<PictureOutlined />}>{file ? '更换截图' : '选择或粘贴截图'}</Button>
      </Upload>
    ),
  };
}

// 保存业务结果后才附图。图片上传失败时只重试讨论附件，不重复创建单据或提交复测。
export function useScreenshot(workspaceId: string, onDone: () => void) {
  const [saved, setSaved] = useState<TaskDto>();
  const [busy, setBusy] = useState(false);
  const [failed, setFailed] = useState(false);
  const picker = useScreenshotPicker(busy);
  const { file } = picker;
  async function submit(save: () => Promise<TaskDto>, caption: string, success: (task: TaskDto) => string) {
    if (busy) return;
    setBusy(true);
    setFailed(false);
    try {
      const task = saved ?? await save();
      setSaved(task);
      if (file) await taskPosts(workspaceId, task.taskId).publish({ file, content: caption });
      message.success(success(task));
    } catch {
      setFailed(true);
      return;
    } finally {
      setBusy(false);
    }
    onDone();
  }
  return {
    busy, saved, submit,
    ...picker,
    saveAlert: failed && (
      <Alert type="error" showIcon message={saved
        ? '内容已保存，截图未上传。可重试上传，或关闭后在讨论中补充。'
        : '未能保存。请检查网络后重试，若单据有变化请刷新后再操作。'} />
    ),
  };
}
