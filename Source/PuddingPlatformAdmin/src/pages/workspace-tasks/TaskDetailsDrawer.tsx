import React, { useLayoutEffect } from 'react';
import { Button, Space } from 'antd';
import { ResponsiveModal as Modal } from '@/components/ResponsiveOverlay';
import { Skeleton } from '@/components/FeedbackStates';
import type { InboxReview } from '@/components/tasks/useTaskInbox';
import type { WorkspaceAgentDto } from '@/services/platform/api';
import { StudioProvider, useStudio } from '../chat/studio/StudioContext';
import type { RoomStudio, TaskRoomHost } from '../chat/studio/TaskRoomHeader';
import { openRequest } from '../chat/studio/TaskInbox';
import type { TaskDto } from './types';
import '../chat/studio/workspace.less';
import { TaskEditorDrawer } from './TaskEditorDrawer';
import { StudioSubtasks } from './Subtasks';
import { TaskChecklist, TaskConversion } from './TaskReviewTools';
import { TaskConflictDetails } from './TaskConflicts';

const taskTools = { TaskEditorDrawer, StudioSubtasks, TaskChecklist, TaskConversion, TaskConflictDetails };

const StudioTasks = process.env.NODE_ENV === 'test'
  ? require('../chat/studio/StudioTasks').default as typeof import('../chat/studio/StudioTasks').default
  : React.lazy(() => import('../chat/studio/StudioTasks'));

export interface TaskDetailsDrawerProps extends TaskRoomHost {
  readOnly?: boolean;
  open: boolean;
  workspaceId: string;
  task: TaskDto | null;
  review?: InboxReview;
  onRelated?: (task: TaskDto) => void;
  navigate?: (delta: -1 | 1) => void;
  agents?: WorkspaceAgentDto[];
  onClose: () => void;
  /** 状态流转成功后回调（携带 updateTask 返回的最新 TaskDto，供父层刷新列与选中态）。 */
  onChanged: (task: TaskDto) => void;
}

// Give a standalone modal its own tab and drafts. The parent still owns selection and live updates.
function ModalRoom({ task, review, onClose, onRelated, onChanged, ...host }: TaskDetailsDrawerProps & { task: TaskDto }) {
  const studio = useStudio();
  useLayoutEffect(() => {
    if (!studio) return;
    if (review) openRequest(studio, { taskId: task.taskId, title: task.title, version: review.version }, review);
    else studio.open('details', task);
  }, [task.taskId, review]);

  if (studio?.view?.panel !== 'details') return null;
  const room: RoomStudio = {
    ...studio,
    detailHost: host,
    view: { ...studio.view, task },
    remember: onChanged,
    open(panel, related, nodeId, runId) {
      if (panel === 'tasks') return onClose();
      if (panel === 'details' && related && onRelated && related.taskId !== task.taskId)
        return onRelated(related);
      studio.open(panel, related, nodeId, runId);
    },
  };
  return <StudioTasks studio={room} tools={taskTools} />;
}

export function TaskDetailsDrawer(props: TaskDetailsDrawerProps) {
  const { open, task, workspaceId, readOnly, agents, navigate, onClose } = props;
  if (!open || !task) return null;
  return (
    <Modal
      open
      onCancel={onClose}
      footer={null}
      centered
      destroyOnHidden
      width="min(1040px, 94vw)"
      aria-label="任务详情"
      classNames={{ body: 'ps-task-pane' }}
      styles={{ body: { maxHeight: '78dvh', overflowY: 'auto', paddingTop: 8 } }}
      title={
        <Space size={8} wrap style={{ paddingRight: 28 }}>
          任务详情
          {navigate && <>
            <Button size="small" onClick={() => navigate(-1)}>↑ 上一单</Button>
            <Button size="small" onClick={() => navigate(1)}>↓ 下一单</Button>
          </>}
        </Space>
      }
    >
      <React.Suspense fallback={<Skeleton label="正在加载任务详情" />}>
        <StudioProvider taskTools={taskTools} key={JSON.stringify([workspaceId, task.taskId])}
          workspaceId={workspaceId} agents={agents ?? []} readOnly={readOnly}
          sessionId={null} loading={false} onCreateWorkspace={onClose}>
          <ModalRoom {...props} task={task} />
        </StudioProvider>
      </React.Suspense>
    </Modal>
  );
}

export default TaskDetailsDrawer;