import { ResponsiveDrawer as Drawer } from '@/components/ResponsiveOverlay';
import { errorContent } from '@/components/RecoveryMessage';
import { McpBindingEditorPanel } from '@/components/QuickSettings/McpBindingConfigPanel';
import { formatMcpApiError } from '@/components/QuickSettings/mcpPayload';
import {
  getMcpBinding,
  getMcpBindingConnection,
} from '@/services/platform/mcpBindingsApi';
import type {
  ExternalAgentBindingDto,
  McpBindingConnectionDto,
} from '@/services/platform/mcpBindingsApi';
import { CameraOutlined, ReloadOutlined } from '@ant-design/icons';
import { useModel } from '@umijs/max';
import { WorkNodeSelect } from '@/components/WorkNodeSelect';
import {
  extractNodeApiError,
  LOCAL_NODE_VALUE,
  rebindAgentNode,
  agentNodeDriver,
} from '@/services/platform/distributedNodesApi';
import {
  Alert,
  Button,
  ConfigProvider,
  Form,
  Input,
  InputNumber,
  Select,
  Space,
  Spin,
  Switch,
  message,
} from 'antd';
import * as React from 'react';
import { useEffect, useRef, useState } from 'react';
import { useChatModelCatalog } from '@/hooks/useChatModelCatalog';
import AgentToolModeField from '@/components/AgentToolMode';
import {
  getWorkspaceAgent,
  listAgentCliModels,
  listCapabilities,
  updateWorkspaceAgent,
} from '@/services/platform/api';
import type { CapabilityDto, CliTaskExecutionMode, WorkspaceAgentDto } from '@/services/platform/api';
import { loadAgentAccessLevel, saveAgentAccessLevel } from '../client/agentChatApi';
import type { PermissionMode } from '../types/chatStateTypes';
import { getAgentName } from '../hooks/useChatState';
import AgentAvatarPicker from './AgentAvatarPicker';
import CliModelField from './CliModelField';
import { isManagementCapability } from '@/services/platform/managementGrant';
import { useManagementGrant } from './ManagementGrantSwitch';
import AgentQuickPermissionsSection from './AgentQuickPermissionsSection';
import { ProfileAvatar } from './ProfileAvatar';
import { agentSource } from './agentSource';

const modelTheme = {
  components: {
    Select: {
      optionSelectedBg: 'var(--pudding-chat-accent-soft, #eaf0ff)',
      optionSelectedColor: 'var(--pudding-chat-text, #182338)',
      optionActiveBg: 'var(--pudding-chat-surface-muted, #f2f4f7)',
    },
  },
};

interface AgentQuickEditDrawerProps {
  workspaceId: string;
  agent: WorkspaceAgentDto;
  onClose: () => void;
  onUpdated: (agent: WorkspaceAgentDto) => void;
  onDeleted?: (agentId: string) => void;
  onPermissionModeChanged?: (mode: PermissionMode) => void;
}

function resolveTaskExecutionMode(agent: WorkspaceAgentDto): CliTaskExecutionMode {
  const mode = agent.cliTaskExecutionMode?.trim().toLowerCase();
  if (mode === 'none' || mode === 'readonly' || mode === 'worktree') return mode;
  return agent.cliAllowDelegationNativeTools
    ? 'worktree'
    : agent.cliAllowDelegationReadOnly
      ? 'readonly'
      : 'none';
}

interface QuickEditFields {
  name: string;
  nodeBinding?: string;
  description?: string;
  model?: string;
  isEnabled: boolean;
  toolCalling?: WorkspaceAgentDto['toolCalling'];
  maxRounds?: number;
  maxToolCallsTotal?: number;
}

const McpAgentQuickEditDrawer: React.FC<AgentQuickEditDrawerProps> = ({
  workspaceId,
  agent,
  onClose,
  onUpdated,
  onDeleted,
}) => {
  const [binding, setBinding] = useState<ExternalAgentBindingDto | null>(null);
  const [connection, setConnection] = useState<McpBindingConnectionDto | null>(null);
  const [connectionError, setConnectionError] = useState<string | null>(null);
  const [tokenOnce, setTokenOnce] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const [loadFailure, setLoadFailure] = useState('');
  const [revision, setRevision] = useState(0);

  useEffect(() => {
    let active = true;
    setLoading(true);
    setLoadFailure('');
    setConnectionError(null);
    setTokenOnce(null);
    Promise.all([
      getMcpBinding(workspaceId, agent.agentId),
      getMcpBindingConnection(workspaceId, agent.agentId).catch((e) => {
        if (active) {
          setConnectionError(
            formatMcpApiError(e, '暂时无法读取该外部接入的端点信息，请重试。'),
          );
        }
        return null;
      }),
    ])
      .then(([b, c]) => {
        if (!active) return;
        setBinding(b);
        setConnection(c);
      })
      .catch((e) => {
        if (!active) return;
        setLoadFailure(formatMcpApiError(e, '无法读取外部接入配置，请重试。'));
      })
      .finally(() => {
        if (active) setLoading(false);
      });
    return () => {
      active = false;
    };
  }, [workspaceId, agent.agentId, revision]);

  const handleClose = () => {
    setTokenOnce(null);
    onClose();
  };

  const syncParent = (updated: ExternalAgentBindingDto) => {
    setBinding(updated);
    onUpdated({
      ...agent,
      name: updated.displayName,
      displayName: updated.displayName,
      isEnabled: updated.enabled,
    });
  };

  return (
    <Drawer
      title="编辑外部接入（MCP）"
      open
      width="min(560px, 100vw)"
      onClose={handleClose}
      footer={
        <Space>
          <Button type="primary" onClick={handleClose}>
            完成
          </Button>
        </Space>
      }
    >
      <Spin spinning={loading}>
        {loadFailure && (
          <Alert
            type="error"
            showIcon
            message="读取外部接入设置失败"
            description={loadFailure}
            action={
              <Button size="small" onClick={() => setRevision((n) => n + 1)}>
                重试
              </Button>
            }
          />
        )}
        {!loading && !loadFailure && binding && (
          <McpBindingEditorPanel
            workspaceId={workspaceId}
            binding={binding}
            connection={connection}
            connectionError={connectionError}
            onRetryConnection={() => setRevision((n) => n + 1)}
            tokenOnce={tokenOnce}
            onBindingChange={syncParent}
            onSecretIssued={(issue) => {
              syncParent(issue.binding);
              setConnection(issue.connection);
              setConnectionError(null);
              setTokenOnce(issue.tokenOnce);
            }}
            onBindingDeleted={(agentId) => {
              setBinding(null);
              setConnection(null);
              onDeleted?.(agentId);
              handleClose();
            }}
            onSecretRevoked={(revoked) => {
              syncParent(revoked);
              setTokenOnce(null);
            }}
          />
        )}
      </Spin>
    </Drawer>
  );
};

const StandardAgentQuickEditDrawer: React.FC<AgentQuickEditDrawerProps> = ({
  workspaceId,
  agent,
  onClose,
  onUpdated,
  onPermissionModeChanged,
}) => {
  const [form] = Form.useForm<QuickEditFields>();
  const { initialState } = useModel('@@initialState');
  const canAdmin = initialState?.currentUser?.access === 'admin';
  const selectedModel = Form.useWatch('model', form);
  const [detail, setDetail] = useState<WorkspaceAgentDto>(agent);
  const grant = useManagementGrant(workspaceId, detail, (updated) => {
    setDetail(updated);
    onUpdated(updated);
  });
  const [loadingDetail, setLoadingDetail] = useState(true);
  const [saving, setSaving] = useState(false);
  const [pickerOpen, setPickerOpen] = useState(false);
  const [error, setError] = useState('');
  const [detailFailed, setDetailFailed] = useState(false);
  const [revision, setRevision] = useState(0);
  const agentSourceRef = useRef({ cliDriver: agent.cliDriver, cliInstallationId: agent.cliInstallationId });
  agentSourceRef.current = { cliDriver: agent.cliDriver, cliInstallationId: agent.cliInstallationId };
  const [capabilities, setCapabilities] = useState<CapabilityDto[]>([]);
  const [loadingCapabilities, setLoadingCapabilities] = useState(false);
  const [selectedCapabilityIds, setSelectedCapabilityIds] = useState<string[]>(
    agent.selectedCapabilityIds ?? [],
  );
  const [capabilitiesEdited, setCapabilitiesEdited] = useState(false);
  const [initialPermissionMode, setInitialPermissionMode] = useState<PermissionMode>('auto');
  const [permissionMode, setPermissionMode] = useState<PermissionMode>('auto');
  const [delegationMode, setDelegationMode] = useState<'text' | 'read' | 'native'>(
    agent.cliAllowDelegationNativeTools ? 'native' : agent.cliAllowDelegationReadOnly ? 'read' : 'text',
  );
  const [taskExecutionMode, setTaskExecutionMode] = useState<CliTaskExecutionMode>(
    resolveTaskExecutionMode(agent),
  );
  const isCli = Boolean(detail.cliInstallationId || detail.cliDriver);
  const { groups, loading: loadingModels, reload } = useChatModelCatalog(!isCli && !loadingDetail && !detailFailed);

  useEffect(() => {
    let active = true;
    setLoadingDetail(true);
    setDetailFailed(false);
    getWorkspaceAgent(workspaceId, agent.agentId)
      .then((full) => {
        if (!active) return;
        const merged: WorkspaceAgentDto = {
          ...full,
          cliDriver: full.cliDriver ?? agentSourceRef.current.cliDriver,
          cliInstallationId: full.cliInstallationId ?? agentSourceRef.current.cliInstallationId,
        };
        setDetail(merged);
        setSelectedCapabilityIds(merged.selectedCapabilityIds ?? []);
        setCapabilitiesEdited(false);
        setDelegationMode(merged.cliAllowDelegationNativeTools ? 'native' : merged.cliAllowDelegationReadOnly ? 'read' : 'text');
        setTaskExecutionMode(resolveTaskExecutionMode(merged));
        const routeKey =
          merged.preferredProviderId && merged.preferredModelId
            ? `${merged.preferredProviderId}/${merged.preferredModelId}`
            : undefined;
        form.setFieldsValue({
          name: getAgentName(merged),
          nodeBinding: merged.nodeBinding ?? LOCAL_NODE_VALUE,
          description: merged.description ?? '',
          model: merged.cliInstallationId || merged.cliDriver ? merged.cliModelId ?? '' : routeKey,
          isEnabled: merged.isEnabled,
          toolCalling: merged.toolCalling,
          maxRounds: merged.maxRounds ?? undefined,
          maxToolCallsTotal: merged.maxToolCallsTotal ?? undefined,
        });
      })
      .catch(() => {
        if (!active) return;
        setDetailFailed(true);
      })
      .finally(() => {
        if (active) setLoadingDetail(false);
      });
    return () => {
      active = false;
    };
  }, [workspaceId, agent.agentId, form, revision]);

  useEffect(() => {
    let active = true;
    loadAgentAccessLevel(workspaceId, agent.agentId)
      .then((state) => {
        if (!active || !state) return;
        setInitialPermissionMode(state.mode);
        setPermissionMode(state.mode);
      })
      .catch(() => {});
    return () => {
      active = false;
    };
  }, [workspaceId, agent.agentId, revision]);

  useEffect(() => {
    if (isCli || loadingDetail || detailFailed || typeof listCapabilities !== 'function') return;
    let active = true;
    setLoadingCapabilities(true);
    listCapabilities(true)
      .then((items) => {
        if (active) setCapabilities(Array.isArray(items) ? items : []);
      })
      .catch(() => {
        if (active) setCapabilities([]);
      })
      .finally(() => {
        if (active) setLoadingCapabilities(false);
      });
    return () => {
      active = false;
    };
  }, [isCli, loadingDetail, detailFailed]);

  const handleSubmit = async (values: QuickEditFields) => {
    if (saving || grant.managementGrantLoading || loadingDetail || detailFailed) return;
    setSaving(true);
    setError('');
    try {
      const group = !isCli
        ? groups.find((g) => g.models.some((m) => m.routeKey === values.model))
        : undefined;
      const model = group?.models.find((m) => m.routeKey === values.model);
      const changed = isCli
        ? (values.model ?? '') !== (detail.cliModelId ?? '')
        : values.model !== (detail.preferredProviderId && detail.preferredModelId
            ? `${detail.preferredProviderId}/${detail.preferredModelId}` : undefined);
      if (changed && !isCli && !model) {
        setError('这个模型暂时不可用，请刷新列表后重新选择。');
        return;
      }

      const initialNodeBinding = detail.nodeBinding ?? LOCAL_NODE_VALUE;
      const nextNodeBinding = values.nodeBinding ?? initialNodeBinding;
      const nodeBindingChanged = nextNodeBinding !== initialNodeBinding;
      if (nodeBindingChanged) {
        await rebindAgentNode(workspaceId, detail.agentId, nextNodeBinding);
      }

      const updated = await updateWorkspaceAgent(workspaceId, detail.agentId, {
        name: values.name.trim(),
        description: values.description?.trim() ?? '',
        isEnabled: values.isEnabled,
        toolCalling: isCli ? undefined : values.toolCalling,
        selectedCapabilityIds: !isCli && capabilitiesEdited
          ? selectedCapabilityIds.filter((id) => !isManagementCapability(id))
          : undefined,
        cliAllowDelegationReadOnly: isCli ? delegationMode === 'read' : undefined,
        cliAllowDelegationNativeTools: isCli ? delegationMode === 'native' : undefined,
        cliTaskExecutionMode: isCli ? taskExecutionMode : undefined,
        explorerModel: detail.explorerModel,
        researcherModel: detail.researcherModel,
        plannerModel: detail.plannerModel,
        reviewerModel: detail.reviewerModel,
        developerModel: detail.developerModel,
        deployerModel: detail.deployerModel,
        testerModel: detail.testerModel,
        ...(changed && (isCli
          ? { cliModelId: values.model ?? '' }
          : { preferredProviderId: group?.providerId, preferredModelId: model?.modelId })),
        maxRounds: isCli ? undefined : values.maxRounds,
        maxToolCallsTotal: isCli ? undefined : values.maxToolCallsTotal,
      });
      if (permissionMode !== initialPermissionMode) {
        const saved = await saveAgentAccessLevel(workspaceId, detail.agentId, permissionMode);
        if (saved) onPermissionModeChanged?.(permissionMode);
      }
      const toolModeChanged = !isCli && JSON.stringify(values.toolCalling) !== JSON.stringify(detail.toolCalling);
      const taskModeChanged = isCli && taskExecutionMode !== resolveTaskExecutionMode(detail);
      message.success(toolModeChanged ? '工具设置已保存，请新建会话使用' :
        changed ? '对话模型已更新，下一条消息生效' :
        taskModeChanged ? '派单执行档位已保存，下一轮派单生效' : '智能体配置已保存');
      onUpdated({
        ...updated,
        nodeBinding: nextNodeBinding,
        cliModelId: updated.cliModelId,
        cliDriver: updated.cliDriver ?? detail.cliDriver,
        cliInstallationId:
          updated.cliInstallationId ?? detail.cliInstallationId,
      });
      onClose();
    } catch (err) {
      setError(extractNodeApiError(err, '保存失败，请重试'));
    } finally {
      setSaving(false);
    }
  };

  return (
    <Drawer
      title="编辑智能体"
      open
      width="min(420px, 100vw)"
      onClose={() => {
        if (!saving) onClose();
      }}
      footer={
        <Space>
          <Button onClick={onClose} disabled={saving}>
            取消
          </Button>
          <Button type="primary" disabled={loadingDetail || detailFailed || grant.managementGrantLoading} loading={saving} onClick={() => form.submit()}>
            保存修改
          </Button>
        </Space>
      }
    >
      <Spin spinning={loadingDetail}>
        {detailFailed && <Alert type="error" message="没能读取智能体设置，请重新加载。"
          action={<Button size="small" onClick={() => setRevision(n => n + 1)}>重试</Button>} />}
        {/* 头像设置区 */}
        <div
          style={{
            display: 'flex',
            alignItems: 'center',
            gap: 14,
            marginBottom: 20,
            padding: 12,
            borderRadius: 10,
            background: 'var(--pudding-chat-surface-muted, #f8fafc)',
          }}
        >
          <button
            type="button"
            aria-label="选择新头像"
            disabled={loadingDetail || saving}
            style={{
              border: 0,
              padding: 0,
              background: 'transparent',
              borderRadius: '50%',
              cursor: 'pointer',
            }}
            onClick={() => setPickerOpen(true)}
          >
            <ProfileAvatar agent={detail} size={56} />
          </button>
          <div>
            <Button
              size="small"
              icon={<CameraOutlined />}
              aria-label="更换头像"
              disabled={loadingDetail || saving}
              onClick={() => setPickerOpen(true)}
            >
              更换头像
            </Button>
            <div
              style={{
                fontSize: 12,
                marginTop: 6,
                color: 'var(--pudding-chat-text-subtle)',
              }}
            >
              选择预设或上传图片，头像单独保存
            </div>
          </div>
        </div>
        {pickerOpen && (
          <AgentAvatarPicker
            workspaceId={workspaceId}
            agent={detail}
            onClose={() => setPickerOpen(false)}
            onUpdated={(updated) => {
              setDetail(updated);
              onUpdated(updated);
            }}
          />
        )}

        <Form
          form={form}
          layout="vertical"
          disabled={saving || loadingDetail || detailFailed}
          onFinish={(v) => void handleSubmit(v)}
        >
          <Form.Item
            name="name"
            label="名称"
            rules={[
              { required: true, whitespace: true, message: '请输入智能体名称' },
            ]}
          >
            <Input maxLength={100} placeholder="智能体名称" />
          </Form.Item>

          <Form.Item
            name="nodeBinding"
            label="工作节点"
            rules={[{ required: true, message: '请选择工作节点' }]}
          >
            <WorkNodeSelect
              workspaceId={workspaceId}
              canAdmin={canAdmin}
              mode="edit"
              currentAgentId={detail.agentId}
              cliDriver={agentNodeDriver(detail)}
              disabled={saving || loadingDetail || detailFailed}
            />
          </Form.Item>

          <Form.Item name="description" label="职责描述">
            <Input.TextArea
              autoSize={{ minRows: 2, maxRows: 4 }}
              placeholder="用一句话说明它负责什么"
            />
          </Form.Item>

          <ConfigProvider theme={modelTheme}>
            {!loadingDetail && !detailFailed && (isCli ? (
              <CliModelField
                sourceLabel={agentSource(detail.cliDriver, detail.cliInstallationId).label}
                loadKey={`agent:${workspaceId}:${detail.agentId}`}
                fetchModels={(signal, opts) => listAgentCliModels(workspaceId, detail.agentId, signal, opts)}
              />
            ) : (
              <Form.Item name="model" label="对话模型 · API"
                extra={loadingModels || groups.length ? '下一条消息生效，之前的回复保留原模型。' : (
                  <span>暂时没有可选的对话模型。
                    <Button size="small" type="link" icon={<ReloadOutlined />} onClick={reload}>重试</Button>
                    <a href="/admin/llm-resource-pool" target="_blank" rel="noreferrer">去添加模型</a>
                  </span>
                )}>
                <Select
                  showSearch
                  loading={loadingModels}
                  optionFilterProp="label"
                  placeholder="选择对话模型"
                  notFoundContent="没有找到这个模型，请换个名称搜索"
                  labelRender={({ label }) => label ?? detail.preferredModelId}
                  options={groups.map((g) => ({
                    label: g.providerName,
                    options: g.models.map((m) => ({
                      value: m.routeKey,
                      label: `${m.name || m.modelId} · ${g.providerName}`,
                    })),
                  }))}
                />
              </Form.Item>
            ))}
          </ConfigProvider>

          <Form.Item name="isEnabled" label="启用状态" valuePropName="checked">
            <Switch checkedChildren="已启用" unCheckedChildren="已停用" />
          </Form.Item>

          {!loadingDetail && !detailFailed && (
            <AgentQuickPermissionsSection
              {...grant}
              kind={isCli ? 'cli' : 'builtin'}
              permissionMode={permissionMode}
              onPermissionModeChange={setPermissionMode}
              disabled={saving}
              capabilities={capabilities}
              loadingCapabilities={loadingCapabilities}
              selectedCapabilityIds={selectedCapabilityIds}
              onSelectedCapabilityIdsChange={(ids) => {
                setCapabilitiesEdited(true);
                setSelectedCapabilityIds(ids);
              }}
              delegationMode={delegationMode}
              onDelegationModeChange={setDelegationMode}
              taskExecutionMode={taskExecutionMode}
              onTaskExecutionModeChange={setTaskExecutionMode}
              workspaceId={workspaceId}
              showAdminLink
            />
          )}

          {!isCli && !loadingDetail && !detailFailed && (
            <AgentToolModeField
              providerId={selectedModel?.split('/')[0] ?? detail.preferredProviderId}
              modelField="model"
            />
          )}

          {!isCli && (
            <details style={{ marginBottom: 12 }}>
              <summary
                style={{ cursor: 'pointer', fontSize: 13, marginBottom: 8 }}
              >
                高级设置
              </summary>
              <Form.Item
                label="每次执行的最大轮数"
                name="maxRounds"
                rules={[{ type: 'integer', min: 1 }]}
              >
                <InputNumber
                  min={1}
                  precision={0}
                  placeholder="沿用默认值"
                  style={{ width: '100%' }}
                />
              </Form.Item>
              <Form.Item
                label="每次执行的最大工具调用数"
                name="maxToolCallsTotal"
                rules={[{ type: 'integer', min: 1 }]}
              >
                <InputNumber
                  min={1}
                  precision={0}
                  placeholder="沿用默认值"
                  style={{ width: '100%' }}
                />
              </Form.Item>
            </details>
          )}

          {error && <Alert type="error" showIcon message={errorContent(error)} />}
        </Form>
      </Spin>
    </Drawer>
  );
};

const AgentQuickEditDrawer: React.FC<AgentQuickEditDrawerProps> = (props) => {
  if (props.agent.agentId.startsWith('mcp.')) {
    return <McpAgentQuickEditDrawer {...props} />;
  }
  return <StandardAgentQuickEditDrawer {...props} />;
};

export default AgentQuickEditDrawer;
