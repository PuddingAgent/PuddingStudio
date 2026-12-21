import { useModel } from '@umijs/max';
import { message, Space, Switch, Typography } from 'antd';
import * as React from 'react';
import { setWorkspaceAgentManagementGrant, type WorkspaceAgentDto } from '@/services/platform/api';
import { hasManagementGrant } from '@/services/platform/managementGrant';

export interface ManagementGrantProps {
  managementGrant?: boolean;
  canToggleManagementGrant?: boolean;
  managementGrantLoading?: boolean;
  onManagementGrantChange?: (enabled: boolean) => void;
}

export function useManagementGrant(
  workspaceId: string | undefined,
  agent: WorkspaceAgentDto,
  onUpdated?: (updated: WorkspaceAgentDto) => void,
  canManageGrant?: boolean,
) {
  const { initialState } = useModel('@@initialState');
  const admin = canManageGrant ?? (initialState?.currentUser?.access === 'admin');
  const [loading, setLoading] = React.useState(false);
  const resident = !agent.lifecycle || agent.lifecycle === 'Resident';
  const canToggle = Boolean(workspaceId && resident && admin);

  const change = async (enabled: boolean) => {
    if (!workspaceId || !canToggle || loading) return;
    setLoading(true);
    try {
      const updated = await setWorkspaceAgentManagementGrant(workspaceId, agent.agentId, enabled);
      onUpdated?.(updated);
    } catch {
      message.error('管理权限保存失败，请重新切换开关重试。');
    } finally {
      setLoading(false);
    }
  };

  return {
    managementGrant: resident && workspaceId ? hasManagementGrant(agent) : undefined,
    canToggleManagementGrant: canToggle,
    managementGrantLoading: loading,
    onManagementGrantChange: change,
  };
}

export function ManagementGrantSwitch({
  managementGrant,
  canToggleManagementGrant,
  managementGrantLoading,
  onManagementGrantChange,
  disabled,
}: ManagementGrantProps & { disabled?: boolean }) {
  return (
    <Space size={6} wrap>
      <Switch
        aria-label="管理权限"
        size="small"
        checked={managementGrant}
        disabled={disabled || !canToggleManagementGrant || !onManagementGrantChange}
        loading={managementGrantLoading}
        onChange={(enabled) => onManagementGrantChange?.(enabled)}
      />
      {!canToggleManagementGrant && (
        <Typography.Text type="secondary" style={{ fontSize: 12 }}>仅管理员可调整</Typography.Text>
      )}
    </Space>
  );
}
