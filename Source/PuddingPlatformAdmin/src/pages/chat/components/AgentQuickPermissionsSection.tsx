import { ExportOutlined, SafetyOutlined } from '@ant-design/icons';
import { Checkbox, Segmented, Space, Spin, Tag, Typography } from 'antd';
import React, { useMemo } from 'react';
import { isManagementCapability } from '@/services/platform/managementGrant';
import { ManagementGrantSwitch, type ManagementGrantProps } from './ManagementGrantSwitch';
import type { CapabilityDto, CliTaskExecutionMode } from '@/services/platform/api';
import {
  PERMISSION_MODES,
  PERMISSION_MODE_DESCRIPTIONS,
  PERMISSION_MODE_LABELS,
  type PermissionMode,
} from '../types/chatStateTypes';

const { Text } = Typography;

export type CapabilityGroupKey = 'readOnly' | 'fileWrite' | 'network' | 'shell';

export type GroupCheckState = 'all' | 'partial' | 'none';

export interface CapabilityGroupMeta {
  key: CapabilityGroupKey;
  label: string;
  description: string;
  defaultEnabled: boolean;
}

export const CAPABILITY_GROUPS: CapabilityGroupMeta[] = [
  {
    key: 'readOnly',
    label: '基础只读',
    description: '读取文件、检索与分析等基础能力',
    defaultEnabled: true,
  },
  {
    key: 'fileWrite',
    label: '文件写入',
    description: '创建与修改工作区文件',
    defaultEnabled: true,
  },
  {
    key: 'network',
    label: '网络访问',
    description: '联网搜索与外部信息获取',
    defaultEnabled: true,
  },
  {
    key: 'shell',
    label: '命令执行',
    description: '执行终端命令与脚本（高风险）',
    defaultEnabled: false,
  },
];

/** 管理权限由独立开关控制，不参与普通能力分组。 */
export function classifyCapabilityGroup(cap: CapabilityDto): CapabilityGroupKey | null {
  if (isManagementCapability(cap.capabilityId)) return null;
  if (cap.requiresShellExecution) return 'shell';
  if (cap.requiresFileWrite) return 'fileWrite';
  if (cap.requiresNetworkAccess) return 'network';
  return 'readOnly';
}

export function groupCapabilityIds(
  capabilities: CapabilityDto[],
): Record<CapabilityGroupKey, string[]> {
  const grouped: Record<CapabilityGroupKey, string[]> = {
    readOnly: [],
    fileWrite: [],
    network: [],
    shell: [],
  };
  for (const cap of capabilities) {
    if (cap.isEnabled === false) continue;
    const group = classifyCapabilityGroup(cap);
    if (group) grouped[group].push(cap.capabilityId);
  }
  return grouped;
}

/** 新建内置智能体的核心工具集。仅深度开发额外包含命令执行。 */
export function getDefaultCoreCapabilityIds(capabilities: CapabilityDto[], includeShell = false): string[] {
  const grouped = groupCapabilityIds(capabilities);
  return CAPABILITY_GROUPS
    .filter(group => group.defaultEnabled || (includeShell && group.key === 'shell'))
    .flatMap(group => grouped[group.key]);
}

export function computeGroupCheckStates(
  capabilities: CapabilityDto[],
  selectedIds: string[],
): Record<CapabilityGroupKey, GroupCheckState> {
  const grouped = groupCapabilityIds(capabilities);
  const selectedSet = new Set(selectedIds);
  const result = {} as Record<CapabilityGroupKey, GroupCheckState>;
  for (const group of CAPABILITY_GROUPS) {
    const ids = grouped[group.key];
    if (ids.length === 0) {
      result[group.key] = 'none';
      continue;
    }
    let count = 0;
    for (const id of ids) {
      if (selectedSet.has(id)) count += 1;
    }
    result[group.key] =
      count === 0 ? 'none' : count === ids.length ? 'all' : 'partial';
  }
  return result;
}

export function toggleCapabilityGroup(
  capabilities: CapabilityDto[],
  currentSelectedIds: string[],
  group: CapabilityGroupKey,
  enable: boolean,
): string[] {
  const grouped = groupCapabilityIds(capabilities);
  const targetIds = grouped[group];
  const next = new Set(currentSelectedIds);
  for (const id of targetIds) {
    if (enable) next.add(id);
    else next.delete(id);
  }
  return Array.from(next);
}

export interface AgentQuickPermissionsSectionProps extends ManagementGrantProps {
  kind: 'builtin' | 'cli';
  permissionMode: PermissionMode;
  onPermissionModeChange: (mode: PermissionMode) => void;
  disabled?: boolean;
  permissionModeDisabled?: boolean;
  emptyCapabilitiesHint?: string;
  /** 内置大模型模式：可用 Capability 列表 */
  capabilities?: CapabilityDto[];
  loadingCapabilities?: boolean;
  selectedCapabilityIds?: string[];
  onSelectedCapabilityIdsChange?: (ids: string[]) => void;
  delegationMode?: 'text' | 'read' | 'native';
  onDelegationModeChange?: (mode: 'text' | 'read' | 'native') => void;
  taskExecutionMode?: CliTaskExecutionMode;
  onTaskExecutionModeChange?: (mode: CliTaskExecutionMode) => void;
  /** 后台精细配置入口链接（可选，编辑态展示） */
  workspaceId?: string;
  showAdminLink?: boolean;
}

const AgentQuickPermissionsSection: React.FC<AgentQuickPermissionsSectionProps> = ({
  kind,
  permissionMode,
  onPermissionModeChange,
  disabled = false,
  permissionModeDisabled = false,
  emptyCapabilitiesHint,
  capabilities = [],
  loadingCapabilities = false,
  selectedCapabilityIds = [],
  onSelectedCapabilityIdsChange,
  delegationMode = 'text',
  onDelegationModeChange,
  taskExecutionMode = 'none',
  onTaskExecutionModeChange,
  workspaceId,
  showAdminLink = false,
  ...grant
}) => {
  const grouped = useMemo(() => groupCapabilityIds(capabilities), [capabilities]);
  const groupStates = useMemo(
    () => computeGroupCheckStates(capabilities, selectedCapabilityIds),
    [capabilities, selectedCapabilityIds],
  );

  return (
    <section
      aria-label="权限与工具"
      style={{
        marginBottom: 16,
        padding: 12,
        borderRadius: 10,
        border: '1px solid var(--pudding-chat-border, rgba(15, 23, 42, 0.1))',
        background: 'var(--pudding-chat-surface-muted, #f8fafc)',
      }}
    >
      <div
        style={{
          display: 'flex',
          justifyContent: 'space-between',
          alignItems: 'center',
          marginBottom: 10,
        }}
      >
        <Space size={6}>
          <SafetyOutlined />
          <strong style={{ fontSize: 13 }}>权限与工具</strong>
        </Space>
        {showAdminLink && workspaceId && (
          <a
            href={`/admin/workspaces/${encodeURIComponent(workspaceId)}`}
            target="_blank"
            rel="noreferrer"
            style={{ fontSize: 12 }}
          >
            去后台精细配置 <ExportOutlined />
          </a>
        )}
      </div>

      <div style={{ marginBottom: 12 }}>
        <div style={{ fontSize: 12, marginBottom: 6, fontWeight: 500 }}>
          运行权限档位
        </div>
        <Segmented
          block
          aria-label="运行权限档位"
          disabled={disabled || permissionModeDisabled}
          value={permissionMode}
          onChange={(val) => onPermissionModeChange(val as PermissionMode)}
          options={PERMISSION_MODES.map((mode) => ({
            value: mode,
            label: mode === 'fullTemporary' ? '完全访问 5 分钟' : PERMISSION_MODE_LABELS[mode],
          }))}
        />
        <Text type="secondary" style={{ fontSize: 12, display: 'block', marginTop: 4 }}>
          {kind === 'cli'
            ? permissionMode === 'auto'
              ? '使用本机 CLI 自带的工具。可用范围取决于该工具的设置和本次授权。'
              : permissionMode === 'full'
                ? '在主对话中请求完全访问。具体权限取决于本机 CLI 的支持。'
                : '主对话临时请求完全访问，5 分钟后新请求恢复自动审批。'
            : PERMISSION_MODE_DESCRIPTIONS[permissionMode]}
        </Text>
      </div>

      {grant.managementGrant !== undefined && (
        <div style={{ marginBottom: 12 }}>
          <Space wrap>
            <strong style={{ fontSize: 12 }}>管理权限</strong>
            <ManagementGrantSwitch {...grant} disabled={disabled} />
          </Space>
          <Text type="secondary" style={{ fontSize: 12, display: 'block', marginTop: 4 }}>
            允许新建、调整和回收其他智能体。关闭后仍可与同伴协作、管理任务。切换后立即保存。
          </Text>
        </div>
      )}

      {kind === 'builtin' ? (
        <div>
          <div style={{ fontSize: 12, marginBottom: 6, fontWeight: 500 }}>
            核心工具能力
          </div>
          {loadingCapabilities ? (
            <Spin size="small" aria-label="正在加载工具能力" />
          ) : capabilities.length === 0 ? (
            <Text type="secondary" style={{ fontSize: 12 }}>
              {emptyCapabilitiesHint ?? '将使用系统默认核心工具集（基础只读、文件写入、网络访问）。'}
            </Text>
          ) : (
            <div style={{ display: 'flex', flexDirection: 'column', gap: 8 }}>
              {CAPABILITY_GROUPS.map((group) => {
                const count = grouped[group.key].length;
                if (count === 0) return null;
                const state = groupStates[group.key];
                return (
                  <div
                    key={group.key}
                    style={{
                      display: 'flex',
                      alignItems: 'flex-start',
                      justifyContent: 'space-between',
                      gap: 8,
                    }}
                  >
                    <Checkbox
                      disabled={disabled}
                      checked={state === 'all'}
                      indeterminate={state === 'partial'}
                      onChange={(e) => {
                        onSelectedCapabilityIdsChange?.(
                          toggleCapabilityGroup(
                            capabilities,
                            selectedCapabilityIds,
                            group.key,
                            e.target.checked,
                          ),
                        );
                      }}
                    >
                      <span style={{ fontWeight: 500 }}>{group.label}</span>
                      <span
                        style={{
                          fontSize: 12,
                          marginLeft: 6,
                          color: 'var(--pudding-chat-text-subtle, #64748b)',
                        }}
                      >
                        ({count})
                      </span>
                      {state === 'partial' && (
                        <Tag bordered={false} style={{ marginLeft: 6, fontSize: 11 }}>
                          部分开启
                        </Tag>
                      )}
                      <div
                        style={{
                          fontSize: 12,
                          color: 'var(--pudding-chat-text-subtle, #64748b)',
                        }}
                      >
                        {group.description}
                      </div>
                    </Checkbox>
                  </div>
                );
              })}
            </div>
          )}
        </div>
      ) : (
        <div>
          <div style={{ fontSize: 13, fontWeight: 500, marginBottom: 6 }}>收到同伴委派时</div>
          <Segmented
            block
            aria-label="同伴委派权限"
            disabled={disabled}
            options={[
              { label: '仅文字', value: 'text' },
              { label: '只读', value: 'read' },
              { label: '原生工具', value: 'native' },
            ]}
            value={delegationMode}
            onChange={(v) => onDelegationModeChange?.(v as 'text' | 'read' | 'native')}
          />
          <Text type="secondary" style={{ fontSize: 12, display: 'block', marginTop: 4 }}>
            {delegationMode === 'native'
              ? '同伴可以请求此助手读写文件、编辑代码、执行命令或使用其他本机工具。请仅对可信同伴开放。'
              : delegationMode === 'read'
                ? '仅允许核对文件和目录，不能修改内容。'
                : '仅根据来信回复，不使用本机工具。'}
          </Text>
          <div style={{ fontSize: 13, fontWeight: 500, margin: '12px 0 6px' }}>系统派单执行档位</div>
          <Segmented
            block
            aria-label="系统派单执行档位"
            disabled={disabled}
            options={[
              { label: '仅看板', value: 'none' },
              { label: '只读诊断', value: 'readonly' },
              { label: '隔离施工', value: 'worktree' },
            ]}
            value={taskExecutionMode}
            onChange={(v) => onTaskExecutionModeChange?.(v as CliTaskExecutionMode)}
          />
          <Text type="secondary" style={{ fontSize: 12, display: 'block', marginTop: 4 }}>
            {taskExecutionMode === 'worktree'
              ? '在独立 Git 工作树内执行本机工具并写入，需工作区配置有效的项目目录。'
              : taskExecutionMode === 'readonly'
                ? '在工作区项目目录内做只读诊断，不能修改文件。'
                : '只可查卡、认领、留言和提交验收，不调用本机工具。'}
          </Text>
          <Text type="secondary" style={{ fontSize: 12, display: 'block', marginTop: 4 }}>
            保存后下一轮系统派单生效；不影响主对话和同伴委派。
          </Text>
        </div>
      )}
    </section>
  );
};

export default AgentQuickPermissionsSection;
