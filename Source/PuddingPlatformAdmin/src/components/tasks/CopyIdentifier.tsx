import React, { useEffect, useState } from 'react';
import { CheckOutlined, CopyOutlined } from '@ant-design/icons';
import { Button, Input, Popover } from 'antd';
import './taskIdentity.less';

export function CopyIdentifier({
  id,
  task = false,
}: {
  id: string;
  task?: boolean;
}) {
  const [copied, setCopied] = useState(false);
  const [failed, setFailed] = useState(false);
  const label = task ? '复制完整任务 ID' : '复制作者 ID';
  useEffect(() => {
    if (!copied) return;
    const timer = window.setTimeout(() => setCopied(false), 1800);
    return () => window.clearTimeout(timer);
  }, [copied]);

  const copy = async () => {
    try {
      await navigator.clipboard.writeText(id);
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
            value={id}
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
        className={task ? 'task-copy-id ps-number' : 'task-copy-id'}
        onClick={copy}
        aria-label={copied ? '已复制' : label}
        title={copied ? '已复制' : label}
      >
        <span>{task ? '#' + id.slice(0, 8) : id}</span>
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
