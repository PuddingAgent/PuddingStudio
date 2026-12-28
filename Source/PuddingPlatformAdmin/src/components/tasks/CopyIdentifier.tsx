import React, { useEffect, useState } from 'react';
import { CheckOutlined, CopyOutlined } from '@ant-design/icons';
import { Button, Input, Popover } from 'antd';
import { formatTaskDisplayKey, type TaskKeyLike } from './taskDisplay';
import './taskIdentity.less';

// Incomplete projections must not fall back to a shortened internal id.
export function taskNumberLabel(task: TaskKeyLike) {
  const key = task.displayKey?.trim();
  if (key && /^#?\d{1,16}(?:_\d+)?$/.test(key)) return formatTaskDisplayKey(task);
  if (task.taskNumber && Number.isSafeInteger(task.taskNumber) && task.taskNumber > 0)
    return formatTaskDisplayKey({ ...task, displayKey: undefined });
  return undefined;
}

export function CopyIdentifier({
  id,
  task = false,
  displayLabel,
  technical = false,
}: {
  id: string;
  task?: boolean;
  displayLabel?: string;
  technical?: boolean;
}) {
  const [copied, setCopied] = useState(false);
  const [failed, setFailed] = useState(false);
  const value = task && !technical ? displayLabel : id;
  const label = !task ? '复制作者 ID' : technical ? '复制内部任务编号' : '点击复制 ' + value;
  useEffect(() => {
    if (!copied) return;
    const timer = window.setTimeout(() => setCopied(false), 1800);
    return () => window.clearTimeout(timer);
  }, [copied]);

  if (!value) return null;
  const copy = async () => {
    try {
      await navigator.clipboard.writeText(value);
      setFailed(false);
      setCopied(true);
    } catch {
      setFailed(true);
    }
  };
  return (
    <Popover
      open={failed}
      trigger="click"
      onOpenChange={(open) => {
        if (!open) setFailed(false);
      }}
      content={
        <div style={{ width: 'min(300px, 75vw)' }}>
          无法写入剪贴板，请选中下方编号复制。
          <Input
            readOnly
            value={value}
            onFocus={(e) => e.target.select()}
            aria-label="完整编号"
          />
          <Button type="link" onClick={copy}>
            重试复制
          </Button>
          <Button type="text" onClick={() => setFailed(false)}>
            关闭
          </Button>
        </div>
      }
    >
      <button
        type="button"
        className={task && !technical ? 'task-copy-id ps-number' : 'task-copy-id'}
        onClick={copy}
        aria-label={copied ? '已复制' : label}
        title={copied ? '已复制' : label}
      >
        <span>{value}</span>
        {copied ? (
          <CheckOutlined style={{ color: '#168557' }} />
        ) : (
          <CopyOutlined />
        )}
        <span className="task-copy-status" role="status">
          {copied && '已复制'}
        </span>
      </button>
    </Popover>
  );
}
