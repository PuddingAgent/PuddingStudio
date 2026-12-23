import React from 'react';
import type { TaskDto } from '../../workspace-tasks/types';

const Chat = React.lazy(() => process.env.NODE_ENV === 'test'
  ? Promise.resolve(require('./TaskOwnerChat') as typeof import('./TaskOwnerChat'))
  : import('./TaskOwnerChat'));

export function TaskOwnerPanel({ workspaceId, task }: { workspaceId: string; task: TaskDto }) {
  if (!task.activeAssignmentId && !task.ownerChat && !task.ownerProfile?.isReclaimed) return null;
  return (
    <React.Suspense fallback="正在加载负责人…">
      <Chat workspaceId={workspaceId} task={task} />
    </React.Suspense>
  );
}
