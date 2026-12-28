import { BranchesOutlined, ExpandOutlined } from '@ant-design/icons';
import { Button, Drawer, Spin } from 'antd';
import React, { lazy, Suspense, useState } from 'react';
import type { Target } from './gitApi';

export const GitView = lazy(() =>
  process.env.NODE_ENV === 'test'
    ? Promise.resolve(require('./GitView') as typeof import('./GitView'))
    : import('./GitView'),
);

type Props = {
  workspaceId: string;
  task?: Target;
  getRoot?: () => string | undefined;
  readOnly?: boolean;
  agentName?: (id: string) => string;
};

export function GitButton({
  workspaceId,
  task,
  getRoot,
  readOnly,
  agentName,
}: Props) {
  // Capture the task revision on click. Board updates must not retarget an open review.
  const [opened, setOpened] = useState<{
    workspaceId: string;
    task?: Target;
    rootId?: string;
  }>();
  if (!workspaceId) return null;
  const active =
    opened &&
    opened.workspaceId === workspaceId &&
    opened.task?.taskId === task?.taskId;
  return (
    <>
      <Button
        size="small"
        type={task ? 'link' : 'text'}
        aria-label={task ? '查看改动' : '在大窗口查看仓库'}
        title={task ? undefined : '在大窗口查看仓库'}
        icon={task ? <BranchesOutlined /> : <ExpandOutlined />}
        onClick={(event) => {
          event.stopPropagation();
          setOpened({ workspaceId, task, rootId: getRoot?.() });
        }}
      >
        {task && '查看改动'}
      </Button>
      {active && (
        <Drawer
          open
          width="min(1240px, 96vw)"
          title={opened.task ? '查看改动' : 'Git 仓库 · 只读'}
          onClose={(event) => {
            event.stopPropagation();
            setOpened(undefined);
          }}
          drawerRender={(panel) => (
            <div
              style={{ height: '100%' }}
              onClick={(event) => event.stopPropagation()}
            >
              {panel}
            </div>
          )}
        >
          <Suspense fallback={<Spin aria-label="正在打开仓库" />}>
            <GitView {...opened} readOnly={readOnly} agentName={agentName} />
          </Suspense>
        </Drawer>
      )}
    </>
  );
}
