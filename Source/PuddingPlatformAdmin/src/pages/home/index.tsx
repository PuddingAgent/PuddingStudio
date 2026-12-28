import { errorContent } from '@/components/RecoveryMessage';
import {
  AppstoreOutlined,
  ArrowRightOutlined,
  BugOutlined,
  CheckCircleOutlined,
  CommentOutlined,
  HomeOutlined,
  LogoutOutlined,
  ReloadOutlined,
  TeamOutlined,
  ThunderboltOutlined,
} from '@ant-design/icons';
import { Helmet, history, useLocation, useModel } from '@umijs/max';
import { Alert, Button, Skeleton, Space, Tag } from 'antd';
import React from 'react';
import { useViewportMode } from '@/hooks/useViewportMode';
import { outLogin } from '@/services/ant-design-pro/api';
import {
  listWorkspaces,
  type WorkspaceWithPermDto,
} from '@/services/platform/api';
import {
  buildChatPath,
  buildWorkspacePath,
  clearRecentWorkspaceVisit,
  getCurrentUserCacheKey,
  getWorkspaceAccessLevelColor,
  getWorkspaceAccessLevelLabel,
  parseWorkspaceRouteContext,
  readRecentWorkspaceVisit,
  resolveDefaultWorkspace,
  resolveWorkspaceEntryPath,
} from '@/utils/workspaceNavigation';
import Settings from '../../../config/defaultSettings';
import { TaskShortcuts } from './TaskShortcuts';
import { useCoreReadiness } from './useCoreReadiness';
import { useHomeStyles } from './styles';
import { createHomeWorkspaceSummary, getHomeGreeting } from './viewModel';

const HomeContent: React.FC = () => {
  const mobile = useViewportMode() === 'mobile';
  const core = useCoreReadiness();
  const { styles } = useHomeStyles();
  const { initialState, setInitialState } = useModel('@@initialState');
  const currentUser = initialState?.currentUser;
  const currentUserId = getCurrentUserCacheKey(currentUser);
  const [workspaces, setWorkspaces] = React.useState<WorkspaceWithPermDto[]>(
    [],
  );
  const [loading, setLoading] = React.useState(true);
  const [error, setError] = React.useState<string>();
  const [reloadKey, setReloadKey] = React.useState(0);

  React.useEffect(() => {
    let active = true;
    setLoading(true);
    setError(undefined);

    listWorkspaces()
      .then((result) => {
        if (active) setWorkspaces(result);
      })
      .catch((reason: unknown) => {
        if (active)
          setError(
            reason instanceof Error && reason.message ? reason.message : '工作区加载失败',
          );
      })
      .finally(() => {
        if (active) setLoading(false);
      });

    return () => {
      active = false;
    };
  }, [reloadKey]);

  const summary = React.useMemo(
    () => createHomeWorkspaceSummary(workspaces),
    [workspaces],
  );
  const availableWorkspaces = React.useMemo(
    () =>
      workspaces.filter(
        (workspace) => workspace.isEnabled && !workspace.isFrozen,
      ),
    [workspaces],
  );
  const displayName =
    currentUser?.name ||
    currentUser?.userid ||
    'Pudding 用户';
  const greeting = getHomeGreeting(new Date().getHours());
  const defaultWorkspaceId = resolveDefaultWorkspace(availableWorkspaces);
  const defaultWorkspace = availableWorkspaces.find(w => w.workspaceId === defaultWorkspaceId);
  const chatPath = defaultWorkspaceId
    ? buildChatPath({ workspaceId: defaultWorkspaceId })
    : '/welcome';

  const enterWorkbench = () => {
    if (workspaces.length === 0) {
      history.push('/welcome');
      return;
    }

    history.push(
      resolveWorkspaceEntryPath(
        workspaces,
        readRecentWorkspaceVisit(currentUserId),
      ),
    );
  };

  const handleSwitchAccount = async () => {
    try {
      await outLogin();
    } catch {
      // 忽略登出异常
    }
    localStorage.removeItem('pudding_token');
    clearRecentWorkspaceVisit();
    setInitialState?.((prev) => ({ ...prev, currentUser: undefined }));
    history.push('/user/login');
  };

  const stats = [
    {
      label: '工作区',
      value: loading || error ? '—' : summary.total,
      icon: <AppstoreOutlined />,
    },
    {
      label: '可用工作区',
      value: loading || error ? '—' : summary.available,
      icon: <CheckCircleOutlined />,
    },
    {
      label: '协作团队',
      value: loading || error ? '—' : summary.teamCount,
      icon: <TeamOutlined />,
    },
  ];
  // 手机上方的状态面板已经展示了实时状态。
  if (!mobile) {
    stats.push({ label: 'Core 状态', value: core.label, icon: <ThunderboltOutlined /> });
  }

  const quickEntries = [
    {
      title: '开始对话',
      description: '与默认工作区中的智能体协作。',
      icon: <CommentOutlined />,
      path: chatPath,
    },
    {
      title: '工作区',
      description: '管理智能体、团队和工作区设置。',
      icon: <AppstoreOutlined />,
      path: buildWorkspacePath(),
    },
    {
      title: '模型服务',
      description: '管理 DeepSeek 与其他模型资源。',
      icon: <ThunderboltOutlined />,
      path: '/llm-resource-pool',
    },
    {
      title: '系统诊断',
      description: '检查 Core、运行时与任务状态。',
      icon: <BugOutlined />,
      path: '/diagnostics/overview',
    },
  ];

  return (
    <main className={styles.page} data-testid="pudding-home">
      <Helmet>
        <title>首页 - {Settings.title}</title>
      </Helmet>

      <section className={styles.hero} aria-labelledby="home-title">
        <div>
          <div className={styles.eyebrow}>
            <HomeOutlined />
            Pudding Workbench
          </div>
          <h1 id="home-title" className={styles.heroTitle}>
            {greeting}，{displayName}
          </h1>
          <p className={styles.heroDescription}>
            从这里继续最近的工作，或者让 Pudding
            帮你开启一次新的对话、任务与自动化流程。
          </p>
          <div className={styles.heroActions}>
            <Button
              type="primary"
              size="large"
              icon={<ArrowRightOutlined />}
              onClick={enterWorkbench}
            >
              进入工作台
            </Button>
            <Button
              size="large"
              icon={<CommentOutlined />}
              onClick={() => history.push(chatPath)}
            >
              开始新对话
            </Button>
          </div>
        </div>

        <section className={styles.statusPanel} aria-label="Pudding 运行状态">
          <div>
            <div className={styles.statusLine}>
              <span className={styles.statusDot} style={{ color: core.color }} />
              <span role="status">Pudding Core · {core.label}</span>
              <Button
                type="text"
                size="small"
                aria-label="重新检查 Core 状态"
                icon={<ReloadOutlined />}
                disabled={core.checking}
                onClick={core.refresh}
              />
            </div>
            <div className={styles.statusCaption}>{core.caption}</div>
          </div>
          <TaskShortcuts
            key={defaultWorkspaceId}
            workspaceId={defaultWorkspaceId}
            name={defaultWorkspace?.name}
            loading={loading}
          />
        </section>
      </section>

      <section className={styles.statsGrid} aria-label="工作台概览">
        {stats.map((item) => (
          <div className={styles.statCard} key={item.label}>
            <span className={styles.statIcon}>{item.icon}</span>
            <div>
              <div className={styles.statValue}>{item.value}</div>
              <div className={styles.statLabel}>{item.label}</div>
            </div>
          </div>
        ))}
      </section>

      {error && (
        <Alert
          style={{ marginTop: 14 }}
          type="warning"
          showIcon
          message="部分首页信息暂时不可用"
          description={errorContent(error)}
          action={
            <Button
              size="small"
              icon={<ReloadOutlined />}
              onClick={() => setReloadKey((value) => value + 1)}
            >
              重试
            </Button>
          }
        />
      )}

      <div className={styles.contentGrid}>
        <section
          className={styles.section}
          aria-labelledby="recent-workspaces-title"
        >
          <div className={styles.sectionHeader}>
            <div>
              <h2 id="recent-workspaces-title" className={styles.sectionTitle}>
                继续工作
              </h2>
              <p className={styles.sectionDescription}>
                选择工作区，继续与智能体对话。
              </p>
            </div>
            <Button
              type="text"
              onClick={() => history.push(buildWorkspacePath())}
            >
              查看全部
            </Button>
          </div>

          {loading ? (
            <Skeleton active paragraph={{ rows: 4 }} title={false} />
          ) : error ? (
            <div className={styles.emptyState}>无法读取工作区，请重试。</div>
          ) : availableWorkspaces.length > 0 ? (
            <div className={styles.workspaceList}>
              {availableWorkspaces.slice(0, 4).map((workspace) => (
                <button
                  type="button"
                  className={styles.workspaceRow}
                  key={workspace.workspaceId}
                  onClick={() =>
                    history.push(buildChatPath({ workspaceId: workspace.workspaceId }))
                  }
                >
                  <span>
                    <span className={styles.workspaceTitleLine}>
                      <span className={styles.workspaceTitle}>
                        {workspace.name}
                      </span>
                      {workspace.workspaceId === 'default' && (
                        <Tag color="purple">默认</Tag>
                      )}
                      {workspace.currentUserAccessLevel && (
                        <Tag
                          color={getWorkspaceAccessLevelColor(
                            workspace.currentUserAccessLevel,
                          )}
                        >
                          {getWorkspaceAccessLevelLabel(
                            workspace.currentUserAccessLevel,
                          )}
                        </Tag>
                      )}
                    </span>
                    <span className={styles.workspaceMeta}>
                      {workspace.teamName} · {workspace.memberCount} 位成员
                      {workspace.description
                        ? ` · ${workspace.description}`
                        : ''}
                    </span>
                  </span>
                  <ArrowRightOutlined className={styles.workspaceArrow} />
                </button>
              ))}
            </div>
          ) : workspaces.length === 0 ? (
            <div className={styles.emptyState} data-testid="home-zero-workspace-empty">
              <div style={{ fontWeight: 600, marginBottom: 6 }}>
                当前账号（{displayName}）暂无可用的工作空间
              </div>
              <div style={{ marginBottom: 12 }}>
                请联系管理员将您加入对应团队或授予工作空间成员权限。
              </div>
              <Space wrap>
                <Button
                  size="small"
                  type="primary"
                  icon={<ReloadOutlined />}
                  onClick={() => setReloadKey((value) => value + 1)}
                >
                  刷新权限
                </Button>
                <Button
                  size="small"
                  icon={<LogoutOutlined />}
                  onClick={() => void handleSwitchAccount()}
                >
                  切换账号 / 退出登录
                </Button>
              </Space>
            </div>
          ) : (
            <div className={styles.emptyState}>
              暂无可用工作区。请先创建或启用一个工作区。
            </div>
          )}
        </section>

        <section className={styles.section} aria-labelledby="quick-start-title">
          <div className={styles.sectionHeader}>
            <div>
              <h2 id="quick-start-title" className={styles.sectionTitle}>
                快速开始
              </h2>
              <p className={styles.sectionDescription}>常用能力集中在这里。</p>
            </div>
          </div>
          <div className={styles.quickGrid}>
            {quickEntries.map((entry) => (
              <button
                type="button"
                className={styles.quickEntry}
                key={entry.title}
                onClick={() => history.push(entry.path)}
              >
                <span className={styles.quickIcon}>{entry.icon}</span>
                <span>
                  <span className={styles.quickTitle}>{entry.title}</span>
                  <span className={styles.quickDescription}>
                    {entry.description}
                  </span>
                </span>
              </button>
            ))}
          </div>
        </section>
      </div>
    </main>
  );
};

const Home: React.FC = () => {
  const { initialState } = useModel('@@initialState');
  const { search } = useLocation();
  const requested = parseWorkspaceRouteContext(search).workspaceId;
  React.useEffect(() => {
    if (requested) history.replace(`/welcome?workspaceId=${encodeURIComponent(requested)}`);
  }, [requested]);
  if (requested) return null;
  return <HomeContent key={getCurrentUserCacheKey(initialState?.currentUser)} />;
};

export default Home;
