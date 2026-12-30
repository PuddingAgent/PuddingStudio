import { CheckCircleOutlined, CloudDownloadOutlined, CommentOutlined, LogoutOutlined, PlusOutlined, ReloadOutlined } from '@ant-design/icons';
import { history, useLocation, useModel, useParams } from '@umijs/max';
import { Alert, App, Badge, Button, Flex, Menu, Select, Spin, Typography } from 'antd';
import React, { useEffect, useState } from 'react';
import ArtifactCenter from '@/components/artifact-center/ArtifactCenter';
import FeedbackList from '@/components/feedback/FeedbackList';
import FeedbackModal from '@/components/feedback/FeedbackModal';
import { useAccountActions } from '@/components/RightContent/AvatarDropdown';
import { isFeedback, needsReview } from '@/components/tasks/feedbackQueues';
import { fetchCatalog } from '@/components/tasks/taskListPagination';
import { WorkspaceAccessGuard, type WorkspaceAccessGuardContext } from '@/components/WorkspaceAccessGuard';
import type { TaskDto } from '@/contracts/tasks';
import { canDevelop, canReview, workspaceRoleFor, workspaceRoleOptions } from '@/contracts/workspaceRole';
import type { FeedbackTarget } from '@/services/artifactsApi';
import {
  buildPortalPath, buildWorkspaceChatPath, getCurrentUserCacheKey,
  rememberWorkspaceVisit, workspaceLandingPath,
} from '@/utils/workspaceNavigation';
import './portal.less';

function ProjectPortal({ workspace, workspaces }: WorkspaceAccessGuardContext) {
  const { workspaceId } = workspace;
  const role = workspaceRoleFor(workspace);
  const development = canDevelop(role);
  const { pathname, search } = useLocation();
  const { initialState } = useModel('@@initialState');
  const userId = getCurrentUserCacheKey(initialState?.currentUser);
  const { onAction } = useAccountActions();
  const downloads = /\/artifacts\/?$/.test(pathname);
  const review = !downloads && canReview(role) && new URLSearchParams(search).get('tab') === 'review';
  const active = downloads ? 'artifacts' : review ? 'review' : 'issues';
  const [draft, setDraft] = useState<FeedbackTarget | 'new'>();
  const [items, setItems] = useState<TaskDto[]>();
  const [failed, setFailed] = useState(false);
  const [revision, setRevision] = useState(0);
  const refresh = () => setRevision(n => n + 1);
  const showTasks = !downloads || role === 'qa';

  useEffect(() => {
    rememberWorkspaceVisit({ userId, workspaceId });
  }, [workspaceId, userId]);

  useEffect(() => {
    if (!showTasks) return;
    let cancelled = false;
    const cancel = () => { cancelled = true; };
    setFailed(false);
    // 按整个工作区计数，避免待复测数受首屏页数限制。
    fetchCatalog(workspaceId, { scope: 'all', sortBy: 'updatedAt', sortDir: 'desc' },
      undefined, false, () => cancelled, true)
      .then(page => {
        if (cancelled) return;
        if (page.items.length !== page.counts.all) throw new Error('Incomplete task list');
        setItems(page.items.filter(task => isFeedback(task) || (canReview(role) && needsReview(task))));
      })
      .catch(() => { if (!cancelled) setFailed(true); });
    return cancel;
  }, [workspaceId, role, revision, showTasks]);

  const reviews = items?.filter(needsReview) ?? [];
  const downloadLabel = development ? '制成品与发布' : '制成品下载';
  const navigate = (key: string) => {
    const path = buildPortalPath(workspaceId, key === 'artifacts' ? 'artifacts' : 'feedback');
    history.push(key === 'review' ? path + '?tab=review' : path);
  };

  return (
    <div className="project-portal">
      <aside>
        <div className="portal-identity">
          <strong>{development ? '项目协作' : '项目反馈与下载'}</strong>
          <Typography.Text type="secondary">{workspaceRoleOptions.find(o => o.value === role)?.label}</Typography.Text>
          <Button type="text" size="small" title="退出登录" aria-label="退出登录" icon={<LogoutOutlined />} onClick={() => onAction('logout')} />
        </div>
        <Select
          aria-label="切换工作区"
          value={workspaceId}
          style={{ width: '100%' }}
          options={workspaces.filter(w => w.isEnabled !== false && !w.isFrozen).map(w => ({
            value: w.workspaceId, label: w.name || w.workspaceId,
          }))}
          onChange={id => {
            const next = workspaces.find(w => w.workspaceId === id);
            if (next) history.push(downloads ? buildPortalPath(id, 'artifacts') : workspaceLandingPath(next));
          }}
        />
        <Menu
          mode="inline"
          inlineIndent={12}
          selectedKeys={[active]}
          onClick={({ key }) => navigate(key)}
          items={[
            { key: 'issues', icon: <CommentOutlined />, label: '问题反馈' },
            ...(canReview(role) ? [{
              key: 'review', icon: <CheckCircleOutlined />,
              label: <span>待我复测 <Badge size="small" count={reviews.length} /></span>,
            }] : []),
            { key: 'artifacts', icon: <CloudDownloadOutlined />, label: downloadLabel },
          ]}
        />
        {development && <Button onClick={() => history.push(buildWorkspaceChatPath(workspaceId))}>返回研发台</Button>}
      </aside>
      <main>
        {!downloads && (
          <Flex align="center" gap={8} wrap style={{ marginBottom: 20 }}>
            <h1>{review ? '待我复测' : '问题反馈'}</h1>
            <Button icon={<ReloadOutlined />} onClick={refresh}>刷新</Button>
            {active === 'issues' && role !== 'viewer' && (
              <Button type="primary" icon={<PlusOutlined />} onClick={() => setDraft('new')}>提交反馈 / Bug</Button>
            )}
          </Flex>
        )}
        {failed && showTasks && (
          <Alert type="warning" showIcon message="问题列表未能更新，请检查网络后重试。"
            action={<Button size="small" onClick={refresh}>重试</Button>} />
        )}
        {downloads ? (
          <ArtifactCenter workspaceId={workspaceId} workspaceRole={role} onReport={setDraft} />
        ) : items ? (
          <FeedbackList key={active} workspaceId={workspaceId} workspaceRole={role}
            mode={review ? 'review' : 'issues'} tasks={review ? reviews : items.filter(isFeedback)}
            onRefresh={refresh} />
        ) : !failed && <Spin />}
      </main>
      {draft && role !== 'viewer' && (
        <FeedbackModal workspaceId={workspaceId} workspaceRole={role} target={draft === 'new' ? undefined : draft}
          onClose={() => setDraft(undefined)}
          onSuccess={() => {
            setDraft(undefined);
            refresh();
            if (downloads) navigate('issues');
          }} />
      )}
    </div>
  );
}

export default function WorkspacePortalPage() {
  const { id } = useParams<{ id: string }>();
  return (
    <App>
      <WorkspaceAccessGuard requestedWorkspaceId={id}>
        {context => <ProjectPortal key={JSON.stringify([context.workspace.workspaceId, workspaceRoleFor(context.workspace)])} {...context} />}
      </WorkspaceAccessGuard>
    </App>
  );
}
