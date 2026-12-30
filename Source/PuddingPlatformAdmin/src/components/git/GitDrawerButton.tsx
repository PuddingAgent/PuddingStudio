import { BranchesOutlined, ExpandOutlined } from '@ant-design/icons';
import { Button } from 'antd';
import { ResponsiveDrawer as Drawer } from '../ResponsiveOverlay';
import React, { Suspense, useContext, useState } from 'react';
import type { ConsoleProps } from './GitConsoleTypes';
import { GitNavigationContext } from './GitNavigation';
import { GitListSkeleton } from './GitRead';
import type { Target } from './gitApi';

export type GitButtonProps = {
  workspaceId: string;
  task?: Target;
  getRoot?: () => string | undefined;
  readOnly?: boolean;
  agentName?: (id: string) => string;
};

export function GitDrawerButton({
  View,
  workspaceId,
  task,
  getRoot,
  readOnly,
  agentName,
}: GitButtonProps & { View: React.ComponentType<ConsoleProps> }) {
  // Capture the task revision on click. Board updates must not retarget an open review.
  const [opened, setOpened] = useState<{
    workspaceId: string;
    task?: Target;
    rootId?: string;
  }>();
  const navigation = useContext(GitNavigationContext);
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
          title={opened.task ? '查看改动' : 'Git 仓库'}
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
          <Suspense fallback={<GitListSkeleton />}>
            <View
              {...opened}
              readOnly={readOnly}
              agentName={agentName}
              onPopOut={
                navigation
                  ? (target) => {
                      setOpened(undefined);
                      navigation.open(target);
                    }
                  : undefined
              }
            />
          </Suspense>
        </Drawer>
      )}
    </>
  );
}
