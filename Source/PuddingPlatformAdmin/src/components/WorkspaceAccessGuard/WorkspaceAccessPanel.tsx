import {
  ArrowRightOutlined,
  LockOutlined,
  LogoutOutlined,
  ReloadOutlined,
  TeamOutlined,
  UserOutlined,
} from '@ant-design/icons';
import { Button, Space, Tag, Typography } from 'antd';
import React from 'react';
import { useViewportMode } from '@/hooks/useViewportMode';
import type { WorkspaceWithPermDto } from '@/services/platform/api';
import {
  getWorkspaceAccessLevelColor,
  getWorkspaceAccessLevelLabel,
} from '@/utils/workspaceNavigation';

const { Paragraph, Text, Title } = Typography;

export interface WorkspaceAccessPanelProps {
  mode: 'denied' | 'empty';
  requestedWorkspaceId?: string;
  deniedMessage?: string;
  availableWorkspaces: WorkspaceWithPermDto[];
  username?: string;
  refreshing?: boolean;
  onRefresh: () => void;
  onSelectWorkspace: (workspace: WorkspaceWithPermDto) => void;
  onSwitchAccount: () => void;
}

const shellStyle: React.CSSProperties = {
  minHeight: '100%',
  maxHeight: '100%',
  overflowY: 'auto',
  width: '100%',
  display: 'flex',
  alignItems: 'flex-start',
  justifyContent: 'center',
  padding: '32px 20px',
  background: 'var(--warm-beige, var(--pudding-chat-bg, #f7f5f0))',
  boxSizing: 'border-box',
};

const cardStyle: React.CSSProperties = {
  marginBlock: 'auto',
  minWidth: 0,
  overflowWrap: 'anywhere',
  width: 'min(640px, 100%)',
  borderRadius: 12,
  border: '1px solid var(--border-color, rgba(92, 74, 58, 0.16))',
  background: 'var(--soft-white, #ffffff)',
  boxShadow: '0 12px 32px rgba(45, 36, 26, 0.08)',
  padding: '28px 28px 24px',
};

const iconBadgeStyle: React.CSSProperties = {
  width: 44,
  height: 44,
  borderRadius: 10,
  display: 'inline-flex',
  alignItems: 'center',
  justifyContent: 'center',
  fontSize: 20,
  background: 'rgba(109, 83, 182, 0.1)',
  color: '#6d53b6',
  marginBottom: 14,
};

const workspaceCardStyle: React.CSSProperties = {
  display: 'flex',
  alignItems: 'center',
  justifyContent: 'space-between',
  gap: 12,
  padding: '12px 14px',
  borderRadius: 10,
  border: '1px solid var(--border-color, rgba(92, 74, 58, 0.14))',
  background: 'var(--warm-beige, #faf8f4)',
};

const WorkspaceAccessPanel: React.FC<WorkspaceAccessPanelProps> = ({
  mode,
  requestedWorkspaceId,
  deniedMessage,
  availableWorkspaces,
  username,
  refreshing = false,
  onRefresh,
  onSelectWorkspace,
  onSwitchAccount,
}) => {
  const isEmpty = mode === 'empty';
  const mobile = useViewportMode() === 'mobile';
  const buttonStyle = mobile ? { minHeight: 44 } : undefined;

  return (
    <section
      style={mobile ? { ...shellStyle, padding: '16px 12px calc(16px + var(--pudding-safe-bottom))' } : shellStyle}
      data-testid={
        isEmpty ? 'workspace-access-empty' : 'workspace-access-denied'
      }
      aria-label={isEmpty ? '暂无可用工作空间' : '无权访问工作空间'}
    >
      <div style={mobile ? { ...cardStyle, padding: 16 } : cardStyle}>
        <div style={iconBadgeStyle} aria-hidden="true">
          <LockOutlined />
        </div>

        <Title level={4} style={{ margin: '0 0 8px' }}>
          {isEmpty
            ? '当前账号暂无可用的工作空间'
            : requestedWorkspaceId
              ? `无权访问工作空间「${requestedWorkspaceId}」`
              : '无权访问目标工作空间'}
        </Title>

        {username && (
          <div style={{ marginBottom: 10 }}>
            <Tag icon={<UserOutlined />} color="default" style={{ whiteSpace: 'normal', maxWidth: '100%' }}>
              当前账号：{username}
            </Tag>
          </div>
        )}

        <Paragraph type="secondary" style={{ marginBottom: 18 }}>
          {isEmpty
            ? '请联系系统管理员将您加入对应团队，或为您授予工作空间成员访问权限。获得授权后可点击下方「刷新权限」立即生效。'
            : deniedMessage ||
              '当前账号暂无该工作空间的访问权限。您可以一键切换到以下有权限的工作空间，或联系管理员为您开通访问权限。'}
        </Paragraph>

        {!isEmpty && availableWorkspaces.length > 0 && (
          <div style={{ marginBottom: 20 }}>
            <Text
              strong
              style={{ display: 'block', marginBottom: 10, fontSize: 13 }}
            >
              我有权限的工作空间（{availableWorkspaces.length}）
            </Text>
            <div style={{ display: 'flex', flexDirection: 'column', gap: 10 }}>
              {availableWorkspaces.map((ws) => {
                const levelLabel = getWorkspaceAccessLevelLabel(
                  ws.currentUserAccessLevel,
                );
                const levelColor = getWorkspaceAccessLevelColor(
                  ws.currentUserAccessLevel,
                );
                const isDisabled = ws.isEnabled === false || ws.isFrozen === true;
                return (
                  <div
                    key={ws.workspaceId}
                    style={mobile ? { ...workspaceCardStyle, flexDirection: 'column', alignItems: 'stretch' } : workspaceCardStyle}
                    data-testid={`accessible-workspace-card-${ws.workspaceId}`}
                  >
                    <div style={{ minWidth: 0, flex: 1 }}>
                      <Space size={6} wrap>
                        <Text strong>{ws.name || ws.workspaceId}</Text>
                        {levelLabel && <Tag color={levelColor}>{levelLabel}</Tag>}
                        {ws.isFrozen && <Tag color="error">已冻结</Tag>}
                        {ws.isEnabled === false && !ws.isFrozen && (
                          <Tag color="default">已停用</Tag>
                        )}
                      </Space>
                      <div
                        style={{
                          marginTop: 4,
                          fontSize: 12,
                          color: 'var(--text-secondary, #666)',
                        }}
                      >
                        <Space size={10} wrap>
                          <span>
                            <TeamOutlined style={{ marginRight: 4 }} />
                            {ws.teamName || '默认团队'}
                          </span>
                          <span>ID：{ws.workspaceId}</span>
                        </Space>
                      </div>
                    </div>
                    <Button
                      type="primary"
                      size={mobile ? 'middle' : 'small'}
                      style={buttonStyle}
                      block={mobile}
                      icon={<ArrowRightOutlined />}
                      disabled={isDisabled}
                      onClick={() => onSelectWorkspace(ws)}
                    >
                      进入工作空间
                    </Button>
                  </div>
                );
              })}
            </div>
          </div>
        )}

        <Space
          direction={mobile ? 'vertical' : 'horizontal'}
          style={mobile ? { width: '100%' } : undefined}
          wrap={!mobile}
        >
          <Button
            block={mobile}
            style={buttonStyle}
            type={isEmpty ? 'primary' : 'default'}
            icon={<ReloadOutlined />}
            loading={refreshing}
            onClick={onRefresh}
          >
            刷新权限
          </Button>
          <Button block={mobile} style={buttonStyle} icon={<LogoutOutlined />} onClick={onSwitchAccount}>
            切换账号 / 退出登录
          </Button>
        </Space>
      </div>
    </section>
  );
};

export default WorkspaceAccessPanel;
