import {
  canDevelop,
  resolveWorkspaceRole,
  roleAccessLevel,
  workspaceRoleFor,
  workspaceRoleOptions,
  type WorkspaceRole,
} from '@/contracts/workspaceRole';
import { buildTasksPath } from '@/utils/taskNavigation';
import { errorContent } from '@/components/RecoveryMessage';
import {
  ArrowLeftOutlined,
  ApiOutlined,
  ClusterOutlined,
  DeleteOutlined,
  EditOutlined,
  PlusOutlined,
  ProjectOutlined,
  RobotOutlined,
  SettingOutlined,
  TeamOutlined,
  ThunderboltOutlined,
  ToolOutlined,
  UserAddOutlined,
} from '@ant-design/icons';
import {
  PageContainer,
  type ProColumns,
  ProForm,
  ProFormSelect,
  ProFormSwitch,
  ProFormText,
  ProFormTextArea,
  ProTable,
  type ActionType,
} from '@ant-design/pro-components';
import {
  App,
  Alert,
  Badge,
  Button,
  Descriptions,
  Empty,
  Form,
  Input,
  Popconfirm,
  Select,
  Space,
  Spin,
  Table,
  Tag,
  Tabs,
  Tooltip,
  Typography,
  theme,
} from 'antd';
import React, { useEffect, useRef, useState } from 'react';
import { history, useLocation, useModel, useParams } from '@umijs/max';
import { ResponsiveDrawer as Drawer, ResponsiveModal as Modal } from '@/components/ResponsiveOverlay';
import { useViewportMode } from '@/hooks/useViewportMode';
import { WorkspaceAccessGuard } from '@/components/WorkspaceAccessGuard';
import { ChannelTrustSettings } from '../ChannelTrustSettings';
import {
  addWorkspaceMemberDirect as addWorkspaceMember,
  createWorkspaceAgent,
  createWorkspaceChannel,
  createWorkspaceSkill,
  createKnowledgeBase,
  createWorkflow,
  deleteWorkspaceAgent,
  getWorkspaceAgent,
  deleteWorkspaceChannel,
  deleteWorkspaceSkill,
  deleteKnowledgeBase,
  deleteWorkflow,
  getWorkspace,
  listAgentAvatars,
  listCapabilities,
  listGlobalAgentTemplates,
  listLlmModels,
  listLlmProviders,
  listSkillPackages,
  listKnowledgeBases,
  listWorkspaceMemberCandidates,
  listWorkspaceAgents,
  listWorkspaceChannels,
  listWorkspaceMembersDirect as listWorkspaceMembers,
  listWorkspaceSkills,
  listChannelProviders,
  listWorkflows,
  removeWorkspaceMemberDirect as removeWorkspaceMember,
  updateWorkspace,
  updateWorkspaceMemberRole,
  updateWorkspaceAgent,
  updateWorkspaceChannel,
  updateChannelProvider,
  updateWorkspaceSkill,
  updateKnowledgeBase,
  updateWorkflow,
  type AddWorkspaceMemberRequest,
  type AgentAvatarDto,
  type AppUserDto,
  type CapabilityDto,
  type ChannelProviderDto,
  type CreateWorkspaceAgentRequest,
  type GlobalAgentTemplateDto,
  type KnowledgeBaseDto,
  type LlmModelDto,
  type LlmProviderDto,
  type SkillPackageDto,
  type UpsertKnowledgeBaseRequest,
  type UpsertWorkflowRequest,
  type UpsertWorkspaceChannelRequest,
  type UpsertWorkspaceSkillRequest,
  type UpdateWorkspaceAgentRequest,
  type UpdateChannelProviderRequest,
  type UpdateWorkspaceRequest,
  type WorkspaceAgentDto,
  type WorkspaceChannelDto,
  type WorkflowDto,
  type WorkspaceMemberDto,
  type WorkspaceSkillDto,
  type WorkspaceWithPermDto,
} from '@/services/platform/api';
import {
  buildWorkspacePath,
  buildWorkspaceSettingsPath,
  getWorkspaceAccessLevelColor,
  getWorkspaceAccessLevelLabel,
} from '@/utils/workspaceNavigation';
import { isWorkspaceAccessDeniedError } from '@/utils/workspaceAccessEvents';
import { WorkspacePathFormItems } from '@/components/WorkspacePathPicker';
import {
  extractNodeApiError,
  LOCAL_NODE_VALUE,
  listDistributedNodes,
  rebindAgentNode,
  type DistributedNodeDto,
} from '@/services/platform/distributedNodesApi';
import {
  buildEditProjectBasePathPayload,
  extractApiErrorMessage,
} from '@/components/WorkspacePathPicker/pathValidation';
import WorkspaceAgentSettingsDrawer, {
  type WorkspaceAgentFormValues,
} from './WorkspaceAgentSettingsDrawer';

import { CompanySharingBadge, policyLabel, WorkspacePermissionFields } from '../WorkspacePermissions';

const { Text } = Typography;
const QuickSettingsModal = React.lazy(() => import('@/components/QuickSettings/QuickSettingsModal'));

function roleLabel(role: WorkspaceRole) {
  return workspaceRoleOptions.find((option) => option.value === role)?.label;
}

// ─── 工作流 Tab ───────────────────────────────────────────────────────────────

const WORKFLOW_STATUSES = [
  { label: '草稿', value: 'Draft' },
  { label: '激活', value: 'Active' },
  { label: '暂停', value: 'Paused' },
];

const STATUS_COLORS: Record<string, string> = {
  Draft: 'default', Active: 'green', Paused: 'orange',
};

const WorkflowsTab: React.FC<{ workspaceId: string }> = ({ workspaceId }) => {
  const isLimited = true;
  const { message } = App.useApp();
  const tableRef = useRef<ActionType>(undefined);
  const [drawerOpen, setDrawerOpen] = useState(false);
  const [editItem, setEditItem] = useState<WorkflowDto | null>(null);
  const [form] = Form.useForm<UpsertWorkflowRequest>();

  const openCreate = () => {
    setEditItem(null);
    form.resetFields();
    form.setFieldsValue({ status: 'Draft', isEnabled: true });
    setDrawerOpen(true);
  };

  const openEdit = (item: WorkflowDto) => {
    setEditItem(item);
    form.setFieldsValue(item);
    setDrawerOpen(true);
  };

  const handleSave = async () => {
    try {
      const values = await form.validateFields();
      if (editItem) {
        await updateWorkflow(workspaceId, editItem.workflowId, values);
        message.success('工作流已更新');
      } else {
        await createWorkflow(workspaceId, values);
        message.success('工作流已创建');
      }
      setDrawerOpen(false);
      tableRef.current?.reload();
    } catch (err: unknown) {
      if (err && typeof err === 'object' && 'errorFields' in err) return;
      message.error('保存失败');
    }
  };

  const handleDelete = async (workflowId: string) => {
    await deleteWorkflow(workspaceId, workflowId);
    message.success('工作流已删除');
    tableRef.current?.reload();
  };

  const columns: ProColumns<WorkflowDto>[] = [
    { title: '名称', dataIndex: 'name', width: 160 },
    {
      title: '状态',
      dataIndex: 'status',
      width: 100,
      render: (_, r) => <Tag color={STATUS_COLORS[r.status] ?? 'default'}>{r.status}</Tag>,
    },
    { title: '描述', dataIndex: 'description', ellipsis: true },
    {
      title: '启用',
      dataIndex: 'isEnabled',
      width: 80,
      render: (_, r) => r.isEnabled
        ? <Badge status="processing" text="启用" />
        : <Badge status="default" text="停用" />,
    },
    {
      title: '创建时间',
      dataIndex: 'createdAt',
      width: 160,
      render: (v) => new Date(v as string).toLocaleString('zh-CN'),
    },
  ];

  if (!isLimited) {
    columns.push({
      title: '操作',
      width: 100,
      render: (_, r) => (
        <Space size={4}>
          <Button size="small" icon={<EditOutlined />} onClick={() => openEdit(r)} />
          <Popconfirm title="确认删除？" onConfirm={() => handleDelete(r.workflowId)} okButtonProps={{ danger: true }}>
            <Button size="small" danger icon={<DeleteOutlined />} />
          </Popconfirm>
        </Space>
      ),
    });
  }

  return (
    <>
      <Alert
        showIcon
        type="info"
        message="此处仅供查看旧版工作流"
        description="要创建或编辑工作流，请打开当前工作区的工作流编排器。"
        action={
          <Button onClick={() => history.push(buildTasksPath(workspaceId), { taskEntry: 'studio' })}>
            打开工作流编排器
          </Button>
        }
        style={{ marginBottom: 12 }}
      />
      <ProTable<WorkflowDto>
        actionRef={tableRef}
        rowKey="workflowId"
        columns={columns}
        request={async () => {
          const data = await listWorkflows(workspaceId);
          return { data, success: true };
        }}
        search={false}
        locale={{
          emptyText: (
            <Empty
              image={Empty.PRESENTED_IMAGE_SIMPLE}
              description="暂无旧版工作流"
            />
          ),
        }}
        toolBarRender={isLimited ? false : () => [
          <Button key="add" type="primary" icon={<PlusOutlined />} onClick={openCreate}>新建工作流</Button>,
        ]}
      />
      {!isLimited && (
        <Drawer
          title={editItem ? '编辑工作流' : '新建工作流'}
          open={drawerOpen}
          width={560}
          onClose={() => setDrawerOpen(false)}
          extra={<Button type="primary" onClick={handleSave}>保存</Button>}
        >
          <ProForm form={form} submitter={false} layout="vertical">
            <ProFormText name="name" label="名称" rules={[{ required: true }]} />
            <ProFormSelect name="status" label="状态" options={WORKFLOW_STATUSES} rules={[{ required: true }]} />
            <ProFormTextArea name="description" label="描述" rows={2} />
            <ProFormTextArea name="definitionJson" label="工作流定义 JSON" rows={8} placeholder='填写步骤和连线' />
            <ProFormSwitch name="isEnabled" label="启用" />
          </ProForm>
        </Drawer>
      )}
    </>
  );
};

// ─── Agent 管理 Tab ───────────────────────────────────────────────────────────

const WorkspaceAgentsTab: React.FC<{
  workspaceId: string;
  workspaceName?: string;
  canWrite?: boolean;
  canAdmin?: boolean;
}> = ({ workspaceId, workspaceName, canWrite = true, canAdmin = false }) => {
  const { message } = App.useApp();
  const tableRef = useRef<ActionType>(undefined);
  const [drawerOpen, setDrawerOpen] = useState(false);
  const [drawerLoading, setDrawerLoading] = useState(false);
  /** 每次把新的服务端数据 / 模板快照写入表单后递增，工作台据此刷新未保存基线。 */
  const [drawerDataVersion, setDrawerDataVersion] = useState(0);
  const [editItem, setEditItem] = useState<WorkspaceAgentDto | null>(null);
  const [nodes, setNodes] = useState<DistributedNodeDto[]>([]);
  const [globalTemplates, setGlobalTemplates] = useState<GlobalAgentTemplateDto[]>([]);
  const [avatars, setAvatars] = useState<AgentAvatarDto[]>([]);
  const [providers, setProviders] = useState<LlmProviderDto[]>([]);
  const [models, setModels] = useState<LlmModelDto[]>([]);
  const [memoryModels, setMemoryModels] = useState<LlmModelDto[]>([]);
  const [embeddingModels, setEmbeddingModels] = useState<LlmModelDto[]>([]);
  const [capabilities, setCapabilities] = useState<CapabilityDto[]>([]);
  const [skillPackages, setSkillPackages] = useState<SkillPackageDto[]>([]);
  const [loadingModels, setLoadingModels] = useState(false);
  const [loadingMemoryModels, setLoadingMemoryModels] = useState(false);
  const [loadingEmbeddingModels, setLoadingEmbeddingModels] = useState(false);
  const [grantTargetKeys, setGrantTargetKeys] = useState<string[]>([]);
  const [skillTargetKeys, setSkillTargetKeys] = useState<string[]>([]);
  const [form] = Form.useForm<WorkspaceAgentFormValues>();
  const selectedSourceTemplateId = Form.useWatch('sourceTemplateId', form);

  useEffect(() => {
    listGlobalAgentTemplates().then(setGlobalTemplates).catch(() => {});
    listAgentAvatars(true).then(setAvatars).catch(() => {});
    listLlmProviders().then(setProviders).catch(() => {});
    listCapabilities(true).then(setCapabilities).catch(() => {});
    listSkillPackages(true).then(setSkillPackages).catch(() => {});
    listDistributedNodes(workspaceId).then((res) => setNodes(res.nodes)).catch(() => setNodes([]));
  }, [workspaceId]);

  const nodeNameMap = React.useMemo(() => {
    const map = new Map<string, string>();
    for (const node of nodes) map.set(node.nodeId, node.name);
    return map;
  }, [nodes]);

  const defaultCapIds = React.useMemo(
    () => capabilities
      .filter((capability) =>
        !capability.requiresShellExecution
        && !capability.requiresFileWrite
        && !capability.requiresNetworkAccess)
      .map((capability) => capability.capabilityId),
    [capabilities],
  );

  const grantCapabilities = React.useMemo(
    () => capabilities.filter((capability) =>
      capability.requiresShellExecution
      || capability.requiresFileWrite
      || capability.requiresNetworkAccess),
    [capabilities],
  );

  const normalizeTemplateId = (value?: string) =>
    value?.startsWith('global:') ? value.slice('global:'.length) : value;

  const selectedTemplate = globalTemplates.find(
    (template) => template.templateId === normalizeTemplateId(selectedSourceTemplateId),
  );

  const loadModels = async (
    providerId: string | undefined,
    setter: React.Dispatch<React.SetStateAction<LlmModelDto[]>>,
    setLoading: React.Dispatch<React.SetStateAction<boolean>>,
    embeddingOnly = false,
  ) => {
    if (!providerId) {
      setter([]);
      return;
    }
    setLoading(true);
    try {
      const result = await listLlmModels(providerId);
      setter(result.filter((model) =>
        !model.isDeprecated && (!embeddingOnly || model.isEmbedding)));
    } finally {
      setLoading(false);
    }
  };

  const loadAgentModelOptions = async (values: Partial<WorkspaceAgentFormValues>) => {
    await Promise.all([
      loadModels(values.preferredProviderId, setModels, setLoadingModels),
      loadModels(values.memoryLlmProviderId, setMemoryModels, setLoadingMemoryModels),
      loadModels(values.embeddingProviderId, setEmbeddingModels, setLoadingEmbeddingModels, true),
    ]);
  };

  const syncGrantState = (selectedCapabilityIds: string[] = [], selectedSkillIds: string[] = []) => {
    setGrantTargetKeys(selectedCapabilityIds.filter((id) =>
      grantCapabilities.some((capability) => capability.capabilityId === id)));
    setSkillTargetKeys(selectedSkillIds);
  };

  const applyTemplateSnapshot = async (template: GlobalAgentTemplateDto) => {
    const selectedCapabilityIds = template.selectedCapabilityIds ?? defaultCapIds;
    const values: Partial<WorkspaceAgentFormValues> = {
      name: template.name,
      description: template.description,
      sourceTemplateId: `global:${template.templateId}`,
      role: template.role,
      systemPrompt: template.systemPrompt,
      userPromptTemplate: template.userPromptTemplate,
      preferredProviderId: template.preferredProviderId,
      preferredModelId: template.preferredModelId,
      memoryLlmProviderId: template.memoryLlmProviderId,
      memoryLlmModelId: template.memoryLlmModelId,
      embeddingProviderId: template.embeddingProviderId,
      embeddingModelId: template.embeddingModelId,
      memorySearchMode: template.memorySearchMode ?? 'deep',
      reasoningEffort: template.reasoningEffort,
      maxRounds: template.maxRounds ?? 200,
      maxElapsedSeconds: template.maxElapsedSeconds ?? 2400,
      maxToolCallsTotal: template.maxToolCallsTotal ?? 100,
      containerImage: template.containerImage,
      selectedCapabilityIds,
      skillPackageIds: template.selectedSkillPackageIds ?? [],
      soulMdContent: template.personaPrompt,
      agentsMdContent: template.agentsPrompt,
      toolsMdContent: template.toolsDescription,
      bootstrapMdContent: template.bootstrapTemplate,
      memoryMdContent: template.memoryPrompt,
      avatarId: template.avatarId,
      nodeBinding: form.getFieldValue('nodeBinding') ?? LOCAL_NODE_VALUE,
      isEnabled: true,
    };
    form.setFieldsValue(values);
    syncGrantState(selectedCapabilityIds, template.selectedSkillPackageIds ?? []);
    await loadAgentModelOptions(values);
  };

  const openCreate = async () => {
    setEditItem(null);
    setDrawerLoading(true);
    form.resetFields();
    setGrantTargetKeys([]);
    setSkillTargetKeys([]);
    const template = globalTemplates.find((item) => item.templateId === 'general-assistant')
      ?? globalTemplates[0];
    try {
      if (template) {
        await applyTemplateSnapshot(template);
      } else {
        form.setFieldsValue({
          isEnabled: true,
          role: 'Service',
          nodeBinding: LOCAL_NODE_VALUE,
          memorySearchMode: 'deep',
          maxRounds: 200,
          maxElapsedSeconds: 2400,
          maxToolCallsTotal: 100,
          selectedCapabilityIds: defaultCapIds,
          skillPackageIds: [],
        });
      }
    } finally {
      setDrawerLoading(false);
    }
    setDrawerDataVersion((version) => version + 1);
    setDrawerOpen(true);
  };

  const openEdit = async (item: WorkspaceAgentDto) => {
    setEditItem(item);
    setDrawerLoading(true);
    form.resetFields();
    try {
      const detail = await getWorkspaceAgent(workspaceId, item.agentId);
      const values = {
        ...detail,
        nodeBinding: detail.nodeBinding ?? LOCAL_NODE_VALUE,
        cliAllowDelegationReadOnly: detail.cliAllowDelegationReadOnly ?? undefined,
        cliAllowDelegationNativeTools: detail.cliAllowDelegationNativeTools ?? undefined,
        cliTaskExecutionMode: detail.cliTaskExecutionMode ?? undefined,
      };
      form.setFieldsValue(values);
      syncGrantState(detail.selectedCapabilityIds ?? [], detail.skillPackageIds ?? []);
      await loadAgentModelOptions(values);
      setDrawerDataVersion((version) => version + 1);
      setDrawerOpen(true);
    } catch {
      setEditItem(null);
      message.error('智能体完整配置加载失败，请稍后重试');
    } finally {
      setDrawerLoading(false);
    }
  };

  const handleSourceTemplateChange = async (sourceTemplateId?: string) => {
    const templateId = normalizeTemplateId(sourceTemplateId);
    const template = globalTemplates.find((item) => item.templateId === templateId);
    if (template) {
      await applyTemplateSnapshot(template);
    }
    // 模板快照已覆盖表单内容，工作台需要以新快照作为未保存基线
    setDrawerDataVersion((version) => version + 1);
  };

  const handleProviderChange = async (providerId: string) => {
    form.setFieldValue('preferredModelId', undefined);
    await loadModels(providerId, setModels, setLoadingModels);
  };

  const handleMemoryProviderChange = async (providerId: string) => {
    form.setFieldValue('memoryLlmModelId', undefined);
    await loadModels(providerId, setMemoryModels, setLoadingMemoryModels);
  };

  const handleEmbeddingProviderChange = async (providerId: string) => {
    form.setFieldValue('embeddingModelId', undefined);
    await loadModels(providerId, setEmbeddingModels, setLoadingEmbeddingModels, true);
  };

  /**
   * 保存整个 Agent 表单。
   *
   * 编辑工作台负责关闭时机（无修改直接返回 / 有修改时确认），所以这里只返回结果，
   * 成功时刷新列表但不关闭工作台：保存后用户仍留在当前文档继续编辑。
   */
  const handleSave = async (values: WorkspaceAgentFormValues): Promise<boolean> => {
    try {
      const request = {
        ...values,
        selectedCapabilityIds: Array.from(new Set([...defaultCapIds, ...grantTargetKeys])),
        skillPackageIds: [...skillTargetKeys],
      };
      if (editItem) {
        const initialNodeBinding = editItem.nodeBinding ?? LOCAL_NODE_VALUE;
        const nextNodeBinding = values.nodeBinding ?? initialNodeBinding;
        if (nextNodeBinding !== initialNodeBinding) {
          await rebindAgentNode(workspaceId, editItem.agentId, nextNodeBinding);
        }
        await updateWorkspaceAgent(
          workspaceId,
          editItem.agentId,
          request as UpdateWorkspaceAgentRequest,
        );
        setEditItem({ ...editItem, nodeBinding: nextNodeBinding });
        message.success('智能体已更新');
      } else {
        await createWorkspaceAgent(workspaceId, request as CreateWorkspaceAgentRequest);
        message.success('智能体已创建');
      }
      listDistributedNodes(workspaceId).then((res) => setNodes(res.nodes)).catch(() => {});
      tableRef.current?.reload();
      return true;
    } catch (err: unknown) {
      if (err && typeof err === 'object' && 'errorFields' in err) return false;
      message.error(errorContent(extractNodeApiError(err, '保存失败')));
      return false;
    }
  };

  const handleDelete = async (agentId: string) => {
    await deleteWorkspaceAgent(workspaceId, agentId);
    message.success('智能体已删除');
    tableRef.current?.reload();
  };

  const columns: ProColumns<WorkspaceAgentDto>[] = [
    { title: '名称', dataIndex: 'name', width: 140 },
    {
      title: '来源模板',
      dataIndex: 'sourceTemplateId',
      ellipsis: true,
      render: (_, r) => r.sourceTemplateId
        ? <Tag color="geekblue">{r.sourceTemplateId}</Tag>
        : <Text type="secondary">—</Text>,
    },
    {
      title: '首选模型',
      width: 140,
      ellipsis: true,
      render: (_, r) => r.preferredModelId
        ? <Text code style={{ fontSize: 12 }}>{r.preferredModelId}</Text>
        : <Text type="secondary">默认</Text>,
    },
    {
      title: '工作节点',
      dataIndex: 'nodeBinding',
      width: 140,
      ellipsis: true,
      render: (_, r) => {
        if (!r.nodeBinding || r.nodeBinding === LOCAL_NODE_VALUE) {
          return <Tag>本机节点</Tag>;
        }
        return (
          <Tooltip title={r.nodeBinding}>
            <Tag color="blue">{nodeNameMap.get(r.nodeBinding) ?? r.nodeBinding.slice(0, 8)}</Tag>
          </Tooltip>
        );
      },
    },
    {
      title: '状态',
      width: 90,
      render: (_, r) => r.isFrozen
        ? <Badge status="error" text="冻结" />
        : r.isEnabled
          ? <Badge status="processing" text="运行中" />
          : <Badge status="default" text="停用" />,
    },
    {
      title: '操作',
      fixed: 'right',
      width: 116,
      render: (_, r) => (
        <Space size={4}>
          <Tooltip title={canWrite ? '编辑智能体' : '当前账号对该工作空间仅有只读权限'}>
            <Button aria-label="编辑智能体" size="small" icon={<EditOutlined />} disabled={!canWrite} onClick={() => openEdit(r)} />
          </Tooltip>
          <Popconfirm
            title="确认删除该智能体？"
            onConfirm={() => handleDelete(r.agentId)}
            okButtonProps={{ danger: true }}
            disabled={!canWrite}
          >
            <Tooltip title={canWrite ? '删除智能体' : '当前账号对该工作空间仅有只读权限'}>
              <Button aria-label="删除智能体" size="small" danger icon={<DeleteOutlined />} disabled={!canWrite} />
            </Tooltip>
          </Popconfirm>
        </Space>
      ),
    },
  ];

  return (
    <>
      <ProTable<WorkspaceAgentDto>
        actionRef={tableRef}
        rowKey="agentId"
        scroll={{ x: 640 }}
        columns={columns}
        request={async () => {
          const data = await listWorkspaceAgents(workspaceId);
          return { data, success: true };
        }}
        search={false}
        locale={{
          emptyText: (
            <Empty
              image={Empty.PRESENTED_IMAGE_SIMPLE}
              description={canWrite ? '暂无智能体，点击上方按钮新增' : '暂无智能体'}
            />
          ),
        }}
        toolBarRender={() => [
          <Button
            key="nodes"
            icon={<ClusterOutlined />}
            onClick={() => history.push(`/execution-nodes?workspaceId=${encodeURIComponent(workspaceId)}`)}
          >
            管理工作节点
          </Button>,
          <Tooltip key="add" title={canWrite ? undefined : '当前账号对该工作空间仅有只读权限'}>
            <Button type="primary" icon={<PlusOutlined />} disabled={!canWrite} onClick={openCreate}>
              新增智能体
            </Button>
          </Tooltip>,
        ]}
      />
      <WorkspaceAgentSettingsDrawer
        open={drawerOpen}
        editMode={!!editItem}
        form={form}
        workspaceId={workspaceId}
        currentAgentId={editItem?.agentId}
        canAdmin={canAdmin}
        workspaceName={workspaceName}
        loading={drawerLoading}
        dataVersion={drawerDataVersion}
        onClose={() => {
          setDrawerOpen(false);
          tableRef.current?.reload();
        }}
        onSave={handleSave}
        onSourceTemplateChange={handleSourceTemplateChange}
        templates={globalTemplates}
        selectedTemplate={selectedTemplate}
        avatars={avatars}
        providers={providers}
        models={models}
        memoryModels={memoryModels}
        embeddingModels={embeddingModels}
        loadingModels={loadingModels}
        loadingMemoryModels={loadingMemoryModels}
        loadingEmbeddingModels={loadingEmbeddingModels}
        onProviderChange={handleProviderChange}
        onMemoryProviderChange={handleMemoryProviderChange}
        onEmbeddingProviderChange={handleEmbeddingProviderChange}
        capabilities={capabilities}
        skillPackages={skillPackages}
        defaultCapIds={defaultCapIds}
        grantCapabilities={grantCapabilities}
        grantTargetKeys={grantTargetKeys}
        skillTargetKeys={skillTargetKeys}
        onGrantChange={(keys) => {
          setGrantTargetKeys(keys);
          form.setFieldValue(
            'selectedCapabilityIds',
            Array.from(new Set([...defaultCapIds, ...keys])),
          );
        }}
        onSkillChange={(keys) => {
          setSkillTargetKeys(keys);
          form.setFieldValue('skillPackageIds', keys);
        }}
      />
    </>
  );
};

// ─── 知识库管理 Tab ───────────────────────────────────────────────────────────

const KB_TYPES = [
  { label: '向量存储 (VectorStore)', value: 'VectorStore' },
  { label: '知识图谱 (Graph)', value: 'Graph' },
  { label: '文件索引 (FileIndex)', value: 'FileIndex' },
];

const KB_TYPE_COLORS: Record<string, string> = {
  VectorStore: 'blue', Graph: 'purple', FileIndex: 'cyan',
};

const KnowledgeBasesTab: React.FC<{ workspaceId: string }> = ({ workspaceId }) => {
  const isLimited = true;
  const { message } = App.useApp();
  const tableRef = useRef<ActionType>(undefined);
  const [drawerOpen, setDrawerOpen] = useState(false);
  const [editItem, setEditItem] = useState<KnowledgeBaseDto | null>(null);
  const [form] = Form.useForm<UpsertKnowledgeBaseRequest>();

  const openCreate = () => {
    setEditItem(null);
    form.resetFields();
    form.setFieldsValue({ kbType: 'VectorStore', isEnabled: true });
    setDrawerOpen(true);
  };

  const openEdit = (item: KnowledgeBaseDto) => {
    setEditItem(item);
    form.setFieldsValue(item);
    setDrawerOpen(true);
  };

  const handleSave = async () => {
    try {
      const values = await form.validateFields();
      if (editItem) {
        await updateKnowledgeBase(workspaceId, editItem.kbId, values);
        message.success('知识库已更新');
      } else {
        await createKnowledgeBase(workspaceId, values);
        message.success('知识库已创建');
      }
      setDrawerOpen(false);
      tableRef.current?.reload();
    } catch (err: unknown) {
      if (err && typeof err === 'object' && 'errorFields' in err) return;
      message.error('保存失败');
    }
  };

  const handleDelete = async (kbId: string) => {
    await deleteKnowledgeBase(workspaceId, kbId);
    message.success('知识库已删除');
    tableRef.current?.reload();
  };

  const columns: ProColumns<KnowledgeBaseDto>[] = [
    { title: '名称', dataIndex: 'name', width: 160 },
    {
      title: '类型',
      dataIndex: 'kbType',
      width: 120,
      render: (_, r) => <Tag color={KB_TYPE_COLORS[r.kbType] ?? 'default'}>{r.kbType}</Tag>,
    },
    { title: '文档数', dataIndex: 'documentCount', width: 90 },
    { title: '描述', dataIndex: 'description', ellipsis: true },
    {
      title: '启用',
      width: 80,
      render: (_, r) => r.isEnabled
        ? <Badge status="processing" text="启用" />
        : <Badge status="default" text="停用" />,
    },
  ];

  if (!isLimited) {
    columns.push({
      title: '操作',
      width: 100,
      render: (_, r) => (
        <Space size={4}>
          <Button size="small" icon={<EditOutlined />} onClick={() => openEdit(r)} />
          <Popconfirm title="确认删除知识库？" onConfirm={() => handleDelete(r.kbId)} okButtonProps={{ danger: true }}>
            <Button size="small" danger icon={<DeleteOutlined />} />
          </Popconfirm>
        </Space>
      ),
    });
  }

  return (
    <>
      <Alert
        showIcon
        type="info"
        message="知识库功能将在后续版本开放"
        description="V1 阶段暂不支持在工作区内创建和编辑知识库。"
        style={{ marginBottom: 12 }}
      />
      <ProTable<KnowledgeBaseDto>
        actionRef={tableRef}
        rowKey="kbId"
        columns={columns}
        request={async () => {
          const data = await listKnowledgeBases(workspaceId);
          return { data, success: true };
        }}
        search={false}
        locale={{
          emptyText: (
            <Empty
              image={Empty.PRESENTED_IMAGE_SIMPLE}
              description="暂无知识库，功能将在后续版本开放"
            />
          ),
        }}
        toolBarRender={isLimited ? false : () => [
          <Button key="add" type="primary" icon={<PlusOutlined />} onClick={openCreate}>新建知识库</Button>,
        ]}
      />
      {!isLimited && (
        <Drawer
          title={editItem ? '编辑知识库' : '新建知识库'}
          open={drawerOpen}
          width={480}
          onClose={() => setDrawerOpen(false)}
          extra={<Button type="primary" onClick={handleSave}>保存</Button>}
        >
          <ProForm form={form} submitter={false} layout="vertical">
            <ProFormText name="name" label="名称" rules={[{ required: true }]} />
            <ProFormSelect name="kbType" label="知识库类型" options={KB_TYPES} rules={[{ required: true }]} />
            <ProFormTextArea name="description" label="描述" rows={2} />
            <ProFormSwitch name="isEnabled" label="启用" />
          </ProForm>
        </Drawer>
      )}
    </>
  );
};

// ─── SKILL 库管理 Tab ──────────────────────────────────────────────────────────

const SKILL_TYPES = [
  { label: 'MCP Server', value: 'MCP' },
  { label: '内置工具 (BuiltIn)', value: 'BuiltIn' },
  { label: '自定义脚本 (CustomScript)', value: 'CustomScript' },
  { label: 'HTTP 工具 (HttpTool)', value: 'HttpTool' },
];

const SKILL_TYPE_COLORS: Record<string, string> = {
  MCP: 'magenta', BuiltIn: 'green', CustomScript: 'orange', HttpTool: 'blue',
};

const SkillsTab: React.FC<{ workspaceId: string; canWrite?: boolean }> = ({
  workspaceId,
  canWrite = true,
}) => {
  const { message } = App.useApp();
  const tableRef = useRef<ActionType>(undefined);
  const [drawerOpen, setDrawerOpen] = useState(false);
  const [editItem, setEditItem] = useState<WorkspaceSkillDto | null>(null);
  const [skillType, setSkillType] = useState<string>('BuiltIn');
  const [form] = Form.useForm<UpsertWorkspaceSkillRequest>();

  const openCreate = () => {
    setEditItem(null);
    form.resetFields();
    form.setFieldsValue({ skillType: 'BuiltIn', isEnabled: true });
    setSkillType('BuiltIn');
    setDrawerOpen(true);
  };

  const openEdit = (item: WorkspaceSkillDto) => {
    setEditItem(item);
    form.setFieldsValue(item);
    setSkillType(item.skillType);
    setDrawerOpen(true);
  };

  const handleSave = async () => {
    try {
      const values = await form.validateFields();
      if (editItem) {
        await updateWorkspaceSkill(workspaceId, editItem.skillId, values);
        message.success('Skill 已更新');
      } else {
        await createWorkspaceSkill(workspaceId, values);
        message.success('Skill 已创建');
      }
      setDrawerOpen(false);
      tableRef.current?.reload();
    } catch (err: unknown) {
      if (err && typeof err === 'object' && 'errorFields' in err) return;
      message.error('保存失败');
    }
  };

  const handleDelete = async (skillId: string) => {
    await deleteWorkspaceSkill(workspaceId, skillId);
    message.success('Skill 已删除');
    tableRef.current?.reload();
  };

  const columns: ProColumns<WorkspaceSkillDto>[] = [
    { title: '名称', dataIndex: 'name', width: 140 },
    {
      title: '类型',
      dataIndex: 'skillType',
      width: 120,
      render: (_, r) => <Tag color={SKILL_TYPE_COLORS[r.skillType] ?? 'default'}>{r.skillType}</Tag>,
    },
    { title: '描述', dataIndex: 'description', ellipsis: true },
    {
      title: '启用',
      width: 80,
      render: (_, r) => r.isEnabled
        ? <Badge status="processing" text="启用" />
        : <Badge status="default" text="停用" />,
    },
    {
      title: '操作',
      fixed: 'right',
      width: 116,
      render: (_, r) => (
        <Space size={4}>
          <Tooltip title={canWrite ? '编辑 Skill' : '当前账号对该工作空间仅有只读权限'}>
            <Button size="small" icon={<EditOutlined />} disabled={!canWrite} onClick={() => openEdit(r)} />
          </Tooltip>
          <Popconfirm
            title="确认删除 Skill？"
            onConfirm={() => handleDelete(r.skillId)}
            okButtonProps={{ danger: true }}
            disabled={!canWrite}
          >
            <Tooltip title={canWrite ? '删除 Skill' : '当前账号对该工作空间仅有只读权限'}>
              <Button size="small" danger icon={<DeleteOutlined />} disabled={!canWrite} />
            </Tooltip>
          </Popconfirm>
        </Space>
      ),
    },
  ];

  return (
    <>
      <ProTable<WorkspaceSkillDto>
        actionRef={tableRef}
        rowKey="skillId"
        scroll={{ x: 560 }}
        columns={columns}
        request={async () => {
          const data = await listWorkspaceSkills(workspaceId);
          return { data, success: true };
        }}
        search={false}
        locale={{
          emptyText: (
            <Empty
              image={Empty.PRESENTED_IMAGE_SIMPLE}
              description={canWrite ? '暂无 Skill，点击上方按钮注册' : '暂无 Skill'}
            />
          ),
        }}
        toolBarRender={() => [
          <Tooltip key="add" title={canWrite ? undefined : '当前账号对该工作空间仅有只读权限'}>
            <Button type="primary" icon={<PlusOutlined />} disabled={!canWrite} onClick={openCreate}>
              注册 Skill
            </Button>
          </Tooltip>,
        ]}
      />
      <Drawer
        title={editItem ? '编辑 Skill' : '注册 Skill'}
        open={drawerOpen}
        width={500}
        onClose={() => setDrawerOpen(false)}
        extra={<Button type="primary" onClick={handleSave}>保存</Button>}
      >
        <ProForm form={form} submitter={false} layout="vertical">
          <ProFormText name="name" label="名称" rules={[{ required: true }]} />
          <ProFormSelect
            name="skillType"
            label="技能类型"
            options={SKILL_TYPES}
            rules={[{ required: true }]}
            fieldProps={{ onChange: (v: string) => { setSkillType(v); form.setFieldValue('configJson', undefined); } }}
          />
          <ProFormTextArea name="description" label="描述" rows={2} />
          <ProFormTextArea
            name="configJson"
            label={skillType === 'MCP' ? 'MCP Server 配置 JSON' : skillType === 'HttpTool' ? 'HTTP 工具配置 JSON' : '配置 JSON（可选）'}
            rows={5}
            placeholder={
              skillType === 'MCP'
                ? '填写服务地址、连接方式和网络权限'
                : skillType === 'HttpTool'
                  ? '填写请求地址和请求方式'
                  : '可选的配置参数 JSON'
            }
          />
          <ProFormSwitch name="isEnabled" label="启用" />
        </ProForm>
      </Drawer>
    </>
  );
};

// ─── 渠道服务商 Tab ──────────────────────────────────────────────────────────

const CHANNEL_CAPABILITY_LABELS: Record<string, string> = {
  text: '文本',
  image: '图片',
  streaming: '流式回复',
  slash_commands: '系统指令',
};

const ChannelProvidersTab: React.FC<{ canWrite: boolean }> = ({ canWrite }) => {
  const { message } = App.useApp();
  const tableRef = useRef<ActionType>(undefined);
  const [drawerOpen, setDrawerOpen] = useState(false);
  const [editItem, setEditItem] = useState<ChannelProviderDto | null>(null);
  const [form] = Form.useForm<UpdateChannelProviderRequest>();

  const openEdit = (item: ChannelProviderDto) => {
    setEditItem(item);
    form.setFieldsValue({
      name: item.name,
      description: item.description,
      isEnabled: item.isEnabled,
    });
    setDrawerOpen(true);
  };

  const handleSave = async () => {
    if (!editItem) return;
    try {
      const values = await form.validateFields();
      await updateChannelProvider(editItem.providerId, values);
      message.success('渠道服务商已更新');
      setDrawerOpen(false);
      tableRef.current?.reload();
    } catch (err: unknown) {
      if (err && typeof err === 'object' && 'errorFields' in err) return;
      message.error('保存失败');
    }
  };

  const columns: ProColumns<ChannelProviderDto>[] = [
    {
      title: '服务商',
      render: (_, item) => (
        <Space direction="vertical" size={0}>
          <Text strong>{item.name}</Text>
          <Text code style={{ fontSize: 11 }}>{item.providerId}</Text>
        </Space>
      ),
    },
    {
      title: '渠道类型',
      dataIndex: 'channelType',
      width: 120,
      render: (_, item) => <Tag color="blue">{item.channelType}</Tag>,
    },
    {
      title: '接入能力',
      render: (_, item) => (
        <Space size={[4, 6]} wrap>
          {item.capabilities.map((capability) => (
            <Tag key={capability}>{CHANNEL_CAPABILITY_LABELS[capability] ?? capability}</Tag>
          ))}
        </Space>
      ),
    },
    { title: '说明', dataIndex: 'description', ellipsis: true },
    {
      title: '状态',
      width: 90,
      render: (_, item) => item.isEnabled
        ? <Badge status="success" text="可用" />
        : <Badge status="default" text="停用" />,
    },
    {
      title: '操作',
      fixed: 'right',
      width: 80,
      render: (_, item) => (
        <Button aria-label="编辑渠道服务商" size="small" icon={<EditOutlined />} disabled={!canWrite} onClick={() => openEdit(item)} />
      ),
    },
  ];

  return (
    <>
      <Alert
        showIcon
        type="info"
        message="渠道服务商定义 Pudding 已安装的接入实现"
        description="机器人账号、凭据和智能体绑定请在“渠道管理”中维护。新增服务商需要先安装对应 Connector 实现。"
        style={{ marginBottom: 16 }}
      />
      <ProTable<ChannelProviderDto>
        actionRef={tableRef}
        rowKey="providerId"
        scroll={{ x: 560 }}
        columns={columns}
        request={async () => ({ data: await listChannelProviders(), success: true })}
        search={false}
        pagination={false}
        options={{ density: false, setting: false }}
      />
      <Drawer
        title="编辑渠道服务商"
        open={drawerOpen}
        width={480}
        onClose={() => setDrawerOpen(false)}
        extra={<Button type="primary" onClick={handleSave}>保存</Button>}
      >
        <ProForm form={form} submitter={false} layout="vertical">
          <ProFormText name="name" label="显示名称" rules={[{ required: true }]} />
          <ProFormTextArea name="description" label="说明" rows={3} />
          <ProFormSwitch name="isEnabled" label="启用服务商" />
        </ProForm>
      </Drawer>
    </>
  );
};

// ─── 渠道管理 Tab ────────────────────────────────────────────────────────────

const ChannelsTab: React.FC<{ workspaceId: string; canWrite?: boolean }> = ({
  workspaceId,
  canWrite = true,
}) => {
  const { message } = App.useApp();
  const tableRef = useRef<ActionType>(undefined);
  const [drawerOpen, setDrawerOpen] = useState(false);
  const [editItem, setEditItem] = useState<WorkspaceChannelDto | null>(null);
  const [workspaceAgents, setWorkspaceAgents] = useState<WorkspaceAgentDto[]>([]);
  const [providers, setProviders] = useState<ChannelProviderDto[]>([]);
  const [form] = Form.useForm<UpsertWorkspaceChannelRequest>();
  const selectedProvider = Form.useWatch('providerId', form);
  const isSlack = providers.find((provider) => provider.providerId === selectedProvider)?.channelType === 'slack';

  useEffect(() => {
    listWorkspaceAgents(workspaceId).then(setWorkspaceAgents).catch(() => {});
    listChannelProviders()
      .then((items) => setProviders(items.filter((item) => item.isEnabled)))
      .catch(() => setProviders([]));
  }, [workspaceId]);

  const openCreate = () => {
    setEditItem(null);
    form.resetFields();
    form.setFieldsValue({
      providerId: providers[0]?.providerId ?? 'feishu',
      streamingRepliesEnabled: true,
      ttsRepliesEnabled: false,
      ttsVoice: 'Cherry',
      privilegedUserOpenIds: [],
      slack: { teamId: '', appId: '', credentialFile: '', allowedUserIds: [], allowedBotUserIds: [], allowedChannelIds: [] },
      isEnabled: true,
    });
    setDrawerOpen(true);
  };

  const openEdit = (item: WorkspaceChannelDto) => {
    setEditItem(item);
    form.resetFields();
    form.setFieldsValue({
      name: item.name,
      description: item.description,
      providerId: item.providerId,
      boundAgentId: item.boundAgentId,
      appId: item.appId,
      appSecret: undefined,
      slack: item.slack,
      streamingRepliesEnabled: item.streamingRepliesEnabled,
      ttsRepliesEnabled: item.ttsRepliesEnabled,
      ttsVoice: item.ttsVoice || 'Cherry',
      privilegedUserOpenIds: item.privilegedUserOpenIds,
      isEnabled: item.isEnabled,
    });
    setDrawerOpen(true);
  };

  const handleSave = async () => {
    try {
      const values = await form.validateFields();
      if (editItem) {
        await updateWorkspaceChannel(workspaceId, editItem.channelId, values);
        message.success('渠道已更新');
      } else {
        await createWorkspaceChannel(workspaceId, values);
        message.success('渠道已创建');
      }
      setDrawerOpen(false);
      tableRef.current?.reload();
      message.info('渠道连接器会在下次重启 Pudding 时按新配置重新装配');
    } catch (err: unknown) {
      if (err && typeof err === 'object' && 'errorFields' in err) return;
      message.error('保存失败');
    }
  };

  const handleDelete = async (channelId: string) => {
    await deleteWorkspaceChannel(workspaceId, channelId);
    message.success('渠道已删除');
    tableRef.current?.reload();
  };

  const columns: ProColumns<WorkspaceChannelDto>[] = [
    { title: '名称', dataIndex: 'name', width: 140 },
    {
      title: '服务商',
      width: 130,
      render: (_, r) => <Tag color="blue">{r.providerName}</Tag>,
    },
    {
      title: '绑定智能体',
      width: 160,
      ellipsis: true,
      render: (_, r) => {
        const agent = workspaceAgents.find((item) => item.agentId === r.boundAgentId);
        return r.boundAgentId
          ? <Text>{agent?.name ?? r.boundAgentId}</Text>
          : <Text type="secondary">未绑定</Text>;
      },
    },
    {
      title: '连接配置',
      render: (_, r) => (
        <Space direction="vertical" size={0}>
          <Text>{r.slack ? `${r.slack.teamId} · ${r.slack.appId}` : r.appId || '未配置 App ID'}</Text>
          {r.slack ? <Text type="secondary" style={{ fontSize: 12 }}>凭据文件路径已配置 · 保存配置后重启生效</Text> : (
            <Text type={r.hasAppSecret ? 'success' : 'danger'} style={{ fontSize: 12 }}>
              {r.hasAppSecret ? 'Secret 已配置' : 'Secret 未配置'}
              {r.streamingRepliesEnabled ? ' · 流式回复' : ' · 普通回复'}
              {r.ttsRepliesEnabled ? ` · 语音回复（${r.ttsVoice}）` : ''}
            </Text>
          )}
        </Space>
      ),
    },
    {
      title: '启用',
      width: 80,
      render: (_, r) => r.isEnabled
        ? <Badge status="processing" text="启用" />
        : <Badge status="default" text="停用" />,
    },
    {
      title: '操作',
      fixed: 'right',
      width: 116,
      render: (_, r) => (
        <Space size={4}>
          <Tooltip title={canWrite ? '编辑渠道' : '当前账号对该工作空间仅有只读权限'}>
            <Button size="small" icon={<EditOutlined />} disabled={!canWrite} onClick={() => openEdit(r)} />
          </Tooltip>
          <Popconfirm
            title="确认删除渠道？"
            onConfirm={() => handleDelete(r.channelId)}
            okButtonProps={{ danger: true }}
            disabled={!canWrite}
          >
            <Tooltip title={canWrite ? '删除渠道' : '当前账号对该工作空间仅有只读权限'}>
              <Button size="small" danger icon={<DeleteOutlined />} disabled={!canWrite} />
            </Tooltip>
          </Popconfirm>
        </Space>
      ),
    },
  ];

  return (
    <>
      <ProTable<WorkspaceChannelDto>
        actionRef={tableRef}
        rowKey="channelId"
        scroll={{ x: 800 }}
        columns={columns}
        request={async () => {
          const data = await listWorkspaceChannels(workspaceId);
          return { data, success: true };
        }}
        search={false}
        locale={{
          emptyText: (
            <Empty
              image={Empty.PRESENTED_IMAGE_SIMPLE}
              description={canWrite ? '暂无渠道，点击上方按钮添加' : '暂无渠道'}
            />
          ),
        }}
        toolBarRender={() => [
          <Tooltip key="add" title={canWrite ? undefined : '当前账号对该工作空间仅有只读权限'}>
            <Button type="primary" icon={<PlusOutlined />} disabled={!canWrite} onClick={openCreate}>
              新增渠道
            </Button>
          </Tooltip>,
          ...(canWrite
            ? [<ChannelTrustSettings key="trust" workspace={workspaceId} agents={workspaceAgents} />]
            : []),
        ]}
      />
      <Drawer
        title={editItem ? '编辑渠道' : '新增渠道'}
        open={drawerOpen}
        width={500}
        onClose={() => setDrawerOpen(false)}
        extra={<Button type="primary" onClick={handleSave}>保存</Button>}
      >
        <ProForm form={form} submitter={false} layout="vertical">
          <ProFormText name="name" label="渠道名称" rules={[{ required: true }]} />
          <ProFormSelect
            name="providerId"
            label="渠道服务商"
            options={providers.map((provider) => ({
              label: provider.name,
              value: provider.providerId,
            }))}
            rules={[{ required: true }]}
            disabled={Boolean(editItem)}
          />
          <ProFormTextArea name="description" label="描述" rows={2} />
          <ProFormSelect
            name="boundAgentId"
            label="绑定智能体"
            options={workspaceAgents.filter((a) => !a.isFrozen && a.isEnabled).map((a) => ({
              label: a.name, value: a.agentId,
            }))}
            placeholder="选择这个渠道接收消息时运行的智能体"
            fieldProps={{ allowClear: true }}
          />
          {isSlack ? <>
            <Alert showIcon type="info" message="Slack Socket Mode"
              description="接收私聊及频道 @提及，频道回复保留在线程内。线程后续消息也需 @机器人。用户白名单为空时不接收任何消息；频道白名单为空时仅允许私聊。"
              style={{ marginBottom: 16 }} />
            <ProFormText name={['slack', 'teamId']} label="Slack Team ID" placeholder="T…（不是工作区名称）" rules={[{ required: true }, { pattern: /^T[A-Z0-9]+$/, message: '请输入 T 开头的 Slack Team ID' }]} />
            <ProFormText name={['slack', 'appId']} label="Slack App ID" placeholder="A…" rules={[{ required: true }, { pattern: /^A[A-Z0-9]+$/, message: '请输入 A 开头的 Slack App ID' }]} />
            <ProFormText name={['slack', 'credentialFile']} label="凭据文件绝对路径" placeholder="D:\Keys\puddingagent-slack.json" rules={[{ required: true }]}
              extra="文件放在 Git 仓库外，仅包含 appToken（xapp-）和 botToken（xoxb-）。本表单不接收或回显 token。" />
            <ProFormSelect name={['slack', 'allowedUserIds']} label="允许交互的 Slack 用户 ID" placeholder="输入 U… 后回车"
              fieldProps={{ mode: 'tags', tokenSeparators: [',', ' ', '\n'], options: [] }}
              extra="仅添加信任的用户；他们可以使用所绑定智能体的能力。Slack 用户没有 /yolo 等特权指令权限。" />
            <ProFormSelect name={['slack', 'allowedBotUserIds']} label="允许 @触发的机器人用户 ID" placeholder="输入机器人的 U… ID 后回车"
              fieldProps={{ mode: 'tags', tokenSeparators: [',', ' ', '\n'] }}
              extra="只在允许的频道接收明确 @；每线程在人类再次发言前最多触发一次，每频道每分钟最多三次。" />
            <ProFormSelect name={['slack', 'allowedChannelIds']} label="允许 @提及的 Slack 频道 ID" placeholder="输入 C… 后回车"
              fieldProps={{ mode: 'tags', tokenSeparators: [',', ' ', '\n'], options: [] }} />
          </> : <>
          <Alert
            showIcon
            type="info"
            message="飞书企业自建应用"
            description="使用 WebSocket 长连接，不需要公网回调地址。App Secret 只写入服务端渠道配置文件，不会通过 API 回显。"
            style={{ marginBottom: 16 }}
          />
          <ProFormText
            name="appId"
            label="App ID"
            placeholder="填写应用编号"
            rules={[{ required: true, message: '请输入飞书 App ID' }]}
          />
          <ProFormText.Password
            name="appSecret"
            label="App Secret"
            placeholder={editItem ? '留空则保留当前 Secret' : '请输入飞书 App Secret'}
            rules={editItem ? [] : [{ required: true, message: '请输入飞书 App Secret' }]}
            fieldProps={{ autoComplete: 'new-password' }}
          />
          <ProFormSelect
            name="privilegedUserOpenIds"
            label="特权用户 Open ID"
            placeholder="输入成员标识后按回车，可添加多人"
            fieldProps={{
              mode: 'tags',
              tokenSeparators: [',', ' ', '\n'],
              options: [],
            }}
            extra="允许 /yolo 等高权限指令，也作为智能体主动发送的收件人名单；仅一人时默认发送给此人，多人时需指定 Open ID。无需先给机器人发消息，不限制普通聊天。"
          />
          <ProFormSwitch name="streamingRepliesEnabled" label="CardKit 流式回复" />
          <ProFormSwitch
            name="ttsRepliesEnabled"
            label="智能体语音回复"
            extra="允许智能体发送语音消息，同时保留原文，方便核对。"
          />
          <ProFormText
            name="ttsVoice"
            label="TTS 音色"
            placeholder="Cherry"
            extra="音色必须由当前默认 TTS 模型支持。"
          />
          </>}
          <ProFormSwitch name="isEnabled" label="启用" />
        </ProForm>
      </Drawer>
    </>
  );
};

// ─── 工作区详情页 ────────────────────────────────────────────────────────────────

const WorkspaceDetailPage: React.FC<{ listedWorkspace: WorkspaceWithPermDto }> = ({
  listedWorkspace,
}) => {
  const { workspaceId } = listedWorkspace;
  const location = useLocation();
  const { message } = App.useApp();
  const { token } = theme.useToken();
  const mobile = useViewportMode() === 'mobile';
  const overviewColumns = mobile ? 1 : 2;
  const { initialState } = useModel('@@initialState');
  const currentUser = initialState?.currentUser;
  const isGlobalAdmin = currentUser?.access === 'admin';

  const [workspace, setWorkspace] = useState<WorkspaceWithPermDto | null>(null);
  const [loading, setLoading] = useState(true);

  // Members tab
  const [members, setMembers] = useState<WorkspaceMemberDto[]>([]);
  const [membersLoading, setMembersLoading] = useState(false);

  const [memberOpen, setMemberOpen] = useState(false);
  const [editingMember, setEditingMember] = useState<WorkspaceMemberDto | null>(null);
  const [memberSaving, setMemberSaving] = useState(false);
  const [loadingCandidates, setLoadingCandidates] = useState(false);
  const [allUsers, setAllUsers] = useState<Pick<AppUserDto, 'userId' | 'username' | 'displayName'>[]>([]);
  const [usersLoadFailed, setUsersLoadFailed] = useState(false);
  const [memberForm] = Form.useForm<Pick<AddWorkspaceMemberRequest, 'userId' | 'role'>>();

  // Edit settings modal
  const [editOpen, setEditOpen] = useState(false);
  const [editLoading, setEditLoading] = useState(false);
  const [editForm] = Form.useForm<UpdateWorkspaceRequest>();
  const [quickSettingsOpen, setQuickSettingsOpen] = useState(false);

  const tabFromQuery = new URLSearchParams(location.search).get('tab');
  const defaultTabKey = [
    'overview',
    'workspace-agents',
    'workflows',
    'knowledge-bases',
    'skills',
    'channel-providers',
    'channels',
    'members',
  ].includes(tabFromQuery ?? '')
    ? (tabFromQuery as string)
    : 'overview';

  const loadMembers = async () => {
    setMembersLoading(true);
    try {
      const data = await listWorkspaceMembers(workspaceId);
      setMembers(data);
      setWorkspace(current => current && { ...current, memberCount: data.length });
    } catch (err: unknown) {
      if (isWorkspaceAccessDeniedError(err)) return;
      message.error(errorContent(err, '暂时无法读取成员列表，请刷新页面重试'));
    } finally {
      setMembersLoading(false);
    }
  };

  const loadWorkspace = async () => {
    setLoading(true);
    try {
      const ws = await getWorkspace(workspaceId);
      setWorkspace(ws);
      void loadMembers();
    } catch (err: unknown) {
      if (isWorkspaceAccessDeniedError(err)) return;
      message.error('加载工作区失败');
    } finally {
      setLoading(false);
    }
  };

  useEffect(() => {
    if (workspaceId) {
      void loadWorkspace();
    }
  // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [workspaceId]);

  const openAddMember = async () => {
    if (!canManage) return;
    setLoadingCandidates(true);
    setUsersLoadFailed(false);
    try {
      const users = await listWorkspaceMemberCandidates(workspaceId);
      setAllUsers(Array.isArray(users) ? users : []);
    } catch {
      setAllUsers([]);
      setUsersLoadFailed(true);
    } finally {
      setLoadingCandidates(false);
    }
    setEditingMember(null);
    setMemberOpen(true);
  };

  const handleSaveMember = async () => {
    if (!canManage || memberSaving) return;
    try {
      const { userId, role } = await memberForm.validateFields();
      setMemberSaving(true);
      if (editingMember) {
        await updateWorkspaceMemberRole(workspaceId, editingMember.id, role);
      } else {
        await addWorkspaceMember(workspaceId, { userId: userId.trim(), role, accessLevel: roleAccessLevel(role) });
      }
      message.success(editingMember ? '成员角色已更新' : '成员已添加');
      setMemberOpen(false);
      if (editingMember && editingMember.userId === currentUser?.userid) void loadWorkspace();
      else void loadMembers();
    } catch (err: unknown) {
      if (err && typeof err === 'object' && 'errorFields' in err) return;
      message.error(errorContent(err, '未能保存成员角色，请确认成员信息后重试'));
    } finally {
      setMemberSaving(false);
    }
  };

  const handleRemoveMember = async (member: WorkspaceMemberDto) => {
    if (!canManage) return;
    try {
      await removeWorkspaceMember(workspaceId, member.id);
      message.success('成员已移除');
      if (member.userId === currentUser?.userid) void loadWorkspace();
      else void loadMembers();
    } catch (err) {
      message.error(errorContent(err, '未能移除成员，请刷新成员列表后重试'));
    }
  };

  const openEdit = () => {
    if (!workspace) return;
    editForm.setFieldsValue({
      name: workspace.name,
      description: workspace.description,
      userProfile: workspace.userProfile,
      isEnabled: workspace.isEnabled,
      teamAccessPolicy: workspace.teamAccessPolicy,
      companySharingEnabled: workspace.companySharingEnabled === true,
      companyAccessPolicy: workspace.companyAccessPolicy === 'None' ? 'ReadOnly' : workspace.companyAccessPolicy,
      projectBasePath: workspace.projectBasePath ?? undefined,
      createDirectoryIfMissing: false,
    });
    setEditOpen(true);
  };

  const handleEdit = async () => {
    if (!workspace) return;
    try {
      const values = await editForm.validateFields();
      setEditLoading(true);
      const request: UpdateWorkspaceRequest = {
        name: values.name,
        description: values.description,
        userProfile: values.userProfile,
        isEnabled: values.isEnabled,
        teamAccessPolicy: values.teamAccessPolicy ?? workspace.teamAccessPolicy,
        ...(isGlobalAdmin ? { companySharingEnabled: values.companySharingEnabled === true } : {}),
        companyAccessPolicy: isGlobalAdmin && values.companySharingEnabled
          ? values.companyAccessPolicy
          : workspace.companyAccessPolicy,
        // 服务端 PUT 为整体覆盖：项目基路径必须回填（用户显式清空才发送 null）
        ...buildEditProjectBasePathPayload(values, workspace.projectBasePath),
      };
      await updateWorkspace(workspaceId, request);
      message.success('工作区已更新');
      setEditOpen(false);
      loadWorkspace();
    } catch (err: unknown) {
      if (err && typeof err === 'object' && 'errorFields' in err) return;
      message.error(errorContent(err, extractApiErrorMessage(err, '更新失败')));
    } finally {
      setEditLoading(false);
    }
  };

  const accessLevel = workspace?.currentUserAccessLevel ?? listedWorkspace.currentUserAccessLevel;
  const currentUserRole = workspace?.currentUserRole ?? listedWorkspace.currentUserRole;
  const role = workspaceRoleFor({
    currentUserRole,
    currentUserAccessLevel: accessLevel ?? (isGlobalAdmin ? 'Admin' : undefined),
  });
  const canManage = role === 'manager';
  const canWrite = canDevelop(role);
  const isReadOnly = !canWrite;
  const accessLevelLabel = currentUserRole ? roleLabel(role) : getWorkspaceAccessLevelLabel(accessLevel);
  const accessLevelColor = getWorkspaceAccessLevelColor(accessLevel);

  const memberColumns = [
    {
      title: '用户 ID',
      dataIndex: 'userId',
      width: 160,
    },
    {
      title: '用户名',
      dataIndex: 'username',
    },
    {
      title: '显示名称',
      dataIndex: 'displayName',
      render: (v: string | undefined) => v ?? <Text type="secondary">—</Text>,
    },
    {
      title: '工作区角色',
      key: 'role',
      width: 116,
      render: (_: unknown, member: WorkspaceMemberDto) => (
        <Tag>{roleLabel(resolveWorkspaceRole(member))}</Tag>
      ),
    },
    {
      title: '操作',
      key: 'action',
      fixed: 'right' as const,
      width: canManage ? 150 : 80,
      render: (_: unknown, record: WorkspaceMemberDto) => (
        <Space size={0}>
          {canManage && (
            <Button type="link" size="small" onClick={() => {
              setEditingMember(record);
              setMemberOpen(true);
            }}>
              调整角色
            </Button>
          )}
          <Popconfirm
            title="确认移除该成员？"
            onConfirm={() => handleRemoveMember(record)}
            okText="移除"
            cancelText="取消"
            disabled={!canManage}
          >
            <Tooltip title={canManage ? undefined : '仅工作区主管可移除成员'}>
              <Button type="link" size="small" danger disabled={!canManage}>
                移除
              </Button>
            </Tooltip>
          </Popconfirm>
        </Space>
      ),
    },
  ];

  if (loading) {
    return (
      <PageContainer>
        <Spin size="large" style={{ display: 'block', margin: '80px auto' }} />
      </PageContainer>
    );
  }

  if (!workspace) {
    return (
      <PageContainer>
        <div style={{ textAlign: 'center', padding: 80 }}>
          <Text type="secondary">工作区不存在或已被删除</Text>
          <br />
          <Button style={{ marginTop: 16 }} onClick={() => history.push(buildWorkspacePath())}>
            返回列表
          </Button>
        </div>
      </PageContainer>
    );
  }

  const statusBadge = workspace.isFrozen
    ? <Badge status="error" text="已冻结" />
    : workspace.isEnabled
      ? <Badge status="success" text="正常" />
      : <Badge status="default" text="已停用" />;

  return (
    <PageContainer
      className="pa-workspace-detail"
      header={{
        title: (
          <Space wrap>
            <Button
              type="text"
              aria-label="返回工作区列表"
              icon={<ArrowLeftOutlined />}
              onClick={() => history.push(buildWorkspacePath())}
            />
            {workspace.name}
            {workspace.workspaceId === 'default' && <Tag color="blue">内置</Tag>}
            {accessLevelLabel && <Tag color={accessLevelColor}>我的权限 · {accessLevelLabel}</Tag>}
          </Space>
        ),
        subTitle: `工作区 ID：${workspace.workspaceId}`,
        extra: [
          <Tooltip key="mcp-share" title={canWrite ? undefined : '当前账号对该工作空间仅有只读权限'}>
            <Button
              icon={<ApiOutlined />}
              disabled={!canWrite}
              onClick={() => setQuickSettingsOpen(true)}
            >
              MCP 共享
            </Button>
          </Tooltip>,
          <Button
            key="tasks"
            icon={<ProjectOutlined />}
            onClick={() => history.push(buildTasksPath(workspace.workspaceId), { taskEntry: 'board' })}
          >
            任务看板
          </Button>,
          <Tooltip key="edit" title={canManage ? undefined : '需要工作空间管理权限'}>
            <Button
              icon={<SettingOutlined />}
              disabled={!canManage}
              onClick={openEdit}
            >
              编辑设置
            </Button>
          </Tooltip>,
        ],
      }}
    >
      <Space wrap size={[16, 8]} style={{ marginBottom: 12 }}>
        <CompanySharingBadge workspace={workspace} />
        <Text>团队默认权限 · {policyLabel(workspace.teamAccessPolicy)}</Text>
        {canManage && <Button size="small" onClick={openEdit}>修改权限</Button>}
      </Space>
      {isReadOnly && (
        <Alert
          type="info"
          showIcon
          style={{ marginBottom: 16 }}
          data-testid="workspace-detail-readonly-banner"
          message="当前账号对该工作空间仅有只读权限"
          description="您可以浏览工作区概览、智能体、SKILL、渠道与成员信息，写操作与管理操作已禁用。"
        />
      )}
      <Tabs
        defaultActiveKey={defaultTabKey}
        items={[
          {
            key: 'overview',
            label: '概览',
            children: (
              <>
                <Descriptions bordered column={overviewColumns} style={{ background: token.colorBgContainer, padding: mobile ? 0 : 16 }}>
                <Descriptions.Item label="工作区 ID">{workspace.workspaceId}</Descriptions.Item>
                <Descriptions.Item label="状态">{statusBadge}</Descriptions.Item>
                <Descriptions.Item label="名称">{workspace.name}</Descriptions.Item>
                <Descriptions.Item label="成员数">{workspace.memberCount}</Descriptions.Item>
                <Descriptions.Item label="描述" span={overviewColumns}>
                  {workspace.description ?? <Text type="secondary">暂无描述</Text>}
                </Descriptions.Item>
                <Descriptions.Item label="项目基路径" span={overviewColumns}>
                  {workspace.projectBasePath ? (
                    <Text code copyable={{ text: workspace.projectBasePath }}>{workspace.projectBasePath}</Text>
                  ) : (
                    <Text type="secondary">
                      未设置，使用系统默认工作区目录
                      {workspace.effectiveWorkspaceRoot ? `（${workspace.effectiveWorkspaceRoot}）` : ''}
                    </Text>
                  )}
                </Descriptions.Item>
                                <Descriptions.Item label="创建时间">
                  {new Date(workspace.createdAt).toLocaleString('zh-CN')}
                </Descriptions.Item>
              </Descriptions>
              </>
            ),
          },
          {
            key: 'workspace-agents',
            label: (
              <Space>
                <RobotOutlined />
                智能体列表
              </Space>
            ),
            children: (
              <WorkspaceAgentsTab
                workspaceId={workspace.workspaceId}
                workspaceName={workspace.name}
                canWrite={canWrite}
                canAdmin={isGlobalAdmin}
              />
            ),
          },
          {
            key: 'workflows',
            label: (
              <Space>
                <ThunderboltOutlined />
                旧版工作流（只读）
              </Space>
            ),
            children: <WorkflowsTab workspaceId={workspace.workspaceId} />,
          },
          {
            key: 'knowledge-bases',
            label: '知识库',
            children: <KnowledgeBasesTab workspaceId={workspace.workspaceId} />,
          },
          {
            key: 'skills',
            label: (
              <Space>
                <ToolOutlined />
                SKILL 库
              </Space>
            ),
            children: <SkillsTab workspaceId={workspace.workspaceId} canWrite={canWrite} />,
          },
          {
            key: 'channel-providers',
            label: (
              <Space>
                <ApiOutlined />
                渠道服务商
              </Space>
            ),
            children: <ChannelProvidersTab canWrite={canWrite} />,
          },
          {
            key: 'channels',
            label: '渠道管理',
            children: <ChannelsTab workspaceId={workspace.workspaceId} canWrite={canWrite} />,
          },
          {
            key: 'members',
            label: (
              <Space>
                <TeamOutlined />
                成员
                <Tag>{workspace.memberCount}</Tag>
              </Space>
            ),
            children: (
              <>
                <div style={{ display: 'flex', alignItems: 'center', flexWrap: 'wrap', gap: 12, marginBottom: 12 }}>
                  <Text type="secondary" style={{ flex: 1 }}>
                    在这里设置的角色优先于团队默认权限。
                  </Text>
                  <Tooltip title={canManage ? undefined : '仅工作区主管可添加成员'}>
                    <Button
                      type="primary"
                      icon={<UserAddOutlined />}
                      disabled={!canManage}
                      loading={loadingCandidates}
                      onClick={openAddMember}
                    >
                      添加成员
                    </Button>
                  </Tooltip>
                </div>
                <Table
                  rowKey="id"
                  scroll={{ x: 660 }}
                  loading={membersLoading}
                  locale={{ emptyText: (
                    <Empty description="还没有为成员单独设置角色">
                      <Button onClick={loadMembers}>刷新列表</Button>
                    </Empty>
                  ) }}
                  dataSource={members}
                  columns={memberColumns}
                  pagination={false}
                  size="small"
                  bordered
                />
              </>
            ),
          },
        ]}
      />

      <Modal
        title={editingMember ? `调整角色 · ${editingMember.username}` : '添加工作区成员'}
        open={canManage && memberOpen}
        onOk={handleSaveMember}
        onCancel={() => setMemberOpen(false)}
        confirmLoading={memberSaving}
        okText={editingMember ? '保存' : '添加'}
        cancelText="取消"
        destroyOnHidden
      >
        <Form
          form={memberForm}
          layout="vertical"
          style={{ marginTop: 16 }}
          clearOnDestroy
          initialValues={{ role: editingMember ? resolveWorkspaceRole(editingMember) : 'viewer' }}
        >
          {!editingMember && (
            <Form.Item
              name="userId"
              label="用户"
              rules={[{ required: true, whitespace: true, message: allUsers.length ? '请选择用户' : '请输入用户 ID' }]}
              extra={allUsers.length ? undefined : usersLoadFailed
                ? '暂时无法加载用户列表，可直接输入用户 ID。'
                : '没有找到可选用户，可直接输入用户 ID。'}
            >
              {allUsers.length ? (
                <Select
                  placeholder="选择用户"
                  showSearch
                  optionFilterProp="label"
                  options={allUsers.map((u) => ({
                    label: `${u.username}${u.displayName ? ` (${u.displayName})` : ''}`,
                    value: u.userId,
                  }))}
                />
              ) : (
                <Input placeholder="请输入要添加的用户 ID" />
              )}
            </Form.Item>
          )}
          <Form.Item name="role" label="工作区角色" rules={[{ required: true, message: '请选择角色' }]}>
            <Select options={workspaceRoleOptions} />
          </Form.Item>
        </Form>
      </Modal>

      {/* Edit workspace modal */}
      <Modal
        title="编辑工作区设置"
        open={editOpen}
        onOk={handleEdit}
        onCancel={() => setEditOpen(false)}
        confirmLoading={editLoading}
        okText="保存"
        cancelText="取消"
        destroyOnHidden
        width={520}
      >
        <Form form={editForm} layout="vertical" style={{ marginTop: 16 }}>
          <Form.Item
            name="name"
            label="名称"
            rules={[{ required: true, message: '请输入名称' }, { max: 128 }]}
          >
            <Input placeholder="工作区显示名称" />
          </Form.Item>
          <Form.Item name="description" label="描述">
            <Input.TextArea rows={2} maxLength={512} placeholder="可选描述" />
          </Form.Item>
          <Form.Item name="userProfile" label="用户画像">
            <Input.TextArea
              rows={6}
              maxLength={2000}
              placeholder="描述该工作区下的用户偏好、背景、习惯..."
            />
          </Form.Item>
          <Form.Item name="isEnabled" label="启用状态">
            <Select
              options={[
                { label: '启用', value: true },
                { label: '停用', value: false },
              ]}
            />
          </Form.Item>
          <WorkspacePermissionFields canShare={isGlobalAdmin} workspace={workspace} />
          {(isGlobalAdmin || !accessLevel) && (
            <WorkspacePathFormItems excludeWorkspaceId={workspaceId} />
          )}
        </Form>
      </Modal>
      {quickSettingsOpen && (
        <React.Suspense fallback={null}>
          <QuickSettingsModal
            open={quickSettingsOpen}
            onClose={() => setQuickSettingsOpen(false)}
            workspaceId={workspace.workspaceId}
            workspaceName={workspace.name}
            initialSection="mcp"
          />
        </React.Suspense>
      )}
    </PageContainer>
  );
};

export default function WorkspaceDetailPageWrapper() {
  const { id } = useParams<{ id: string }>();
  return (
    <App>
      <WorkspaceAccessGuard
        requestedWorkspaceId={id}
        onSelectWorkspace={(ws) => history.push(buildWorkspaceSettingsPath(ws.workspaceId))}
      >
        {({ workspace }) => <WorkspaceDetailPage listedWorkspace={workspace} />}
      </WorkspaceAccessGuard>
    </App>
  );
}
