import { useViewportMode } from '@/hooks/useViewportMode';
import { ResponsiveDrawer } from '@/components/ResponsiveOverlay';
import { ConfirmationCard } from '@/components/tasks/ConfirmationCard';
import React, { useState } from 'react';
import { Alert, App, Button, Popover, Space, Spin } from 'antd';
import { getTask } from '@/services/platform/api';
import type { InboxRequest, InboxReview, InboxRow, useTaskInbox } from '@/components/tasks/useTaskInbox';
import type { TaskDto } from './types';

// Personal requests are already grouped by task. They are independent of catalog filters.
export function TaskInboxSummary({ workspaceId, inbox, onOpen, onShowBoard, customContent }: {
  customContent?: React.ReactNode;
  workspaceId: string;
  inbox: ReturnType<typeof useTaskInbox>;
  onOpen: (task: TaskDto, review: InboxReview) => void;
  onShowBoard: () => void;
}) {
  const mobile = useViewportMode() === 'mobile';
  const { message } = App.useApp();
  const [visible, setVisible] = useState(false);
  const [loading, setLoading] = useState<string>();
  const open = async (row: InboxRow, request: InboxRequest) => {
    if (loading) return;
    setLoading(row.taskId);
    try {
      const task = await getTask(workspaceId, row.taskId);
      if (task.workspaceId !== workspaceId || task.taskId !== row.taskId || task.version !== row.version) {
        inbox.retry();
        message.warning('任务已更新，请重新核对待处理事项。');
        return;
      }
      setVisible(false);
      onOpen(task, { ...request, workspace: workspaceId, version: row.version });
    } catch {
      message.error('暂时无法打开任务，请重试');
    } finally {
      setLoading(undefined);
    }
  };
  const content = customContent ?? (
    <>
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
        <ConfirmationCard key={row.taskId} workspace={workspaceId} row={row}
          complete={inbox.complete && !loading} open={request => void open(row, request)} refresh={inbox.retry} />
      ))}
    </>
  );
  if (mobile) {
    return (
      <>
        <Button type="text" size="small" aria-expanded={visible} onClick={() => setVisible(true)}>
          待我确认 {inbox.count}
        </Button>
        <ResponsiveDrawer title="待我确认" open={visible} onClose={() => setVisible(false)}>
          {content}
        </ResponsiveDrawer>
      </>
    );
  }
  return (
    <Popover trigger="click" open={visible} onOpenChange={setVisible} placement="bottom"
      content={<Space direction="vertical" style={{ maxHeight: '65vh', overflow: 'auto', width: 'min(540px, 80vw)' }}>
        {content}
      </Space>}>
      <Button type="text" size="small">待我确认 {inbox.count}</Button>
    </Popover>
  );
}
