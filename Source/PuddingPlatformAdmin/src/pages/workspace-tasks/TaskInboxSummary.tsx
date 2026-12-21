import React, { useState } from 'react';
import { Alert, App, Button, Popover, Space, Spin } from 'antd';
import { getTask } from '@/services/platform/api';
import type { InboxRow, useTaskInbox } from '@/components/tasks/useTaskInbox';
import type { TaskDto } from './types';

// Personal requests are already grouped by task. They are independent of catalog filters.
export function TaskInboxSummary({ workspaceId, inbox, onOpen, onShowBoard }: {
  workspaceId: string;
  inbox: ReturnType<typeof useTaskInbox>;
  onOpen: (task: TaskDto) => void;
  onShowBoard: () => void;
}) {
  const { message } = App.useApp();
  const [visible, setVisible] = useState(false);
  const [loading, setLoading] = useState<string>();
  const open = async (row: InboxRow) => {
    if (loading) return;
    setLoading(row.taskId);
    try {
      const task = await getTask(workspaceId, row.taskId);
      if (task.version !== row.version) {
        inbox.retry();
        message.warning('任务已更新，请重新核对待处理事项。');
        return;
      }
      setVisible(false);
      onOpen(task);
    } catch {
      message.error('暂时无法打开任务，请重试');
    } finally {
      setLoading(undefined);
    }
  };
  return (
    <Popover trigger="click" open={visible} onOpenChange={setVisible} placement="bottom"
      content={
        <Space direction="vertical" style={{ maxHeight: '50vh', overflow: 'auto', width: 'min(360px, 80vw)' }}>
          {!inbox.complete && (inbox.failed ? (
            <Alert type="warning" message="待处理事项未能完整同步，请刷新核对。"
              action={<Button onClick={inbox.retry}>重试</Button>} />
          ) : <Spin aria-label="正在同步待处理事项" />)}
          {inbox.complete && !inbox.rows.length && (
            <Button type="link" onClick={() => { setVisible(false); onShowBoard(); }}>
              当前无需你处理，查看任务看板
            </Button>
          )}
          {inbox.rows.map(row => (
            <div key={row.taskId}>
              <Button type="link" size="small" loading={loading === row.taskId}
                style={{ whiteSpace: 'normal', height: 'auto', textAlign: 'left' }}
                onClick={() => void open(row)}>{row.title}</Button>
              {row.requests.map((req, i) => <div key={i}>{req.reason}</div>)}
            </div>
          ))}
        </Space>
      }>
      <Button type="text" size="small">待我处理 {inbox.count}</Button>
    </Popover>
  );
}
