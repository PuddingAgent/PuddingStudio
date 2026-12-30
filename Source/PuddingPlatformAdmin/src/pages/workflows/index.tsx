import { useViewportMode } from '@/hooks/useViewportMode';
import { WorkspaceAccessGuard } from '@/components/WorkspaceAccessGuard';
import {
  buildTasksPath,
  extractRequestedTaskWorkspaceId,
  taskPanelProps,
} from '@/utils/taskNavigation';
import { buildWorkspaceChatPath } from '@/utils/workspaceNavigation';
import { history, useLocation, useParams } from '@umijs/max';
import { Spin } from 'antd';
import React from 'react';

const LazyWorkspaceTasksPanel = React.lazy(async () => {
  const mod = await import('@/pages/workspace-tasks');
  return { default: mod.WorkspaceTasksPanel };
});

/**
 * 独立全屏 Workflow & 任务工作台页面（/workflows 与 /workspace/:id/workflows）。
 * 占满可见视口，彻底摆脱居中弹窗的空间挤压与嵌套抽屉冲突，
 * 并在顶部提供「返回对话」与工作区切换入口。
 */
const WorkflowsStandalonePage: React.FC = () => {
  const mobile = useViewportMode() === 'mobile';
  const params = useParams<{ id?: string }>();
  const location = useLocation();
  const requestedWorkspaceId = extractRequestedTaskWorkspaceId(
    params.id,
    location.search,
  );
  const { initialEntry } = taskPanelProps(
    params.id,
    location.search,
    location.state,
  );

  return (
    <div
      data-testid="workflows-standalone-page"
      style={{
        width: '100%',
        height: 'var(--pudding-vvh, 100dvh)',
        overflow: 'hidden',
        display: 'flex',
        flexDirection: 'column',
        background: 'var(--pudding-chat-bg)',
        padding: mobile
          ? 'calc(6px + var(--pudding-safe-top)) calc(8px + var(--pudding-safe-right)) calc(6px + var(--pudding-safe-bottom)) calc(8px + var(--pudding-safe-left))'
          : '10px 14px 12px',
        boxSizing: 'border-box',
      }}
    >
      <WorkspaceAccessGuard
        developmentOnly
        requestedWorkspaceId={requestedWorkspaceId}
        onSelectWorkspace={(ws) => {
          history.replace(buildTasksPath(ws.workspaceId));
        }}
      >
        {({ workspace, workspaces, isReadOnly }) => (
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
              workspaceId={workspace.workspaceId}
              initialEntry={initialEntry}
              standalone
              readOnly={isReadOnly}
              workspaces={workspaces}
              onWorkspaceChange={(nextWs) => {
                history.push(buildTasksPath(nextWs));
              }}
              onBackToChat={() => {
                history.push(buildWorkspaceChatPath(workspace.workspaceId));
              }}
            />
          </React.Suspense>
        )}
      </WorkspaceAccessGuard>
    </div>
  );
};

export default WorkflowsStandalonePage;
