import { CheckOutlined, CopyOutlined } from '@ant-design/icons';
import { App, Button, Space } from 'antd';
import React, { useEffect, useState } from 'react';

async function copyText(text: string): Promise<boolean> {
  if (typeof navigator !== 'undefined' && navigator.clipboard?.writeText) {
    try {
      await navigator.clipboard.writeText(text);
      return true;
    } catch {
      // Fallback below
    }
  }
  if (typeof document === 'undefined') return false;
  const textarea = document.createElement('textarea');
  textarea.value = text;
  textarea.setAttribute('readonly', 'true');
  textarea.style.position = 'fixed';
  textarea.style.opacity = '0';
  document.body.appendChild(textarea);
  textarea.select();
  try {
    return document.execCommand('copy');
  } catch {
    return false;
  } finally {
    document.body.removeChild(textarea);
  }
}

export function NodeCommand({ command, label = '复制命令', testId }: {
  command: string;
  label?: string;
  testId?: string;
}) {
  const { message } = App.useApp();
  const [copied, setCopied] = useState(false);

  useEffect(() => {
    if (!copied) return;
    const timer = window.setTimeout(() => setCopied(false), 2500);
    return () => window.clearTimeout(timer);
  }, [copied]);

  async function copy() {
    if (await copyText(command)) setCopied(true);
    else message.warning('自动复制未成功，请手动选中下方内容复制。');
  }

  return (
    <Space direction="vertical" style={{ width: '100%' }}>
      <Button
        size="small"
        icon={copied ? <CheckOutlined /> : <CopyOutlined />}
        onClick={() => void copy()}
      >
        {copied ? '已复制' : label}
      </Button>
      <pre
        data-testid={testId}
        style={{
          margin: 0, padding: 12, borderRadius: 8,
          background: 'var(--ant-color-fill-alter, rgba(128, 128, 128, 0.1))',
          whiteSpace: 'pre-wrap', overflowWrap: 'anywhere', fontSize: 13,
        }}
      >
        {command}
      </pre>
    </Space>
  );
}
