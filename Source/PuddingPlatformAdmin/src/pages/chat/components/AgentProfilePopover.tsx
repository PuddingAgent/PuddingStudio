import {
  CameraOutlined,
  CheckCircleOutlined,
  ClockCircleOutlined,
  CloseCircleOutlined,
  DownOutlined,
  EditOutlined,
  PlusCircleOutlined,
  ReloadOutlined,
  SyncOutlined,
} from '@ant-design/icons';
import { Button, Dropdown, Input, Popover, Space, Tag } from 'antd';
import * as React from 'react';
import { useCallback, useState } from 'react';
import {
  updateWorkspaceAgent,
  type WorkspaceAgentDto,
} from '@/services/platform/api';
import { getAgentName } from '../hooks/useChatState';
import {
  isAgyDriver,
  toAgentQuotaSummary,
  useCliQuota,
} from '../hooks/useCliQuota';
import { ManagementGrantSwitch, useManagementGrant } from './ManagementGrantSwitch';
import AgentAvatarPicker from './AgentAvatarPicker';
import {
  formatQuotaLimitValue,
  formatQuotaResetTime,
  resolveAgyQuotaGroups,
} from './CliQuotaIndicator';
import { ProfileAvatar } from './ProfileAvatar';
import { agentSource } from './agentSource';
import { useStudio } from '../studio/StudioContext';
import { progress, type Tone } from '../studio/taskProgress';

interface AgentProfilePopoverProps {
  workspaceId?: string;
  agent: WorkspaceAgentDto;
  statusLabel: string;
  statusTone: 'working' | 'idle' | 'disabled';
  open?: boolean;
  onOpenChange?: (open: boolean) => void;
  onChat: () => void;
  onEdit: () => void;
  onNewSession?: () => void;
  canManageGrant?: boolean;
  onAgentUpdated?: (agent: WorkspaceAgentDto) => void;
  children: React.ReactNode;
}

const MAX_TASKS = 3;
/** 系统初始化写入的默认文案，对用户没有信息量，按「未填写」处理。 */
const DEFAULT_DESCRIPTION = '首次初始化创建的默认助手';

const LABEL_STYLE: React.CSSProperties = {
  color: 'var(--pudding-chat-text-muted, #6b7280)',
  fontSize: 12,
  lineHeight: '20px',
  whiteSpace: 'nowrap',
};
const VALUE_STYLE: React.CSSProperties = {
  color: 'var(--pudding-chat-text)',
  fontSize: 13,
  lineHeight: '20px',
  minWidth: 0,
};
const ELLIPSIS: React.CSSProperties = {
  overflow: 'hidden',
  textOverflow: 'ellipsis',
  whiteSpace: 'nowrap',
};

const TONE_ICON: Record<Tone, { icon: React.ReactNode; color: string; text: string }> = {
  running: { icon: <SyncOutlined spin />, color: 'var(--pudding-status-info, #1677ff)', text: '进行中' },
  waiting: { icon: <ClockCircleOutlined />, color: 'var(--pudding-status-waiting, #f59e0b)', text: '等待处理' },
  failed: { icon: <CloseCircleOutlined />, color: 'var(--pudding-status-error, #ef4444)', text: '需要关注' },
  done: { icon: <CheckCircleOutlined />, color: 'var(--pudding-status-success, #22c55e)', text: '已结束' },
  idle: { icon: <ClockCircleOutlined />, color: 'var(--pudding-chat-text-muted, #9ca3af)', text: '未开始' },
};

export function formatRelative(iso?: string, now = Date.now()): string {
  const ms = iso ? Date.parse(iso) : NaN;
  if (Number.isNaN(ms)) return '';
  const sec = Math.max(0, Math.floor((now - ms) / 1000));
  if (sec < 60) return '刚刚';
  if (sec < 3600) return `${Math.floor(sec / 60)} 分钟前`;
  if (sec < 86400) return `${Math.floor(sec / 3600)} 小时前`;
  if (sec < 86400 * 30) return `${Math.floor(sec / 86400)} 天前`;
  return new Date(ms).toLocaleDateString();
}

const AgentProfilePopover: React.FC<AgentProfilePopoverProps> = ({
  workspaceId,
  agent,
  statusLabel,
  statusTone,
  open,
  onOpenChange,
  onChat,
  onEdit,
  onNewSession,
  canManageGrant,
  onAgentUpdated,
  children,
}) => {
  const grant = useManagementGrant(workspaceId, agent, onAgentUpdated, canManageGrant);
  const [pickerOpen, setPickerOpen] = useState(false);
  const [avatarActive, setAvatarActive] = useState(false);
  const [descEditing, setDescEditing] = useState(false);
  const [descDraft, setDescDraft] = useState('');
  const [descSaving, setDescSaving] = useState(false);
  const [descError, setDescError] = useState('');
  const studio = useStudio();
  const agentTasks =
    open && studio
      ? studio.tasks
          .filter((task) => task.preferredAgentId === agent.agentId && task.status !== 'Archived')
          .sort((a, b) => Date.parse(b.updatedAtUtc) - Date.parse(a.updatedAtUtc))
          .map((task) => ({
            task,
            info: progress(task, studio.snapshots.find((run) => run.taskId === task.taskId)),
          }))
      : [];
  const recentTasks = agentTasks.slice(0, MAX_TASKS);
  const currentTask = agentTasks.find((t) => t.info.tone === 'running');
  const name = getAgentName(agent);
  const source = agentSource(agent.cliDriver, agent.cliInstallationId);
  const isCli = !!(agent.cliInstallationId || agent.cliDriver);
  const engineLabel = isCli
    ? agent.cliModelId || `跟随${source.label}默认模型`
    : agent.preferredModelId || '尚未选择';

  const isAgyAgent = isAgyDriver(agent.cliDriver);
  const initialCliQuota =
    agent.quota?.kind === 'cli_quota' && agent.quota.isAvailable
      ? agent.quota
      : undefined;
  const {
    groups: quotaGroups,
    queriedAtUtc: quotaQueriedAt,
    errorText: quotaError,
    loading: quotaLoading,
    refresh: refreshQuota,
} = useCliQuota(isAgyAgent ? 'agy' : undefined, isAgyAgent && !!open, {
    initialGroups: initialCliQuota?.groups,
    initialQueriedAtUtc: initialCliQuota?.queriedAtUtc,
    enablePolling: false,
});
  const resolvedQuotaGroups = isAgyAgent
    ? resolveAgyQuotaGroups(quotaGroups)
    : [];
  const handleRefreshQuota = useCallback(async () => {
    const dto = await refreshQuota(true);
    if (dto && onAgentUpdated) {
      onAgentUpdated({
        ...agent,
        quota: toAgentQuotaSummary(dto),
      });
    }
  }, [agent, onAgentUpdated, refreshQuota]);
  const rawDescription = agent.description?.trim();
  const description = rawDescription && rawDescription !== DEFAULT_DESCRIPTION ? rawDescription : '';
  const canChat = agent.isEnabled && !agent.isFrozen;
  const close = () => {
    setDescEditing(false);
    setDescError('');
    onOpenChange?.(false);
  };
  const edit = () => {
    close();
    onEdit();
  };
  const startDescriptionEdit = () => {
    setDescDraft(description);
    setDescError('');
    setDescEditing(true);
  };
  const cancelDescriptionEdit = () => {
    if (descSaving) return;
    setDescEditing(false);
    setDescError('');
  };
  const saveDescription = async () => {
    if (!workspaceId || descSaving) return;
    setDescSaving(true);
    setDescError('');
    try {
      const updated = await updateWorkspaceAgent(workspaceId, agent.agentId, {
        name: getAgentName(agent),
        description: descDraft.trim(),
        isEnabled: agent.isEnabled,
        // PUT 会整份覆盖 manifest：这些 Smart 角色模型字段服务端不回退到旧值，必须原样带回。
        explorerModel: agent.explorerModel,
        researcherModel: agent.researcherModel,
        plannerModel: agent.plannerModel,
        reviewerModel: agent.reviewerModel,
        developerModel: agent.developerModel,
        deployerModel: agent.deployerModel,
        testerModel: agent.testerModel,
      });
      onAgentUpdated?.(updated);
      setDescEditing(false);
    } catch (err) {
      const msg = (err as { response?: { data?: { message?: string } } })
        ?.response?.data?.message;
      setDescError(msg || '保存失败，请重试');
    } finally {
      setDescSaving(false);
    }
  };

  const statusColor =
    statusTone === 'idle'
      ? 'var(--pudding-status-success, #22c55e)'
      : statusTone === 'working'
        ? 'var(--pudding-status-waiting, #f59e0b)'
        : 'var(--pudding-chat-text-muted, #9ca3af)';

  const content = (
    <div
      style={{ width: 336, maxWidth: '100%' }}
      onClick={(e) => e.stopPropagation()}
      onKeyDown={(e) => {
        if (e.key === 'Escape') {
          e.stopPropagation();
          close();
        }
      }}
    >
      {/* 身份区 */}
      <div style={{ display: 'flex', alignItems: 'center', gap: 12 }}>
          <button
            type="button"
            disabled={!workspaceId}
            aria-label="更换头像"
            title={workspaceId ? '更换头像' : undefined}
            onClick={() => {
              setPickerOpen(true);
              close();
            }}
            onMouseEnter={() => setAvatarActive(true)}
            onMouseLeave={() => setAvatarActive(false)}
            onFocus={() => setAvatarActive(true)}
            onBlur={() => setAvatarActive(false)}
            style={{
              border: 0,
              padding: 0,
              background: 'transparent',
              borderRadius: '50%',
              position: 'relative',
              cursor: workspaceId ? 'pointer' : 'default',
              flexShrink: 0,
            }}
          >
            <ProfileAvatar agent={agent} size={52} />
            {workspaceId && (
              <span
                aria-hidden
                style={{
                  position: 'absolute',
                  inset: 0,
                  borderRadius: '50%',
                  background: 'rgba(0,0,0,0.38)',
                  color: '#fff',
                  fontSize: 16,
                  display: 'flex',
                  alignItems: 'center',
                  justifyContent: 'center',
                  opacity: avatarActive ? 1 : 0,
                  transition: 'opacity .15s',
                }}
              >
                <CameraOutlined />
              </span>
            )}
          </button>
        <div style={{ minWidth: 0, flex: 1 }}>
          <div style={{ display: 'flex', alignItems: 'center', gap: 6 }}>
            <span
              style={{
                ...ELLIPSIS,
                fontSize: 15,
                fontWeight: 600,
                color: 'var(--pudding-chat-text)',
              }}
              title={name}
            >
              {name}
            </span>
            {grant.managementGrant && (
              <Tag color="blue" style={{ margin: 0, flexShrink: 0 }}>管理</Tag>
            )}
            <Tag
              title={`类型：通过 ${source.label} 接入的 Agent`}
              style={{ margin: 0, fontSize: 10, lineHeight: '16px', padding: '0 5px', flexShrink: 0 }}
            >
              {source.label}
            </Tag>
          </div>
          <div
            style={{
              marginTop: 4,
              fontSize: 12,
              color: 'var(--pudding-chat-text-muted, #6b7280)',
              display: 'flex',
              alignItems: 'center',
              gap: 6,
              minWidth: 0,
            }}
          >
            <span
              style={{ width: 7, height: 7, borderRadius: '50%', background: statusColor, flexShrink: 0 }}
            />
            <span style={{ flexShrink: 0 }}>{statusLabel}</span>
            {currentTask && (
              <span style={ELLIPSIS} title={currentTask.task.title}>
                · {currentTask.task.title}
              </span>
            )}
          </div>
        </div>
      </div>


      {isAgyAgent && (
        <div
          data-testid="agent-profile-quota"
          style={{
            marginTop: 10,
            paddingTop: 10,
            borderTop: '1px solid var(--pudding-chat-border, #e5e7eb)',
            fontSize: 12,
          }}
        >
          <div
            style={{
              display: 'flex',
              alignItems: 'center',
              justifyContent: 'space-between',
              marginBottom: 6,
            }}
          >
            <span
              style={{
                fontWeight: 600,
                color: 'var(--pudding-chat-text)',
              }}
            >
              额度
            </span>
            <Button
              type="link"
              size="small"
              icon={<ReloadOutlined />}
              loading={quotaLoading}
              aria-label="刷新额度"
              style={{ padding: 0, height: 'auto', fontSize: 12 }}
              onClick={() => {
                void handleRefreshQuota();
              }}
            >
              刷新
            </Button>
          </div>
          <div style={{ display: 'flex', flexDirection: 'column', gap: 8 }}>
            {resolvedQuotaGroups.map((group) => {
              const weeklyReset =
                group.weekly && !group.weekly.isDisabled
                  ? formatQuotaResetTime(group.weekly.resetAtUtc)
                  : undefined;
              const fiveHourReset =
                group.fiveHour && !group.fiveHour.isDisabled
                  ? formatQuotaResetTime(group.fiveHour.resetAtUtc)
                  : undefined;
              return (
                <div
                  key={group.groupName}
                  style={{
                    display: 'flex',
                    flexDirection: 'column',
                    gap: 2,
                  }}
                >
                  <div
                    style={{
                      color: 'var(--pudding-chat-text)',
                      fontWeight: 500,
                    }}
                  >
                    {group.groupName}
                  </div>
                  <div
                    style={{
                      display: 'flex',
                      justifyContent: 'space-between',
                      gap: 8,
                      color: 'var(--pudding-chat-text-subtle)',
                    }}
                  >
                    <span>周额度</span>
                    <span
                      style={{
                        color:
                          group.weekly &&
                          !group.weekly.isDisabled &&
                          group.weekly.remainingPercent === 0
                            ? 'var(--pudding-status-error, #ef4444)'
                            : 'var(--pudding-chat-text)',
                        textAlign: 'right',
                      }}
                      title={group.weekly?.resetAtUtc ?? undefined}
                    >
                      {formatQuotaLimitValue(group.weekly)}
                      {weeklyReset ? ` · 重置 ${weeklyReset}` : ''}
                    </span>
                  </div>
                  <div
                    style={{
                      display: 'flex',
                      justifyContent: 'space-between',
                      gap: 8,
                      color: 'var(--pudding-chat-text-subtle)',
                    }}
                  >
                    <span>5h 额度</span>
                    <span
                      style={{
                        color:
                          group.fiveHour?.isDisabled
                            ? 'var(--pudding-chat-text-subtle)'
                            : group.fiveHour?.remainingPercent === 0
                              ? 'var(--pudding-status-error, #ef4444)'
                              : 'var(--pudding-chat-text)',
                        textAlign: 'right',
                      }}
                      title={group.fiveHour?.resetAtUtc ?? undefined}
                    >
                      {formatQuotaLimitValue(group.fiveHour)}
                      {fiveHourReset ? ` · 重置 ${fiveHourReset}` : ''}
                    </span>
                  </div>
                </div>
              );
            })}
          </div>
          {quotaError && (!quotaGroups || quotaGroups.length === 0) && (
            <div
              style={{
                marginTop: 6,
                fontSize: 11,
                color: 'var(--pudding-status-error, #ef4444)',
              }}
            >
              {quotaError}，请点击刷新重试
            </div>
          )}
          {quotaQueriedAt && quotaGroups && quotaGroups.length > 0 && (
            <div
              style={{
                marginTop: 6,
                fontSize: 11,
                color: 'var(--pudding-chat-text-subtle)',
              }}
            >
              更新于 {formatQuotaResetTime(quotaQueriedAt) ?? quotaQueriedAt}
            </div>
          )}
        </div>
      )}

      {/* 详情区：统一「标签列 + 内容列」，不再使用分隔线 */}
      <div
        style={{
          display: 'grid',
          gridTemplateColumns: '64px minmax(0, 1fr)',
          columnGap: 10,
          rowGap: 10,
          marginTop: 16,
        }}
      >
        <span style={LABEL_STYLE}>对话模型</span>
        <div style={VALUE_STYLE}>
            <Button
              size="small"
              title="点击切换模型"
              onClick={edit}
              style={{ maxWidth: '100%', display: 'inline-flex', alignItems: 'center', gap: 4 }}
            >
              <span style={ELLIPSIS}>{engineLabel}</span>
              <DownOutlined style={{ fontSize: 10 }} />
            </Button>
        </div>

        <span style={LABEL_STYLE}>职责描述</span>
        <div style={VALUE_STYLE}>
          {descEditing ? (
            <div style={{ display: 'flex', flexDirection: 'column', gap: 6 }}>
              <Input.TextArea
                aria-label="职责描述"
                autoFocus
                autoSize={{ minRows: 2, maxRows: 4 }}
                maxLength={500}
                value={descDraft}
                disabled={descSaving}
                onChange={(e) => setDescDraft(e.target.value)}
              />
              {descError && (
                <span role="alert" style={{ color: 'var(--pudding-status-error, #ef4444)', fontSize: 12 }}>
                  {descError}
                </span>
              )}
              <div style={{ display: 'flex', justifyContent: 'flex-end', gap: 6 }}>
                <Button size="small" disabled={descSaving} onClick={cancelDescriptionEdit}>
                  取消
                </Button>
                <Button
                  size="small"
                  type="primary"
                  loading={descSaving}
                  disabled={grant.managementGrantLoading}
                  onClick={() => {
                    void saveDescription();
                  }}
                >
                  保存
                </Button>
              </div>
            </div>
          ) : (
            <div style={{ display: 'flex', alignItems: 'flex-start', gap: 4 }}>
              {description ? (
                <div
                  title={description}
                  style={{
                    lineHeight: 1.5,
                    display: '-webkit-box',
                    WebkitLineClamp: 2,
                    WebkitBoxOrient: 'vertical',
                    overflow: 'hidden',
                    wordBreak: 'break-word',
                    flex: 1,
                    minWidth: 0,
                  }}
                >
                  {description}
                </div>
              ) : (
                <Button
                  type="link"
                  size="small"
                  onClick={edit}
                  style={{ padding: 0, height: 20, fontSize: 13, flex: 1, minWidth: 0, textAlign: 'left' }}
                >
                  暂无职责描述，点击添加
                </Button>
              )}
              {workspaceId && (
                <Button
                  type="text"
                  size="small"
                  aria-label="编辑职责描述"
                  title="编辑职责描述"
                  icon={<EditOutlined />}
                  style={{ padding: 0, width: 20, height: 20, minWidth: 20, flexShrink: 0 }}
                  onClick={startDescriptionEdit}
                />
              )}
            </div>
          )}
        </div>

        {grant.managementGrant !== undefined && (
          <>
            <span style={LABEL_STYLE}>管理权限</span>
            <div style={VALUE_STYLE}>
              <ManagementGrantSwitch {...grant} disabled={descSaving} />
              <div style={{ ...LABEL_STYLE, whiteSpace: 'normal', marginTop: 2 }}>
                {grant.managementGrant
                  ? '可管理看板任务，组建和回收任务团队。'
                  : '开启后可管理看板任务，组建和回收任务团队。'}
              </div>
            </div>
          </>
        )}

        <span style={LABEL_STYLE}>近期任务</span>
        <div style={{ ...VALUE_STYLE, display: 'flex', flexDirection: 'column', gap: 2 }}>
          {recentTasks.length === 0 && (
            <span style={{ color: 'var(--pudding-chat-text-muted, #6b7280)' }}>暂无任务</span>
          )}
          {recentTasks.map(({ task, info }) => {
            const meta = TONE_ICON[info.tone];
            return (
              <Button
                key={task.taskId}
                type="text"
                size="small"
                block
                title={`${task.title}\n${info.label} · ${formatRelative(task.updatedAtUtc)}`}
                style={{
                  display: 'flex',
                  alignItems: 'center',
                  gap: 6,
                  height: 24,
                  paddingInline: 4,
                  marginInline: -4,
                  textAlign: 'left',
                }}
                onClick={() => {
                  close();
                  studio?.open('details', task);
                }}
              >
                <span aria-label={meta.text} style={{ color: meta.color, fontSize: 12, flexShrink: 0 }}>
                  {meta.icon}
                </span>
                <span style={{ ...ELLIPSIS, flex: 1, fontSize: 13 }}>{task.title}</span>
                <span
                  style={{
                    flexShrink: 0,
                    fontSize: 11,
                    color: 'var(--pudding-chat-text-muted, #6b7280)',
                  }}
                >
                  {formatRelative(task.updatedAtUtc)}
                </span>
              </Button>
            );
          })}
          {agentTasks.length > MAX_TASKS && (
            <Button
              type="link"
              size="small"
              style={{ padding: 0, height: 22, fontSize: 12, alignSelf: 'flex-start' }}
              onClick={() => {
                close();
                studio?.open('tasks');
              }}
            >
              查看全部（{agentTasks.length}）
            </Button>
          )}
        </div>
      </div>

      {/* 操作区：主操作 + 次要图标按钮 */}
      <div
        style={{
          display: 'flex',
          alignItems: 'center',
          gap: 8,
          marginTop: 14,
          paddingTop: 12,
          borderTop: '1px solid var(--pudding-chat-border, #eef0f3)',
        }}
      >
        <Space.Compact style={{ flex: 1 }}>
          <Button
            type="primary"
            style={{ flex: 1 }}
            disabled={!canChat}
            onClick={() => {
              close();
              onChat();
            }}
          >
            发消息
          </Button>
          {onNewSession && (
            <Dropdown
              disabled={!canChat}
              trigger={['click']}
              getPopupContainer={(node) => node.parentElement ?? document.body}
              menu={{
                items: [{ key: 'new', icon: <PlusCircleOutlined />, label: '新会话' }],
                onClick: () => {
                  close();
                  onNewSession();
                },
              }}
            >
              <Button type="primary" aria-label="更多发送方式" icon={<DownOutlined />} disabled={!canChat} />
            </Dropdown>
          )}
        </Space.Compact>
          <Button title="修改配置" aria-label="修改配置" icon={<EditOutlined />} onClick={edit} />
      </div>
    </div>
  );

  return (
    <>
      <Popover
        content={content}
        trigger="hover"
        mouseEnterDelay={0.28}
        mouseLeaveDelay={0.18}
        placement="rightTop"
        arrow={{ pointAtCenter: true }}
        open={open}
        onOpenChange={onOpenChange}
        getPopupContainer={() => document.body}
        zIndex={2100}
        destroyOnHidden
        styles={{
          body: {
            padding: 16,
            boxShadow: '0 8px 28px rgba(15, 23, 42, 0.12)',
            borderRadius: 12,
          },
        }}
      >
        {children}
      </Popover>
      {pickerOpen && workspaceId && (
        <AgentAvatarPicker
          workspaceId={workspaceId}
          agent={agent}
          onClose={() => setPickerOpen(false)}
          onUpdated={onAgentUpdated}
        />
      )}
    </>
  );
};

export default AgentProfilePopover;
