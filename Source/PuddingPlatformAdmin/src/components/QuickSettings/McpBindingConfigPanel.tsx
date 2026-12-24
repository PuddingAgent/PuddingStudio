import {
  CheckOutlined,
  DeleteOutlined,
  KeyOutlined,
  ReloadOutlined,
  StopOutlined,
} from '@ant-design/icons';
import {
  Alert,
  Button,
  Input,
  InputNumber,
  Popconfirm,
  Space,
  Switch,
  Tag,
  Typography,
  message,
} from 'antd';
import * as React from 'react';
import { useEffect, useState } from 'react';
import {
  DEFAULT_MCP_PERMISSION_GROUPS,
  createMcpBinding,
  deleteMcpBinding,
  resetMcpBinding,
  revokeMcpBinding,
  updateMcpBinding,
} from '@/services/platform/mcpBindingsApi';
import type {
  ExternalAgentBindingDto,
  McpBindingConnectionDto,
  McpBindingIssueDto,
  McpPermissionGroup,
} from '@/services/platform/mcpBindingsApi';
import { McpConnectionOutputCard } from './McpConnectionOutputCard';
import { McpPermissionGroupList } from './McpPermissionGroupList';
import {
  DEFAULT_BUDGET_POLICY,
  formatMcpApiError,
  normalizeMcpPermissions,
} from './mcpPayload';

const { Text } = Typography;

export interface McpBindingEditorPanelProps {
  workspaceId: string;
  workspaceName?: string;
  binding: ExternalAgentBindingDto;
  connection: McpBindingConnectionDto | null;
  tokenOnce?: string | null;
  onBindingChange: (binding: ExternalAgentBindingDto) => void;
  onSecretIssued: (issue: McpBindingIssueDto) => void;
  onSecretRevoked: (binding: ExternalAgentBindingDto) => void;
  onBindingDeleted: (agentId: string) => void;
}

export const McpBindingEditorPanel: React.FC<McpBindingEditorPanelProps> = ({
  workspaceId,
  workspaceName,
  binding,
  connection,
  tokenOnce,
  onBindingChange,
  onSecretIssued,
  onSecretRevoked,
  onBindingDeleted,
}) => {
  const [nameDraft, setNameDraft] = useState(binding.displayName);
  const [messageBudget, setMessageBudget] = useState(
    binding.budgetPolicy?.messageBudget ?? DEFAULT_BUDGET_POLICY.messageBudget,
  );
  const [hopBudget, setHopBudget] = useState(
    binding.budgetPolicy?.hopBudget ?? DEFAULT_BUDGET_POLICY.hopBudget,
  );
  const [savingField, setSavingField] = useState<string | null>(null);
  const [failureHint, setFailureHint] = useState<string>('');

  useEffect(() => {
    setNameDraft(binding.displayName);
    setMessageBudget(
      binding.budgetPolicy?.messageBudget ?? DEFAULT_BUDGET_POLICY.messageBudget,
    );
    setHopBudget(
      binding.budgetPolicy?.hopBudget ?? DEFAULT_BUDGET_POLICY.hopBudget,
    );
    setFailureHint('');
  }, [
    binding.agentId,
    binding.displayName,
    binding.budgetPolicy?.messageBudget,
    binding.budgetPolicy?.hopBudget,
  ]);

  const busy = savingField !== null;
  const handleDelete = async () => {
    setSavingField('delete');
    setFailureHint('');
    try {
      await deleteMcpBinding(workspaceId, binding.agentId);
      message.success('外部接入已删除');
      onBindingDeleted(binding.agentId);
    } catch (e) {
      setFailureHint(formatMcpApiError(e, '删除外部接入失败，请重试。'));
    } finally {
      setSavingField(null);
    }
  };
  const trimmedName = nameDraft.trim();
  const nameDirty = trimmedName !== binding.displayName;
  const budgetDirty =
    messageBudget !==
      (binding.budgetPolicy?.messageBudget ??
        DEFAULT_BUDGET_POLICY.messageBudget) ||
    hopBudget !==
      (binding.budgetPolicy?.hopBudget ?? DEFAULT_BUDGET_POLICY.hopBudget);

  const handleToggleEnabled = async (enabled: boolean) => {
    setSavingField('enabled');
    setFailureHint('');
    try {
      const updated = await updateMcpBinding(workspaceId, binding.agentId, {
        enabled,
      });
      onBindingChange(updated);
      message.success(enabled ? '外部接入已启用' : '外部接入已停用');
    } catch (e) {
      setFailureHint(formatMcpApiError(e, '更新启用状态失败，请重试。'));
    } finally {
      setSavingField(null);
    }
  };

  const handleSaveName = async () => {
    if (!trimmedName) {
      setFailureHint('请输入智能体名称。');
      return;
    }
    if (!nameDirty) return;
    setSavingField('displayName');
    setFailureHint('');
    try {
      const updated = await updateMcpBinding(workspaceId, binding.agentId, {
        displayName: trimmedName,
      });
      onBindingChange(updated);
      message.success('名称已更新');
    } catch (e) {
      setFailureHint(formatMcpApiError(e, '更新名称失败，请检查名称内容。'));
    } finally {
      setSavingField(null);
    }
  };

  const handlePermissionsChange = async (nextPermissions: McpPermissionGroup[]) => {
    setSavingField('permissions');
    setFailureHint('');
    try {
      const updated = await updateMcpBinding(workspaceId, binding.agentId, {
        allowedHubPermissions: nextPermissions,
      });
      onBindingChange(updated);
      message.success('权限已即时生效');
    } catch (e) {
      setFailureHint(formatMcpApiError(e, '更新权限失败，请重试。'));
    } finally {
      setSavingField(null);
    }
  };

  const handleSaveBudget = async () => {
    setSavingField('budget');
    setFailureHint('');
    try {
      const updated = await updateMcpBinding(workspaceId, binding.agentId, {
        budgetPolicy: { messageBudget, hopBudget },
      });
      onBindingChange(updated);
      message.success('消息额度已更新');
    } catch (e) {
      setFailureHint(formatMcpApiError(e, '更新消息额度失败，请检查数值范围。'));
    } finally {
      setSavingField(null);
    }
  };

  const handleReset = async () => {
    setSavingField('reset');
    setFailureHint('');
    try {
      const issued = await resetMcpBinding(workspaceId, binding.agentId);
      onSecretIssued(issued);
      message.success('已生成新密钥，旧密钥立即失效');
    } catch (e) {
      setFailureHint(formatMcpApiError(e, '重置密钥失败，请重试。'));
    } finally {
      setSavingField(null);
    }
  };

  const handleRevoke = async () => {
    setSavingField('revoke');
    setFailureHint('');
    try {
      const revoked = await revokeMcpBinding(workspaceId, binding.agentId);
      onSecretRevoked(revoked);
      message.success('密钥已吊销，旧凭据立即失效');
    } catch (e) {
      setFailureHint(formatMcpApiError(e, '吊销密钥失败，请重试。'));
    } finally {
      setSavingField(null);
    }
  };

  return (
    <Space direction="vertical" size={14} style={{ width: '100%' }}>
      {failureHint && (
        <Alert
          type="error"
          showIcon
          closable
          onClose={() => setFailureHint('')}
          message={failureHint}
        />
      )}

      {/* 1. 基本信息与开关 */}
      <div className="qs-card">
        <div className="qs-card-header">
          <div>
            <div className="qs-card-title">外部接入开关与身份</div>
            <div className="qs-card-desc">
              停用后该外部智能体将立即被拒绝访问，重新启用后会恢复有效密钥的访问。
            </div>
          </div>
          <Switch
            checked={binding.enabled}
            loading={savingField === 'enabled'}
            disabled={busy && savingField !== 'enabled'}
            aria-label="外部接入开关"
            checkedChildren="已启用"
            unCheckedChildren="已停用"
            onChange={(checked) => void handleToggleEnabled(checked)}
          />
        </div>

        <Space direction="vertical" size={10} style={{ width: '100%' }}>
          <Space.Compact style={{ width: '100%' }}>
            <Input
              value={nameDraft}
              maxLength={100}
              disabled={busy}
              aria-label="外部智能体名称"
              placeholder="输入便于识别的名称，如 WorkBuddy 助手"
              onChange={(e) => setNameDraft(e.target.value)}
              onPressEnter={() => void handleSaveName()}
            />
            <Button
              icon={<CheckOutlined />}
              disabled={!nameDirty || !trimmedName || busy}
              loading={savingField === 'displayName'}
              onClick={() => void handleSaveName()}
            >
              保存名称
            </Button>
          </Space.Compact>

          <Space wrap size={8}>
            <Tag color={binding.enabled ? 'green' : 'default'} bordered={false}>
              {binding.enabled ? '接入开启' : '接入停用'}
            </Tag>
            <Tag
              color={binding.tokenActive ? 'processing' : 'error'}
              bordered={false}
            >
              {binding.tokenActive ? '密钥有效' : '密钥已吊销'}
            </Tag>
            <Text type="secondary" style={{ fontSize: 12 }}>
              标识：
            </Text>
            <Text code style={{ fontSize: 12 }}>
              {binding.agentId}
            </Text>
          </Space>
        </Space>
      </div>

      {/* 2. 权限分组勾选 */}
      <div className="qs-card">
        <div className="qs-card-header">
          <div>
            <div className="qs-card-title">权限分组</div>
            <div className="qs-card-desc">
              按需勾选后立即生效，未授权的工具不会暴露给外部智能体。
            </div>
          </div>
          <Tag bordered={false}>
            已选 {normalizeMcpPermissions(binding.allowedHubPermissions).length} / 6
          </Tag>
        </div>

        <McpPermissionGroupList
          value={binding.allowedHubPermissions}
          disabled={busy}
          onChange={(next) => void handlePermissionsChange(next)}
        />
      </div>

      {/* 3. 密钥管理 */}
      <div className="qs-card">
        <div className="qs-card-header">
          <div>
            <div className="qs-card-title">
              <KeyOutlined style={{ marginRight: 6 }} />
              密钥管理
            </div>
            <div className="qs-card-desc">
              重置密钥会立即签发新凭据并使旧凭据失效；吊销后会立即阻断访问，重新启用不会恢复旧密钥。
            </div>
          </div>
        </div>

        <Space wrap>
          <Popconfirm
            title="确认重置访问密钥？"
            description="重置后旧密钥立即失效，新密钥仅在当前窗口显示一次。"
            okText="确认重置"
            cancelText="取消"
            onConfirm={() => void handleReset()}
          >
            <Button
              icon={<ReloadOutlined />}
              loading={savingField === 'reset'}
              disabled={busy && savingField !== 'reset'}
            >
              重置密钥
            </Button>
          </Popconfirm>

          <Popconfirm
            title="确认吊销当前密钥？"
            description="吊销后该外部智能体将立即无法访问，重新启用开关不会恢复旧密钥。"
            okText="确认吊销"
            okButtonProps={{ danger: true }}
            cancelText="取消"
            disabled={!binding.tokenActive}
            onConfirm={() => void handleRevoke()}
          >
            <Button
              danger
              icon={<StopOutlined />}
              loading={savingField === 'revoke'}
              disabled={!binding.tokenActive || (busy && savingField !== 'revoke')}
            >
              吊销密钥
            </Button>
          </Popconfirm>

          <Popconfirm
            title="确认删除该外部接入？"
            description="删除后该绑定与密钥记录将永久移除、无法恢复，外部智能体立即失去访问。"
            okText="确认删除"
            okButtonProps={{ danger: true }}
            cancelText="取消"
            onConfirm={() => void handleDelete()}
          >
            <Button
              danger
              icon={<DeleteOutlined />}
              loading={savingField === 'delete'}
              disabled={busy && savingField !== 'delete'}
            >
              删除接入
            </Button>
          </Popconfirm>
        </Space>
      </div>

      {/* 4. 接入输出与一键复制 */}
      <McpConnectionOutputCard
        binding={binding}
        connection={connection}
        tokenOnce={tokenOnce}
        workspaceName={workspaceName}
        resetting={savingField === 'reset'}
        onRequestReset={() => void handleReset()}
      />

      {/* 5. 高级设置（默认折叠） */}
      <details className="qs-card qs-card-muted">
        <summary
          style={{
            cursor: 'pointer',
            fontSize: 13,
            fontWeight: 500,
          }}
        >
          高级设置 · 消息与协作额度
        </summary>
        <div style={{ marginTop: 12 }}>
          <Space wrap size={16} align="end">
            <div>
              <div style={{ fontSize: 12, marginBottom: 4 }}>
                每分钟消息额度（0–32）
              </div>
              <InputNumber
                min={0}
                max={32}
                precision={0}
                disabled={busy}
                aria-label="每分钟消息额度"
                value={messageBudget}
                onChange={(v) =>
                  setMessageBudget(
                    typeof v === 'number'
                      ? v
                      : DEFAULT_BUDGET_POLICY.messageBudget,
                  )
                }
              />
            </div>
            <div>
              <div style={{ fontSize: 12, marginBottom: 4 }}>
                协作跳数上限（0–16）
              </div>
              <InputNumber
                min={0}
                max={16}
                precision={0}
                disabled={busy}
                aria-label="协作跳数上限"
                value={hopBudget}
                onChange={(v) =>
                  setHopBudget(
                    typeof v === 'number' ? v : DEFAULT_BUDGET_POLICY.hopBudget,
                  )
                }
              />
            </div>
            <Button
              disabled={!budgetDirty || busy}
              loading={savingField === 'budget'}
              onClick={() => void handleSaveBudget()}
            >
              保存额度
            </Button>
          </Space>
        </div>
      </details>
    </Space>
  );
};

export interface McpBindingCreatePanelProps {
  workspaceId: string;
  workspaceName?: string;
  initialName?: string;
  submitLabel?: string;
  onCancel?: () => void;
  onCreated?: (issue: McpBindingIssueDto) => void;
  /** When true, transitions directly into the live issued-secret + copy view after creation. */
  showOutputAfterCreate?: boolean;
  onDone?: () => void;
}

export const McpBindingCreatePanel: React.FC<McpBindingCreatePanelProps> = ({
  workspaceId,
  workspaceName,
  initialName = '',
  submitLabel = '创建外部接入并生成密钥',
  onCancel,
  onCreated,
  showOutputAfterCreate = true,
  onDone,
}) => {
  const [displayName, setDisplayName] = useState(initialName);
  const [enabled, setEnabled] = useState(true);
  const [permissions, setPermissions] = useState<McpPermissionGroup[]>([
    ...DEFAULT_MCP_PERMISSION_GROUPS,
  ]);
  const [messageBudget, setMessageBudget] = useState<number>(
    DEFAULT_BUDGET_POLICY.messageBudget,
  );
  const [hopBudget, setHopBudget] = useState<number>(
    DEFAULT_BUDGET_POLICY.hopBudget,
  );
  const [creating, setCreating] = useState(false);
  const [failureHint, setFailureHint] = useState('');
  const [issued, setIssued] = useState<McpBindingIssueDto | null>(null);

  useEffect(() => {
    setIssued(null);
    setFailureHint('');
  }, [workspaceId]);

  const handleCreate = async () => {
    const trimmed = displayName.trim();
    if (!trimmed) {
      setFailureHint('请输入外部智能体名称。');
      return;
    }
    setCreating(true);
    setFailureHint('');
    try {
      const result = await createMcpBinding(workspaceId, {
        displayName: trimmed,
        enabled,
        allowedHubPermissions: normalizeMcpPermissions(permissions),
        budgetPolicy: { messageBudget, hopBudget },
      });
      message.success('外部接入已创建，请在当前窗口复制接入提示词或配置');
      onCreated?.(result);
      if (showOutputAfterCreate) {
        setIssued(result);
      }
    } catch (e) {
      setFailureHint(formatMcpApiError(e, '创建外部接入失败，请重试。'));
    } finally {
      setCreating(false);
    }
  };

  if (issued && showOutputAfterCreate) {
    return (
      <Space direction="vertical" size={14} style={{ width: '100%' }}>
        <Alert
          type="success"
          showIcon
          message={`已创建「${issued.binding.displayName}」`}
          description="下方密钥仅在本次窗口可见。你现在可以直接复制接入提示词或配置文件，也可以继续调整权限（即时生效）。"
        />
        <McpBindingEditorPanel
          workspaceId={workspaceId}
          workspaceName={workspaceName}
          binding={issued.binding}
          connection={issued.connection}
          tokenOnce={issued.tokenOnce}
          onBindingChange={(updated) =>
            setIssued((prev) =>
              prev ? { ...prev, binding: updated } : null,
            )
          }
          onSecretIssued={(nextIssue) => setIssued(nextIssue)}
          onBindingDeleted={() => setIssued(null)}
          onSecretRevoked={(revoked) =>
            setIssued((prev) =>
              prev ? { ...prev, binding: revoked, tokenOnce: '' } : null,
            )
          }
        />
        {onDone && (
          <div style={{ display: 'flex', justifyContent: 'flex-end' }}>
            <Button type="primary" onClick={onDone}>
              完成
            </Button>
          </div>
        )}
      </Space>
    );
  }

  return (
    <Space direction="vertical" size={14} style={{ width: '100%' }}>
      {failureHint && (
        <Alert
          type="error"
          showIcon
          closable
          onClose={() => setFailureHint('')}
          message={failureHint}
        />
      )}

      <div className="qs-card">
        <div className="qs-card-header">
          <div>
            <div className="qs-card-title">新建本机外部接入（MCP）</div>
            <div className="qs-card-desc">
              适用于 WorkBuddy、Qwen、Claude Desktop、Cursor 等本机独立智能体，仅监听本机回环地址。
            </div>
          </div>
          <Switch
            checked={enabled}
            disabled={creating}
            aria-label="创建后立即启用"
            checkedChildren="启用"
            unCheckedChildren="停用"
            onChange={setEnabled}
          />
        </div>

        <div style={{ marginBottom: 12 }}>
          <label
            htmlFor="mcp-create-display-name"
            style={{ display: 'block', fontSize: 13, fontWeight: 500, marginBottom: 6 }}
          >
            名称
          </label>
          <Input
            id="mcp-create-display-name"
            value={displayName}
            maxLength={100}
            disabled={creating}
            placeholder="例如：WorkBuddy 助手 / Qwen 助手"
            onChange={(e) => setDisplayName(e.target.value)}
            onPressEnter={() => void handleCreate()}
          />
        </div>

        <div style={{ fontSize: 13, fontWeight: 500, marginBottom: 8 }}>
          权限分组
        </div>
        <McpPermissionGroupList
          value={permissions}
          disabled={creating}
          onChange={setPermissions}
        />
      </div>

      <details className="qs-card qs-card-muted">
        <summary style={{ cursor: 'pointer', fontSize: 13, fontWeight: 500 }}>
          高级设置 · 消息与协作额度
        </summary>
        <div style={{ marginTop: 12 }}>
          <Space wrap size={16}>
            <div>
              <div style={{ fontSize: 12, marginBottom: 4 }}>
                每分钟消息额度（0–32）
              </div>
              <InputNumber
                min={0}
                max={32}
                precision={0}
                disabled={creating}
                aria-label="每分钟消息额度"
                value={messageBudget}
                onChange={(v) =>
                  setMessageBudget(
                    typeof v === 'number'
                      ? v
                      : DEFAULT_BUDGET_POLICY.messageBudget,
                  )
                }
              />
            </div>
            <div>
              <div style={{ fontSize: 12, marginBottom: 4 }}>
                协作跳数上限（0–16）
              </div>
              <InputNumber
                min={0}
                max={16}
                precision={0}
                disabled={creating}
                aria-label="协作跳数上限"
                value={hopBudget}
                onChange={(v) =>
                  setHopBudget(
                    typeof v === 'number' ? v : DEFAULT_BUDGET_POLICY.hopBudget,
                  )
                }
              />
            </div>
          </Space>
        </div>
      </details>

      <Space wrap style={{ justifyContent: 'flex-end', width: '100%' }}>
        {onCancel && (
          <Button onClick={onCancel} disabled={creating}>
            取消
          </Button>
        )}
        <Button
          type="primary"
          loading={creating}
          disabled={!displayName.trim()}
          onClick={() => void handleCreate()}
        >
          {submitLabel}
        </Button>
      </Space>
    </Space>
  );
};
