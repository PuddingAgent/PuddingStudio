import { history, useLocation, useParams } from '@umijs/max';
import { buildTasksPath, taskPanelProps } from '@/utils/taskNavigation';
import { buildWorkspaceChatPath } from '@/utils/workspaceNavigation';
import { Spin } from 'antd';
import React, { useEffect, useState } from 'react';
import {
  listWorkspaces,
  type WorkspaceWithPermDto,
} from '@/services/platform/api';

const LazyWorkspaceTasksPanel = React.lazy(async () => {
  const mod = await import('@/pages/workspace-tasks');
  return { default: mod.WorkspaceTasksPanel };
});

/**
 * 独立全屏 Workflow & 任务工作台页面（/workflows 与 /workspace/:id/workflows）。
 * 占满整个视口（100vw × 100vh），彻底摆脱居中弹窗的空间挤压与嵌套抽屉冲突，
 * 并在顶部提供「返回对话」与工作区切换入口。
 */
const WorkflowsStandalonePage: React.FC = () => {
  const params = useParams<{ id?: string }>();
  const location = useLocation();
  const panel = taskPanelProps(params.id, location.search, location.state);
  const [workspaces, setWorkspaces] = useState<WorkspaceWithPermDto[]>([]);

  useEffect(() => {
    let active = true;
    listWorkspaces()
      .then((list) => {
        if (active) setWorkspaces(list);
      })
      .catch(() => {
        if (active) setWorkspaces([]);
      });
    return () => {
      active = false;
    };
  }, []);

  return (
    <div
      data-testid="workflows-standalone-page"
      style={{
        width: '100vw',
        height: '100vh',
        overflow: 'hidden',
        display: 'flex',
        flexDirection: 'column',
        background: 'var(--pudding-chat-bg)',
        padding: '10px 14px 12px',
        boxSizing: 'border-box',
      }}
    >
      <React.Suspense
        fallback={
          <div
            style={{
              flex: 1,
              display: 'flex',
              alignItems: 'center',
              justifyContent: 'center',
            }}
          >
            <Spin size="large" />
            <span role="status">正在加载任务与工作流…</span>
          </div>
        }
      >
        <LazyWorkspaceTasksPanel
          {...panel}
          standalone
          workspaces={workspaces}
          onWorkspaceChange={(nextWs) => {
            history.push(buildTasksPath(nextWs));
          }}
          onBackToChat={() => {
            history.push(buildWorkspaceChatPath(panel.workspaceId));
          }}
        />
      </React.Suspense>
    </div>
  );
};

export default WorkflowsStandalonePage;
