import {
  CameraOutlined,
  EditOutlined,
  MessageOutlined,
  PlusCircleOutlined,
  ReloadOutlined,
} from '@ant-design/icons';
import { Button, Divider, Popover, Tag } from 'antd';
import * as React from 'react';
import { useCallback, useState } from 'react';
import type { WorkspaceAgentDto } from '@/services/platform/api';
import { getAgentName } from '../hooks/useChatState';
import {
  isAgyDriver,
  toAgentQuotaSummary,
  useCliQuota,
} from '../hooks/useCliQuota';
import AgentAvatarPicker from './AgentAvatarPicker';
import {
  formatQuotaLimitValue,
  formatQuotaResetTime,
  resolveAgyQuotaGroups,
} from './CliQuotaIndicator';
import { ProfileAvatar } from './ProfileAvatar';
import { agentSource } from './agentSource';
import { useStudio } from '../studio/StudioContext';
import { progress } from '../studio/taskProgress';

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
  onAgentUpdated?: (agent: WorkspaceAgentDto) => void;
  children: React.ReactNode;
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
  onAgentUpdated,
  children,
}) => {
  const [pickerOpen, setPickerOpen] = useState(false);
  const studio = useStudio();
  const recentTasks = open && studio ? studio.tasks
    .filter(task => task.preferredAgentId === agent.agentId)
    .filter(task => progress(task, studio.snapshots.find(run => run.taskId === task.taskId)).tone !== 'done')
    .slice(0, 2) : [];
  const name = getAgentName(agent);
  const source = agentSource(agent.cliDriver, agent.cliInstallationId);
  const engineLabel = agent.cliInstallationId || agent.cliDriver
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

  const content = (
    <div
      style={{ width: 308, padding: '2px 0' }}
      onClick={(e) => e.stopPropagation()}
    >
      {/* 顶部身份区 */}
      <div style={{ display: 'flex', alignItems: 'center', gap: 12 }}>
        <button
          type="button"
          disabled={!workspaceId}
          aria-label="更换头像"
          title={workspaceId ? '点击更换头像' : undefined}
          onClick={() => {
            setPickerOpen(true);
            onOpenChange?.(false);
          }}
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
              style={{
                position: 'absolute',
                right: -2,
                bottom: -2,
                width: 20,
                height: 20,
                borderRadius: '50%',
                background: 'var(--pudding-chat-surface, #fff)',
                border: '1px solid var(--pudding-chat-border, #e5e7eb)',
                display: 'flex',
                alignItems: 'center',
                justifyContent: 'center',
                fontSize: 11,
                color: 'var(--pudding-chat-text-subtle, #6b7280)',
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
                fontSize: 15,
                fontWeight: 600,
                color: 'var(--pudding-chat-text)',
                overflow: 'hidden',
                textOverflow: 'ellipsis',
                whiteSpace: 'nowrap',
              }}
              title={name}
            >
              {name}
            </span>
            <Tag
              style={{
                margin: 0,
                fontSize: 10,
                lineHeight: '16px',
                padding: '0 5px',
              }}
            >
              {source.label}
            </Tag>
          </div>
          <div
            style={{
              marginTop: 4,
              fontSize: 12,
              color: 'var(--pudding-chat-text-subtle)',
              display: 'flex',
              alignItems: 'center',
              gap: 6,
            }}
          >
            <span
              style={{
                width: 7,
                height: 7,
                borderRadius: '50%',
                background:
                  statusTone === 'idle'
                    ? 'var(--pudding-status-success, #22c55e)'
                    : statusTone === 'working'
                      ? 'var(--pudding-status-waiting, #f59e0b)'
                      : 'var(--pudding-chat-text-subtle, #9ca3af)',
              }}
            />
            <span>{statusLabel}</span>
          </div>
        </div>
      </div>

      <Divider style={{ margin: '12px 0' }} />

      {/* 资料字段 */}
      <div
        style={{
          display: 'flex',
          flexDirection: 'column',
          gap: 8,
          fontSize: 12,
        }}
      >
        <div style={{ display: 'flex', gap: 10 }}>
          <span
            style={{
              color: 'var(--pudding-chat-text-subtle)',
              width: 56,
              flexShrink: 0,
            }}
          >
            对话模型
          </span>
          <span
            style={{
              color: 'var(--pudding-chat-text)',
              wordBreak: 'break-all',
              flex: 1,
            }}
          >
            {engineLabel}
          </span>
          <Button type="link" size="small" style={{ padding: 0, height: 'auto' }}
            onClick={() => { onOpenChange?.(false); onEdit(); }}>切换模型</Button>
        </div>
        <div style={{ display: 'flex', gap: 10 }}>
          <span
            style={{
              color: 'var(--pudding-chat-text-subtle)',
              width: 56,
              flexShrink: 0,
            }}
          >
            职责描述
          </span>
          <span style={{ color: 'var(--pudding-chat-text)', lineHeight: 1.5 }}>
            {agent.description?.trim() || '未填写'}
          </span>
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

      {!!recentTasks.length && <div style={{ marginTop: 10 }}>
        <small>近期任务</small>
        {recentTasks.map(task => <Button
          key={task.taskId} type="text" size="small" block
          style={{ justifyContent: 'start', paddingInline: 0 }}
          onClick={() => { onOpenChange?.(false); studio?.open('details', task); }}
        ><span style={{overflow:'hidden', textOverflow:'ellipsis'}}>{task.title}</span></Button>)}
      </div>}
      <Divider style={{ margin: '12px 0 10px' }} />

      {/* 底部快捷动作 */}
      <div style={{ display: 'flex', justifyContent: 'space-between', gap: 6 }}>
        <Button
          type="text"
          size="small"
          icon={<MessageOutlined />}
          style={{ flex: 1 }}
          disabled={!agent.isEnabled || agent.isFrozen}
          onClick={() => {
            onOpenChange?.(false);
            onChat();
          }}
        >
          发消息
        </Button>
        <Button
          type="text"
          size="small"
          icon={<EditOutlined />}
          style={{ flex: 1 }}
          onClick={() => {
            onOpenChange?.(false);
            onEdit();
          }}
        >
          修改配置
        </Button>
        {onNewSession && (
          <Button
            type="text"
            size="small"
            icon={<PlusCircleOutlined />}
            style={{ flex: 1 }}
            disabled={!agent.isEnabled || agent.isFrozen}
            onClick={() => {
              onOpenChange?.(false);
              onNewSession();
            }}
          >
            新会话
          </Button>
        )}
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
        open={open}
        onOpenChange={onOpenChange}
        getPopupContainer={() => document.body}
        zIndex={2100}
        destroyOnHidden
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
