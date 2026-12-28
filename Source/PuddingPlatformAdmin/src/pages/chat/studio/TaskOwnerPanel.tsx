import React from 'react';
import type { TaskDto } from '../../workspace-tasks/types';

const Chat = React.lazy(() => process.env.NODE_ENV === 'test'
  ? Promise.resolve(require('./TaskOwnerChat') as typeof import('./TaskOwnerChat'))
  : import('./TaskOwnerChat'));

export interface TaskOwnerPanelProps {
  workspaceId: string;
  task: TaskDto;
  /** Expanded height for dedicated tab views (e.g. TaskRoom 「负责人对话」). */
  fullHeight?: boolean;
  /** Optional header element rendered above the embedded chat surface. */
  ownerCard?: React.ReactNode;
}

export function TaskOwnerPanel({ workspaceId, task, fullHeight, ownerCard }: TaskOwnerPanelProps) {
  if (!task.activeAssignmentId && !task.ownerChat && !task.ownerProfile?.isReclaimed && !task.executionView?.ownerReply)
    return null;
  return (
    <React.Suspense fallback="正在加载负责人…">
      <Chat workspaceId={workspaceId} task={task} fullHeight={fullHeight} ownerCard={ownerCard} />
    </React.Suspense>
  );
}
