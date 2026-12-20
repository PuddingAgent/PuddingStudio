import { Alert, Button } from 'antd';
import React from 'react';
import PreviewContent from './chat/documents/PreviewContent';

// 文件路径仅在片段中传递，不把路径、内容或认证信息拼进页面请求。
// 与抽屉走相同的工作区读取和内容校验，不使用 Shell 的文档根目录。
export default function DeliverablePreviewPage() {
  const params = new URLSearchParams(window.location.hash.slice(1));
  const workspaceId = params.get('ws');
  const path = params.get('path');
  if (!workspaceId || /[/\\]|^\.{1,2}$/.test(workspaceId) || !path) {
    return (
      <Alert
        type="error"
        message="预览链接不完整，请从聊天中重新打开文件"
        action={<Button href="/admin/chat">返回聊天</Button>}
      />
    );
  }
  return (
    <main style={{ height: '100dvh' }}>
      <PreviewContent
        key={window.location.hash}
        workspaceId={workspaceId}
        target={{ path }}
      />
    </main>
  );
}
