import { useViewportMode } from '@/hooks/useViewportMode';
// ── SessionSidebar：左侧会话列表 ────────────────────────────
import {
  ApartmentOutlined,
  ApiOutlined,
  DownOutlined,
  OrderedListOutlined,
  SearchOutlined,
  DeleteOutlined,
  EditOutlined,
  ExclamationCircleOutlined,
  FolderOpenOutlined,
  MenuFoldOutlined,
  MenuUnfoldOutlined,
  MessageOutlined,
  MoreOutlined,
  PauseCircleOutlined,
  PlayCircleOutlined,
  PlusCircleOutlined,
  PlusOutlined,
  PushpinOutlined,

  TeamOutlined,
  UserOutlined,
} from '@ant-design/icons';
import { AvatarImage } from '@/components/AvatarImage';
import {
  Badge,
  Button,
  Dropdown,
  Modal,
  Spin,
  Tooltip,
} from 'antd';
import React, { useState } from 'react';
import { useGlobalSearch } from '@/components/GlobalSearch';
import type { WorkspaceAgentDto } from '@/services/platform/api';
import { history } from '@umijs/max';
import { buildWorkspacePath } from '@/utils/workspaceNavigation';
import { useStudio } from '../studio/StudioContext';
import { getAgentName } from '../hooks/useChatState';
import { useChatStyles } from '../styles';
import AgentProfilePopover from './AgentProfilePopover';
import AgentDirectory from './AgentDirectory';
import { agentSource, calmIdentityTone, isDefaultNeutralAvatar } from './agentSource';
import type { SessionGroup } from '../types';
import type { AgentStatusChipProjection } from './agentStatus';
export type { AgentStatusChipProjection } from './agentStatus';

export type AgentContactStatusTone = 'working' | 'idle' | 'disabled';

export interface AgentContactStatus {
  label: string;
  tone: AgentContactStatusTone;
}

export function getAgentContactStatus(
  agent: WorkspaceAgentDto,
  isWorking: boolean,
): AgentContactStatus {
  if (!agent.isEnabled) return { label: '停用', tone: 'disabled' };
  if (agent.isFrozen) return { label: '冻结', tone: 'disabled' };
  if (isWorking) return { label: '工作中', tone: 'working' };
  return { label: '在线', tone: 'idle' };
}

/**
 * 智能体列表第二行的说明文案（角色视角：让用户知道「为什么找它、它最近在做什么」）。
 *
 * 取值优先级：最近进展（仅当状态投影带来非空摘要）→ 角色描述 → 兜底「主线会话」。
 * 只影响展示，不参与 agent 路由与选择逻辑；空摘要/空描述一律不渲染空洞占位。
 */
export function getAgentContactSubtitle(
  agent: WorkspaceAgentDto,
  projected: AgentStatusChipProjection | undefined,
): string {
  const name = getAgentName(agent).trim();
  const rawSummary = (projected?.summary ?? '').trim();
  const summary = rawSummary && rawSummary !== name ? rawSummary : '';
  const engine = agent.cliInstallationId ? agentSource(agent.cliDriver, agent.cliInstallationId).label + ' · 本机' : agent.preferredModelId;
  if (engine) return summary ? engine + ' · ' + summary : engine;
  if (summary) return summary;
  const description = (agent.description ?? '').trim();
  if (description && description !== name) return description;
  return '默认助手';
}

const roleNames: Record<string, string> = {
  Service: '助手', Audit: '审查', Developer: '开发', Test: '测试',
};

interface SessionSidebarProps {
  workspaceId?: string;
  isReadOnlyWorkspace?: boolean;
  sidebarOpen: boolean;
  onToggleSidebar: () => void;
  sessionsLoading: boolean;
  groups: SessionGroup[];
  selectedSessionId: string | null;
  creatingSession: boolean;
  onNewSession: () => void;
  onCreateAgent?: () => void;
  onOpenMcpShare?: () => void;
  onEditAgent?: (agent: WorkspaceAgentDto) => void;
  onAgentUpdated?: (agent: WorkspaceAgentDto) => void;
  onToggleAgentEnabled?: (agent: WorkspaceAgentDto) => void;
  onDeleteAgent?: (agent: WorkspaceAgentDto) => void;
  onSelectSession: (sid: string) => void;
  onRenameStart: (sid: string, title: string) => void;
  onArchiveSession: (sid: string) => void;
  onDeleteSession: (sid: string) => void;
  /** T-201: 会话未读计数 */
  unreadCounts?: Record<string, number>;
  agents: WorkspaceAgentDto[];
  agentId: string | undefined;
  agentLoading: boolean;
  onAgentChange: (agentId: string | undefined) => void;
  agentStatuses?: Record<string, AgentStatusChipProjection>;
  workingAgentIds?: string[];
}

const SessionSidebar: React.FC<SessionSidebarProps> = ({
  workspaceId,
  isReadOnlyWorkspace = false,
  sidebarOpen,
  onToggleSidebar,
  sessionsLoading,
  groups,
  selectedSessionId,
  creatingSession,
  onNewSession,
  onCreateAgent,
  onOpenMcpShare,
  onEditAgent,
  onAgentUpdated,
  onToggleAgentEnabled,
  onDeleteAgent,
  onSelectSession,
  onRenameStart,
  onArchiveSession,
  onDeleteSession,
  unreadCounts,
  agents: workspaceAgents,
  agentId,
  agentLoading,
  onAgentChange,
  agentStatuses = {},
  workingAgentIds = [],
}) => {
  const { styles, cx } = useChatStyles();
  const studio = useStudio();
  const mobile = useViewportMode() === 'mobile';
  const collapseMobile = () => {
    if (sidebarOpen && mobile) onToggleSidebar();
  };
  // 手机端可以在导航展开时用快捷键搜索，固定结果时让出预览区域。
  React.useLayoutEffect(() => {
    if (studio?.side && 'search' in studio.side) collapseMobile();
  }, [studio?.side]);
  const newSession = (agentId?: string) => {
    if (studio) studio.newSession(agentId);
    else {
      if (agentId) onAgentChange(agentId);
      onNewSession();
    }
    collapseMobile();
  };
  const showAgent = (id:string) => {
    setProfileOpenId(null);
    if (studio) studio.tabs.showAgent(id);
    else onAgentChange(id);
    collapseMobile();
  };
  const showSession = (session:string) => {
    if (studio?.tabs.chat.session === session) studio.tabs.activate(studio.tabs.chat);
    else onSelectSession(session);
    collapseMobile();
  };
  const openSearch = useGlobalSearch();
  const [channelsOpen, setChannelsOpen] = useState(false);
  const [historyOpen, setHistoryOpen] = useState(false);
  const [profileOpenId, setProfileOpenId] = useState<string | null>(null);
  const agents = workspaceAgents.filter(
    agent => agent.lifecycle !== 'TaskBound' && !agent.agentId.startsWith('crew.'),
  );
  const pinKey = `pudding.pinnedAgents.${workspaceId || 'default'}`;
  const [pinnedIds, setPinnedIds] = useState<string[]>(() => {
    try {
      const raw = window.localStorage.getItem(pinKey);
      const parsed = raw ? JSON.parse(raw) : [];
      return Array.isArray(parsed) ? parsed : [];
    } catch {
      return [];
    }
  });
  const togglePin = (id: string) => {
    setPinnedIds((prev) => {
      const next = prev.includes(id) ? prev.filter((item) => item !== id) : [id, ...prev];
      try { window.localStorage.setItem(pinKey, JSON.stringify(next)); } catch {}
      return next;
    });
  };
  const channelSessions = groups.flatMap((group) => group.items)
    .filter((session) => session.principalKind === 'channel');

  const confirmArchive = (sid: string, title: string) => {
    Modal.confirm({
      title: '确认归档',
      icon: <ExclamationCircleOutlined />,
      content: `归档会话「${title}」？归档后不再显示在列表中。`,
      okText: '归档',
      cancelText: '取消',
      onOk: () => onArchiveSession(sid),
    });
  };

  const confirmDelete = (sid: string, title: string) => {
    Modal.confirm({
      title: '确认删除',
      icon: <ExclamationCircleOutlined />,
      content: `删除会话「${title}」后将无法恢复。`,
      okText: '删除',
      okType: 'danger',
      cancelText: '取消',
      onOk: () => onDeleteSession(sid),
    });
  };

  return (
    <div
      className={cx(styles.sidebar, 'ps-sidebar', !sidebarOpen && 'ps-mini')}
    >
      <div className="ps-brand">
        <button type="button" className="ps-link" onClick={() => history.push(buildWorkspacePath())}>
              <svg width="30" height="30" viewBox="0 0 32 32" fill="currentColor" aria-hidden="true">
        <path d="M3.4 21.4C6.7 17 5.7 7.5 10.1 5.3 12 4.3 15.5 4.3 17.9 4.4 13.5 5.2 13.4 13.8 10.5 20.7 9.3 23.6 7.4 25.6 4.6 25.3 2.5 25.1 1.8 23.5 3.4 21.4Z"/>
        <path d="M10.1 26.6C15.8 21 14.2 6.3 20.1 5.2 22 4.8 23.2 6.7 22.3 9.5 20.4 15.5 22.2 28.4 10.1 26.6Z"/>
        <path d="M18.1 26.8C23.5 23.8 22.4 11.7 24.2 8.1 24.6 13.3 28.1 20.4 29.1 21.8 31 24.7 25.9 26.9 18.1 26.8Z"/>
      </svg>
          PuddingStudio
        </button>
        <Button type="text" icon={sidebarOpen ? <MenuFoldOutlined/> : <MenuUnfoldOutlined/>} aria-label={sidebarOpen ? '收起侧栏':'展开侧栏'} title={sidebarOpen ? '收起侧栏':'展开侧栏'} onClick={onToggleSidebar}/>
      </div>
      <div className="ps-actions">
        <div className="ps-create">
          <button
            type="button"
            disabled={isReadOnlyWorkspace}
            aria-label={studio ? '新建' : '新任务'}
            title={
              isReadOnlyWorkspace
                ? '你只能查看这个工作区，无法新建任务'
                : studio
                  ? '新建任务'
                  : '新任务'
            }
            onClick={() => { if (studio) studio.open('new'); else onNewSession(); collapseMobile(); }}
          >
            <PlusOutlined/> {studio ? '新建' : '新任务'}
          </button>
          {studio && !isReadOnlyWorkspace && <Dropdown trigger={['click']} menu={{items:[
            ...(['requirement', 'defect', 'issue', 'task'] as const).map((kind, index) => ({
              key: kind, label: ['提需求', '报缺陷', '记问题', '建任务'][index],
              onClick: () => studio.newTask(kind),
            })),
            {type: 'divider' as const},
            {key:'session', label:<span data-testid="chat-new-session">新对话</span>, icon:<MessageOutlined/>, disabled:creatingSession, onClick: () => newSession()},
            {key:'flow', label:'运行工作流', icon:<ApartmentOutlined/>, onClick:() => studio.open('launch')},
            {key:'agent', label:'新建智能体', icon:<PlusOutlined/>, onClick:onCreateAgent},
          ]}}><button type="button" aria-label="更多新建选项"><DownOutlined/></button></Dropdown>}
        </div>
        <button type="button" aria-label="全局检索" aria-keyshortcuts="Control+k Meta+k"
          title="全局检索 (Ctrl+K)" onClick={() => openSearch()}><SearchOutlined/></button>
      </div>
      {studio && <div className="ps-nav">
        <button type="button" className="ps-link" title="工作区未结束任务" aria-label="任务"
          aria-current={['tasks','detail','task-editor'].includes(studio.tabs.current.page.kind)}
          onClick={() => {studio.open('tasks'); collapseMobile();}}>
          <OrderedListOutlined/>任务<small>{studio.workspaceActiveCount ?? '—'}</small>
        </button>
        <div className="ps-goal" title="目标" ref={studio.setGoal}/>
      </div>}
      <nav className={styles.agentContactList + ' ps-contacts'} aria-label="智能体通讯录">
        <AgentDirectory
          key={workspaceId}
          workspaceId={workspaceId}
          sidebarOpen={sidebarOpen}
          readOnly={isReadOnlyWorkspace}
          onCreateAgent={onCreateAgent}
          onAgentUpdated={onAgentUpdated}
          agents={agentLoading ? [] : agents.sort((a, b) =>
            Number(pinnedIds.includes(b.agentId)) - Number(pinnedIds.includes(a.agentId)))}
          shareButton={onOpenMcpShare && (
            <Button
              type="text"
              size="small"
              icon={<ApiOutlined />}
              aria-label="MCP 共享"
              title="MCP 共享"
              onClick={onOpenMcpShare}
            >
              {sidebarOpen && 'MCP 共享'}
            </Button>
          )}
        >
          {(agent, move) => {
            const name = getAgentName(agent);
            const isSelected = agent.agentId === agentId && (!studio || (studio.tabs.current.page.kind === 'chat' && !studio.tabs.chat.session));
            const isPinned = pinnedIds.includes(agent.agentId);
            const projected = agentStatuses[agent.agentId];
            const isWorking = projected
              ? projected.status === 'running' || projected.status === 'waiting'
              : workingAgentIds.includes(agent.agentId);
            const status = getProjectedAgentContactStatus(
              agent,
              projected,
              isWorking,
            );
            const isDisabled = !agent.isEnabled || agent.isFrozen;
            const subtitle = getAgentContactSubtitle(agent, projected);
            const source = agentSource(agent.cliDriver, agent.cliInstallationId);
            const tone = agent.cliInstallationId ? source : calmIdentityTone(agent.agentId || name);
            const customAvatar = isDefaultNeutralAvatar(agent.avatarId, agent.avatarUrl) ? undefined : agent.avatarUrl || undefined;
            const contextItems = [
              {
                key: 'pin',
                icon: <PushpinOutlined />,
                label: isPinned ? '取消置顶' : '置顶',
                onClick: () => togglePin(agent.agentId),
              },
              {
                key: 'profile',
                icon: <UserOutlined />,
                label: '查看资料卡',
                onClick: () => setProfileOpenId(agent.agentId),
              },
              ...(move ? [{
                key: 'move',
                icon: <FolderOpenOutlined />,
                label: '移到目录',
                onClick: move,
              }] : []),
              ...(onEditAgent && !isReadOnlyWorkspace
                ? [{
                    key: 'edit',
                    icon: <EditOutlined />,
                    label: '修改配置',
                    onClick: () => onEditAgent(agent),
                  }]
                : []),
              ...(!isDisabled && !isReadOnlyWorkspace
                ? [{
                    key: 'new-session',
                    icon: <PlusCircleOutlined />,
                    label: '新开会话',
                    onClick: () => newSession(agent.agentId),
                  }]
                : []),
              ...(onToggleAgentEnabled && !isReadOnlyWorkspace
                ? [{
                    key: 'toggle-enable',
                    icon: agent.isEnabled ? <PauseCircleOutlined /> : <PlayCircleOutlined />,
                    label: agent.isEnabled ? '停用智能体' : '启用智能体',
                    onClick: () => onToggleAgentEnabled(agent),
                  }]
                : []),
              ...(onDeleteAgent && !isReadOnlyWorkspace
                ? [
                    { type: 'divider' as const },
                    {
                      key: 'delete',
                      icon: <DeleteOutlined />,
                      label: '删除智能体',
                      danger: true,
                      onClick: () => {
                        Modal.confirm({
                          title: `确认删除「${name}」？`,
                          icon: <ExclamationCircleOutlined />,
                          content: '删除后该智能体将从当前工作区移除，此操作无法撤销。',
                          okText: '删除',
                          okButtonProps: { danger: true },
                          cancelText: '取消',
                          onOk: () => onDeleteAgent(agent),
                        });
                      },
                    },
                  ]
                : []),
            ];
            const contact = (
              <Dropdown
                key={agent.agentId}
                trigger={['contextMenu']}
                menu={{ items: contextItems }}
              >
                <button
                  type="button"
                  className={cx(
                    styles.agentContactItem,
                    'ps-agent', isSelected && styles.agentContactItemActive,
                    isSelected && 'ps-selected',
                  )}
                  aria-label={`${name}${isSelected ? ' 当前' : ''} ${status.label}`}
                  disabled={isDisabled}
                  onClick={() => {
                    showAgent(agent.agentId);
                  }}
                >
                  <AgentProfilePopover
                    workspaceId={workspaceId}
                    agent={agent}
                    statusLabel={status.label}
                    statusTone={status.tone}
                    open={profileOpenId === agent.agentId}
                    onOpenChange={(open) => setProfileOpenId(old => open ? agent.agentId : old === agent.agentId ? null : old)}
                    onChat={() => showAgent(agent.agentId)}
                    onEdit={() => onEditAgent?.(agent)}
                    onNewSession={() => newSession(agent.agentId)}
                    onAgentUpdated={onAgentUpdated}
                  >
                    <span
                      role="presentation"
                      data-testid="agent-profile-trigger" data-presence={projected?.status || status.tone}
                      style={{ display: 'inline-flex', flexShrink: 0, cursor: 'pointer' }}
                    >
                      <AvatarImage
                        size={26}
                        src={customAvatar}
                        className={styles.agentContactAvatar}
                        style={{ background: tone.bg, color: tone.fg }}
                      >
                        {agent.avatarEmoji && agent.avatarEmoji !== '🤖'
                          ? agent.avatarEmoji
                          : (agent.cliInstallationId ? <source.Icon /> : name.charAt(0))}
                      </AvatarImage>
                    </span>
                  </AgentProfilePopover>
                  <span className={styles.agentContactBody}>
                    <span className={styles.agentContactName}>
                      {name}
                      {isPinned && (
                        <PushpinOutlined
                          style={{ marginLeft: 4, fontSize: 10, opacity: 0.5 }}
                          title="已置顶"
                        />
                      )}
                      {' '}
                      <small className={styles.agentSource}>{source.label}</small>
                    </span>
                    <span
                      className={styles.agentContactMeta + ' ps-meta'}
                      title={subtitle}
                    >
                      {roleNames[agent.role || ''] || (agent.role !== name && agent.role) || (subtitle !== name && subtitle)}
                    </span>
                  </span>
                  {status.tone === 'idle' ? (
                    <Tooltip title={status.label}>
                      <span
                        className={styles.agentStatusDotIdle}
                        aria-hidden="true"
                      />
                    </Tooltip>
                  ) : (
                    <span
                      className={cx(
                        styles.agentStatusTag,
                        styles[`agentStatusTag_${status.tone}`],
                      )}
                    >
                      {status.label}
                    </span>
                  )}
                </button>
              </Dropdown>
            );
            if (!move) return contact;
            return (
              <div key={agent.agentId} className={styles.directoryAgent}>
                {contact}
                <Dropdown trigger={['click']} menu={{ items: contextItems }}>
                  <Button type="text" size="small" aria-label={name + ' 的更多操作'} icon={<MoreOutlined />} />
                </Dropdown>
              </div>
            );
          }}
        </AgentDirectory>
        {agentLoading && (
          <div style={{ textAlign: 'center', padding: 16 }}>
            <Spin />
          </div>
        )}
        {!agentLoading && agents.length === 0 && (
          <div className={styles.sidebarEmpty}>
            {isReadOnlyWorkspace ? (
              <>
                <span>这个工作区还没有智能体，你只能查看。</span>
                <Button type="link" onClick={() => history.push(buildWorkspacePath())}>
                  切换工作区
                </Button>
              </>
            ) : (
              <Button type="link" onClick={onCreateAgent}>创建第一个智能体</Button>
            )}
          </div>
        )}
        <button type="button" className={styles.channelToggle + ' ps-sessions'} data-testid="chat-history-toggle" title="历史会话"
          onClick={() => { if (!sidebarOpen) onToggleSidebar(); setHistoryOpen(open => !sidebarOpen || !open); }} aria-label={historyOpen ? '隐藏历史会话' : '查看历史会话'} aria-expanded={historyOpen}>
          <MessageOutlined/> 历史会话 <span>{historyOpen ? '▴' : '▾'}</span>
        </button>
        <button type="button" className={styles.channelToggle + ' ps-sessions'} aria-label="渠道会话" title="渠道会话" aria-expanded={channelsOpen} onClick={() => { if (!sidebarOpen) onToggleSidebar(); setChannelsOpen(open => !sidebarOpen || !open); }}>
          <TeamOutlined /> 渠道会话 <span>{channelSessions.length} {channelsOpen ? '▴' : '▾'}</span>
        </button>
        {sidebarOpen && channelsOpen && channelSessions.length === 0 && (
          <div className={styles.sidebarEmptyInline}><TeamOutlined /><span>收到渠道消息后显示在这里</span></div>
        )}
        {sidebarOpen && channelsOpen && channelSessions.map((session) => (
          <button key={session.sessionId} type="button"
            className={cx(styles.agentContactItem, session.sessionId === selectedSessionId && styles.agentContactItemActive)}
            onClick={() => {
              showSession(session.sessionId);
            }} aria-pressed={session.sessionId === selectedSessionId}
            title={`${session.title}\n${session.principalId || ''}`}>
            <TeamOutlined />
            <span className={styles.agentContactBody}>
              <span className={styles.agentContactName}>{session.title}</span>
              <span className={styles.agentContactMeta}>{agents.find((agent) => agent.agentId === session.agentInstanceId)?.displayName || agents.find((agent) => agent.agentId === session.agentInstanceId)?.name || '智能体'} · 查看消息与执行过程</span>
            </span>
            {!!unreadCounts?.[session.sessionId] && <Badge count={unreadCounts[session.sessionId]} />}
          </button>
        ))}
      </nav>
      {sidebarOpen && historyOpen && (
        <section className={styles.sessionDetailArea} aria-label="会话细节">
          <div className={styles.sessionDetailHeader}>
            <span>最近会话</span>
            <MessageOutlined />
          </div>
          <div className={styles.sessionList}>
            {sessionsLoading && (
              <div style={{ textAlign: 'center', padding: 16 }}>
                <Spin />
              </div>
            )}
            {!sessionsLoading && groups.length === 0 && (
              <div className={styles.sidebarEmpty}>
                {isReadOnlyWorkspace ? (
                  <span>暂无历史会话</span>
                ) : (
                  <Button type="link" onClick={() => newSession()}>还没有会话，开始新对话</Button>
                )}
              </div>
            )}
            {groups.map((g) => {
              const isArchived = g.label.includes('归档');
              return (
                <React.Fragment key={g.label}>
                  <div className={styles.groupLabel}>{g.label}</div>
                  {g.items.map((s) => {
                    const unread = unreadCounts?.[s.sessionId];
                    const itemNode = (
                      <div
                        className={cx(
                          styles.sessionItem,
                          s.sessionId === selectedSessionId &&
                            styles.sessionItemActive,
                          isArchived && styles.sessionItemArchived,
                        )}
                        onClick={() => showSession(s.sessionId)}
                        data-testid={`chat-session-${s.sessionId}`}
                      >
                        <MessageOutlined
                          style={{ fontSize: 14, flexShrink: 0 }}
                        />
                        <span className={styles.sessionTitle}>{s.title}</span>
                      </div>
                    );
                    const wrapped =
                      unread && unread > 0 ? (
                        <Badge
                          key={s.sessionId}
                          count={unread}
                          size="small"
                          offset={[-4, 4]}
                        >
                          {itemNode}
                        </Badge>
                      ) : (
                        itemNode
                      );
                    if (isReadOnlyWorkspace) {
                      return <React.Fragment key={s.sessionId}>{wrapped}</React.Fragment>;
                    }
                    return (
                      <Dropdown
                        key={s.sessionId}
                        trigger={['contextMenu']}
                        menu={{
                          items: [
                            {
                              key: 'rename',
                              icon: <EditOutlined />,
                              label: '重命名',
                              onClick: () =>
                                onRenameStart(s.sessionId, s.title),
                            },
                            {
                              key: 'archive',
                              icon: <FolderOpenOutlined />,
                              label: '归档',
                              onClick: () =>
                                confirmArchive(s.sessionId, s.title),
                            },
                            { type: 'divider' },
                            {
                              key: 'delete',
                              icon: <DeleteOutlined />,
                              label: '删除',
                              danger: true,
                              onClick: () =>
                                confirmDelete(s.sessionId, s.title),
                            },
                          ],
                        }}
                      >
                        {wrapped}
                      </Dropdown>
                    );
                  })}
                </React.Fragment>
              );
            })}
          </div>
        </section>
      )}
      {studio && <div className="ps-bottom" ref={studio.setFooter}/>}
    </div>
  );
};

export default SessionSidebar;

function getProjectedAgentContactStatus(
  agent: WorkspaceAgentDto,
  projected: AgentStatusChipProjection | undefined,
  isWorking: boolean,
): AgentContactStatus {
  if (!agent.isEnabled || agent.isFrozen || !projected)
    return getAgentContactStatus(agent, isWorking);
  if (projected.status === 'failed') return { label: '异常', tone: 'disabled' };
  if (projected.status === 'offline')
    return { label: '离线', tone: 'disabled' };
  return getAgentContactStatus(agent, isWorking);
}
