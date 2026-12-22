import React, { useEffect, useState } from 'react';
import { Button, Modal } from 'antd';
import { errorContent } from '@/components/RecoveryMessage';
import { getAgentMessageQueue, type AgentMessageQueueItem } from '@/services/platform/api';

function CopyMessage({ text }: { text: string }) {
  const [status, setStatus] = useState('');
  return (
    <>
      <Button size="small" onClick={async () => {
        try {
          await navigator.clipboard.writeText(text);
          setStatus('已复制，请核对收件人后粘贴重发。');
        } catch {
          setStatus('复制失败，请手动选择消息原文。');
        }
      }}>复制消息原文</Button>
      <span role="status">{status}</span>
    </>
  );
}

export function deliveryFailure(text: string) {
  return errorContent('dead_letter', undefined, {
    delivery: text.trim() ? <CopyMessage text={text} /> : undefined,
  });
}

// Terminal entries are deliberately absent from the active composer queue.
// Only query the selected conversation on demand. Never replay a delivery.
export function DeliveryCheck({ workspaceId, agentId, roomId, close }: {
  workspaceId: string; agentId: string; roomId: string; close: () => void;
}) {
  const [rows, setRows] = useState<AgentMessageQueueItem[]>();
  const [failure, setFailure] = useState<React.ReactNode>();
  const [revision, reload] = useState(0);
  useEffect(() => {
    let active = true;
    setRows(undefined);
    setFailure(undefined);
    getAgentMessageQueue(workspaceId, agentId, { roomId, includeTerminal: true, limit: 200 })
      .then(snapshot => {
        if (!active) return;
        setRows(snapshot.items.filter(item => item.roomId === roomId &&
          item.workspaceId === workspaceId && (item.substate ?? item.status) === 'dead_letter'));
      })
      .catch(err => {
        if (active) setFailure(errorContent(err, '未能读取投递结果，请重试。'));
      });
    return () => { active = false; };
  }, [workspaceId, agentId, roomId, revision]);

  return (
    <Modal open title="检查未送达消息" onCancel={close}
      footer={<Button onClick={() => reload(v => v + 1)}>重新检查</Button>}>
      {failure ?? (!rows ? '正在检查投递记录…' : rows.length === 0
        ? '本次返回的会话记录中未发现停止重试的消息。' : null)}
      {rows?.map(item => (
        <section key={item.deliveryId}>
          <pre style={{ whiteSpace: 'pre-wrap', overflowWrap: 'anywhere', maxHeight: 160, overflow: 'auto' }}>
            {item.content}
          </pre>
          {deliveryFailure(item.content)}
        </section>
      ))}
      <p>仅检查当前会话，每次最多读取 200 条记录。</p>
    </Modal>
  );
}
