import React, { useCallback, useEffect, useMemo, useState } from 'react';
import {
  Alert,
  App,
  Badge,
  Button,
  Card,
  Drawer,
  Empty,
  Form,
  Input,
  InputNumber,
  Popconfirm,
  Radio,
  Select,
  Space,
  Switch,
  Table,
  Tag,
  Tooltip,
  Typography,
} from 'antd';
import type { ColumnsType } from 'antd/es/table';
import {
  DeleteOutlined,
  EditOutlined,
  PlusOutlined,
  ReloadOutlined,
  ScanOutlined,
  SyncOutlined,
} from '@ant-design/icons';
import {
  createCliProvider,
  deleteCliProvider,
  listCliProviders,
  modelPoolError,
  refreshCliProvider,
  scanSystemCliTools,
  updateCliProvider,
  type CliDriver,
  type CliProvider,
  type CliProviderModel,
  type SystemCliTool,
} from '@/services/modelPoolApi';
import {
  CLI_DRIVER_OPTIONS,
  CLI_MODEL_SOURCE_LABELS,
  MODEL_CONFIG_ID_PATTERN,
  REASONING_EFFORT_OPTIONS,
  THINKING_MODE_OPTIONS,
  formatCliDriver,
  formatModelParametersSummary,
  normalizeModelParameters,
  parseExtraJson,
} from '@/components/model-pools/modelPoolMeta';

const CAPABILITY_OPTIONS = [
  { label: '文本', value: 'text' },
  { label: '视觉', value: 'vision' },
  { label: '函数调用', value: 'function-calling' },
  { label: '长文本', value: 'long-context' },
  { label: '代码', value: 'code' },
  { label: '推理', value: 'reasoning' },
];

interface ProviderFormValues {
  providerId: string;
  name: string;
  driver: CliDriver;
  isEnabled: boolean;
  desktopAccount: boolean;
  maxConcurrent: number;
}

interface CliModelFormValues {
  modelId: string;
  name: string;
  enabled: boolean;
  capabilityTags: string[];
  maxConcurrent: number;
  reasoningEffort?: string;
  thinkingMode?: string;
  temperature?: number | null;
  maxOutputTokens?: number | null;
  extraJson?: string;
}

type ModelStatusFilter = 'all' | 'enabled' | 'disabled';

const formGrid: React.CSSProperties = {
  display: 'grid',
  gridTemplateColumns: 'repeat(auto-fit, minmax(200px, 1fr))',
  columnGap: 14,
};

export const CliProvidersTab: React.FC = () => {
  const { message } = App.useApp();
  const [providers, setProviders] = useState<CliProvider[]>([]);
  const [scannedTools, setScannedTools] = useState<SystemCliTool[] | null>(
    null,
  );
  const [loading, setLoading] = useState(false);
  const [scanning, setScanning] = useState(false);
  const [refreshingId, setRefreshingId] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);
  const [notice, setNotice] = useState('');

  const [providerDrawerOpen, setProviderDrawerOpen] = useState(false);
  const [editingProvider, setEditingProvider] = useState<CliProvider | null>(
    null,
  );
  const [pendingScanTool, setPendingScanTool] = useState<SystemCliTool | null>(
    null,
  );
  const [providerForm] = Form.useForm<ProviderFormValues>();

  const [modelsProvider, setModelsProvider] = useState<CliProvider | null>(
    null,
  );
  const [selectedModelIds, setSelectedModelIds] = useState<string[]>([]);
  const [batchAction, setBatchAction] = useState<'enable' | 'disable' | null>(
    null,
  );
  const [modelStatusFilter, setModelStatusFilter] =
    useState<ModelStatusFilter>('all');
  const [modelFormOpen, setModelFormOpen] = useState(false);
  const [editingModel, setEditingModel] = useState<CliProviderModel | null>(
    null,
  );
  const [modelForm] = Form.useForm<CliModelFormValues>();

  const activeModelsProviderId = modelsProvider?.providerId ?? null;

  useEffect(() => {
    setSelectedModelIds([]);
    setModelStatusFilter('all');
  }, [activeModelsProviderId]);

  useEffect(() => {
    const validIds = new Set(
      (modelsProvider?.models ?? []).map((item) => item.modelId),
    );
    setSelectedModelIds((current) => {
      const next = current.filter((id) => validIds.has(id));
      return next.length === current.length ? current : next;
    });
  }, [modelsProvider?.models]);

  const allDrawerModels = modelsProvider?.models ?? [];
  const enabledDrawerModelCount = useMemo(
    () => allDrawerModels.filter((item) => item.enabled).length,
    [allDrawerModels],
  );
  const disabledDrawerModelCount =
    allDrawerModels.length - enabledDrawerModelCount;
  const filteredDrawerModels = useMemo(() => {
    if (modelStatusFilter === 'enabled') {
      return allDrawerModels.filter((item) => item.enabled);
    }
    if (modelStatusFilter === 'disabled') {
      return allDrawerModels.filter((item) => !item.enabled);
    }
    return allDrawerModels;
  }, [allDrawerModels, modelStatusFilter]);

  const handleModelStatusFilterChange = (nextFilter: ModelStatusFilter) => {
    setModelStatusFilter(nextFilter);
    if (!modelsProvider) return;
    const visibleIds = new Set(
      (modelsProvider.models ?? [])
        .filter((item) => {
          if (nextFilter === 'enabled') return item.enabled;
          if (nextFilter === 'disabled') return !item.enabled;
          return true;
        })
        .map((item) => item.modelId),
    );
    setSelectedModelIds((current) => {
      const next = current.filter((id) => visibleIds.has(id));
      return next.length === current.length ? current : next;
    });
  };

  const loadProviders = useCallback(async () => {
    setLoading(true);
    setNotice('');
    try {
      const data = await listCliProviders();
      setProviders(data);
      setModelsProvider((current) =>
        current
          ? (data.find((p) => p.providerId === current.providerId) ?? null)
          : null,
      );
    } catch (cause) {
      setNotice(modelPoolError(cause));
    } finally {
      setLoading(false);
    }
  }, []);

  useEffect(() => {
    void loadProviders();
  }, [loadProviders]);

  const handleScan = async () => {
    setScanning(true);
    setNotice('');
    try {
      const tools = await scanSystemCliTools();
      setScannedTools(tools);
      message.success(`扫描完成，发现 ${tools.length} 项本机 CLI 工具状态`);
    } catch (cause) {
      const text = modelPoolError(cause);
      setNotice(text);
      message.error(text);
    } finally {
      setScanning(false);
    }
  };

  const openCreateProvider = (tool?: SystemCliTool) => {
    setEditingProvider(null);
    setPendingScanTool(tool ?? null);
    providerForm.resetFields();
    providerForm.setFieldsValue({
      providerId: tool ? `cli-${tool.driver}-default` : '',
      name: tool ? `${tool.name}（本机）` : '',
      driver: tool?.driver ?? 'codex',
      isEnabled: !!(tool?.supported && tool?.executable),
      desktopAccount: false,
      maxConcurrent: 2,
    });
    setProviderDrawerOpen(true);
  };

  const openEditProvider = (provider: CliProvider) => {
    setEditingProvider(provider);
    setPendingScanTool(null);
    providerForm.setFieldsValue({
      providerId: provider.providerId,
      name: provider.name,
      driver: provider.driver,
      isEnabled: provider.isEnabled,
      desktopAccount: provider.desktopAccount,
      maxConcurrent: provider.maxConcurrent,
    });
    setProviderDrawerOpen(true);
  };

  const handleSaveProvider = async () => {
    const values = await providerForm.validateFields();
    setSaving(true);
    setNotice('');
    try {
      if (editingProvider) {
        const updated = await updateCliProvider(editingProvider.providerId, {
          ...editingProvider,
          name: values.name.trim(),
          isEnabled: !!values.isEnabled,
          desktopAccount: !!values.desktopAccount,
          maxConcurrent: Math.trunc(values.maxConcurrent),
        });
        message.success(`已更新 CLI 提供方「${updated.name}」`);
      } else {
        const created = await createCliProvider({
          providerId: values.providerId.trim(),
          name: values.name.trim(),
          driver: values.driver,
          executable: pendingScanTool?.executable ?? null,
          node: pendingScanTool?.node ?? null,
          desktopAccount: !!values.desktopAccount,
          isEnabled: !!values.isEnabled,
          maxConcurrent: Math.trunc(values.maxConcurrent),
          models: [],
        });
        message.success(`已创建 CLI 提供方「${created.name}」`);
      }
      setProviderDrawerOpen(false);
      await loadProviders();
    } catch (cause) {
      const text = modelPoolError(cause);
      setNotice(text);
      message.error(text);
    } finally {
      setSaving(false);
    }
  };

  const handleToggleProviderEnabled = async (
    provider: CliProvider,
    nextEnabled: boolean,
  ) => {
    setSaving(true);
    setNotice('');
    try {
      await updateCliProvider(provider.providerId, {
        ...provider,
        isEnabled: nextEnabled,
      });
      message.success(nextEnabled ? '已启用并授权该 CLI 提供方' : '已停用该 CLI 提供方');
      await loadProviders();
    } catch (cause) {
      const text = modelPoolError(cause);
      setNotice(text);
      message.error(text);
    } finally {
      setSaving(false);
    }
  };

  const handleDeleteProvider = async (providerId: string) => {
    setSaving(true);
    setNotice('');
    try {
      await deleteCliProvider(providerId);
      message.success('已删除 CLI 提供方');
      await loadProviders();
    } catch (cause) {
      const text = modelPoolError(cause);
      setNotice(text);
      message.error(text);
    } finally {
      setSaving(false);
    }
  };

  const handleRefreshModels = async (provider: CliProvider) => {
    setRefreshingId(provider.providerId);
    setNotice('');
    try {
      const updated = await refreshCliProvider(provider.providerId);
      message.success(
        `探测完成，当前共 ${updated.models.length} 个可用模型配置`,
      );
      await loadProviders();
    } catch (cause) {
      const text = modelPoolError(cause);
      setNotice(text);
      message.error(text);
    } finally {
      setRefreshingId(null);
    }
  };

  const openAddModel = () => {
    setEditingModel(null);
    modelForm.resetFields();
    modelForm.setFieldsValue({
      modelId: '',
      name: '',
      enabled: true,
      capabilityTags: ['text', 'code', 'reasoning'],
      maxConcurrent: 1,
      extraJson: '',
    });
    setModelFormOpen(true);
  };

  const openEditModel = (model: CliProviderModel) => {
    setEditingModel(model);
    const extra = model.defaultParameters?.extra;
    modelForm.setFieldsValue({
      modelId: model.modelId,
      name: model.name,
      enabled: model.enabled,
      capabilityTags: model.capabilityTags ?? [],
      maxConcurrent: model.maxConcurrent,
      reasoningEffort: model.defaultParameters?.reasoningEffort ?? undefined,
      thinkingMode: model.defaultParameters?.thinkingMode ?? undefined,
      temperature: model.defaultParameters?.temperature ?? undefined,
      maxOutputTokens: model.defaultParameters?.maxOutputTokens ?? undefined,
      extraJson:
        extra && Object.keys(extra).length > 0
          ? JSON.stringify(extra, null, 2)
          : '',
    });
    setModelFormOpen(true);
  };

  const saveProviderModels = async (
    targetProvider: CliProvider,
    nextModels: CliProviderModel[],
    successText: string,
  ) => {
    setSaving(true);
    setNotice('');
    try {
      const updated = await updateCliProvider(targetProvider.providerId, {
        ...targetProvider,
        models: nextModels,
      });
      setModelsProvider(updated);
      message.success(successText);
      await loadProviders();
      return true;
    } catch (cause) {
      const text = modelPoolError(cause);
      setNotice(text);
      message.error(text);
      return false;
    } finally {
      setSaving(false);
    }
  };

  const handleSaveModel = async () => {
    if (!modelsProvider) return;
    const values = await modelForm.validateFields();
    const extraResult = parseExtraJson(values.extraJson);
    const extraProblem = extraResult.problem;
    if (extraProblem) {
      message.error(extraProblem);
      return;
    }

    const defaultParameters = normalizeModelParameters({
      reasoningEffort: values.reasoningEffort,
      thinkingMode: values.thinkingMode,
      temperature: values.temperature,
      maxOutputTokens: values.maxOutputTokens,
      extra: extraResult.value,
    });

    const trimmedId = values.modelId.trim();
    const nextItem: CliProviderModel = {
      modelId: trimmedId,
      name: values.name.trim(),
      enabled: values.enabled !== false,
      source: editingModel ? editingModel.source : 'manual',
      capabilityTags: (values.capabilityTags ?? [])
        .map((tag) => tag.trim())
        .filter(Boolean),
      maxConcurrent: Math.trunc(values.maxConcurrent),
      ...(defaultParameters ? { defaultParameters } : {}),
      priceWindows: editingModel?.priceWindows ?? [],
    };

    const existingModels = modelsProvider.models ?? [];
    if (
      !editingModel &&
      existingModels.some(
        (m) => m.modelId.toLowerCase() === trimmedId.toLowerCase(),
      )
    ) {
      message.error(`模型标识 ${trimmedId} 已存在，请更换标识。`);
      return;
    }

    const nextModels = editingModel
      ? existingModels.map((m) =>
          m.modelId === editingModel.modelId ? nextItem : m,
        )
      : [...existingModels, nextItem];

    const ok = await saveProviderModels(
      modelsProvider,
      nextModels,
      editingModel ? '已更新模型配置' : '已补录自定义模型',
    );
    if (ok) setModelFormOpen(false);
  };

  const handleToggleModelEnabled = async (
    model: CliProviderModel,
    enabled: boolean,
  ) => {
    if (!modelsProvider) return;
    const nextModels = modelsProvider.models.map((item) =>
      item.modelId === model.modelId ? { ...item, enabled } : item,
    );
    await saveProviderModels(
      modelsProvider,
      nextModels,
      enabled ? '已启用模型' : '已停用模型',
    );
  };

  const handleBatchToggleModels = async (enabled: boolean) => {
    if (!modelsProvider || selectedModelIds.length === 0) return;
    const selectedSet = new Set(selectedModelIds);
    const selectedCount = (modelsProvider.models ?? []).filter((item) =>
      selectedSet.has(item.modelId),
    ).length;
    if (selectedCount === 0) return;

    const nextModels = (modelsProvider.models ?? []).map((item) =>
      selectedSet.has(item.modelId) ? { ...item, enabled } : item,
    );
    setBatchAction(enabled ? 'enable' : 'disable');
    try {
      const ok = await saveProviderModels(
        modelsProvider,
        nextModels,
        enabled
          ? `已启用 ${selectedCount} 个模型`
          : `已禁用 ${selectedCount} 个模型`,
      );
      if (ok) {
        setSelectedModelIds([]);
      }
    } finally {
      setBatchAction(null);
    }
  };

  const handleDeleteModel = async (model: CliProviderModel) => {
    if (!modelsProvider) return;
    const nextModels = modelsProvider.models.filter(
      (item) => item.modelId !== model.modelId,
    );
    await saveProviderModels(modelsProvider, nextModels, '已移除模型');
  };

  const providerColumns: ColumnsType<CliProvider> = [
    {
      title: 'CLI 提供方',
      dataIndex: 'name',
      render: (_, record) => (
        <Space direction="vertical" size={2}>
          <Space size={6}>
            <strong>{record.name}</strong>
            <Typography.Text code>{record.providerId}</Typography.Text>
          </Space>
          {record.executable && (
            <Typography.Text type="secondary" style={{ fontSize: 12 }}>
              可执行文件：{record.executable}
            </Typography.Text>
          )}
        </Space>
      ),
    },
    {
      title: '工具类型',
      dataIndex: 'driver',
      width: 150,
      render: (_, record) => (
        <Tag color="geekblue">{formatCliDriver(record.driver)}</Tag>
      ),
    },
    {
      title: '授权状态',
      dataIndex: 'isEnabled',
      width: 130,
      render: (_, record) => (
        <Space>
          <Switch
            size="small"
            checked={record.isEnabled}
            disabled={saving}
            aria-label={`启停 ${record.name}`}
            onChange={(checked) => handleToggleProviderEnabled(record, checked)}
          />
          <Badge
            status={record.isEnabled ? 'processing' : 'default'}
            text={record.isEnabled ? '已授权' : '已停用'}
          />
        </Space>
      ),
    },
    {
      title: '并发上限',
      dataIndex: 'maxConcurrent',
      width: 100,
      render: (value: number) => `${value} 并发`,
    },
    {
      title: '模型数',
      width: 150,
      render: (_, record) => {
        const total = record.models?.length ?? 0;
        const active = (record.models ?? []).filter((m) => m.enabled).length;
        return (
          <Space direction="vertical" size={0}>
            <span>
              启用 {active} / 共 {total}
            </span>
            {record.lastDiscoveredAtUtc && (
              <Typography.Text type="secondary" style={{ fontSize: 11 }}>
                最近探测：{record.lastDiscoveredAtUtc.slice(0, 19).replace('T', ' ')}
              </Typography.Text>
            )}
          </Space>
        );
      },
    },
    {
      title: '操作',
      width: 280,
      render: (_, record) => (
        <Space size={4} wrap>
          <Tooltip
            title={
              record.isEnabled
                ? '重新探测该 CLI 当前可用模型'
                : '请先启用授权后再探测模型'
            }
          >
            <Button
              size="small"
              icon={<SyncOutlined spin={refreshingId === record.providerId} />}
              disabled={!record.isEnabled || refreshingId !== null}
              onClick={() => handleRefreshModels(record)}
            >
              刷新探测
            </Button>
          </Tooltip>
          <Button size="small" onClick={() => setModelsProvider(record)}>
            模型 ({record.models?.length ?? 0})
          </Button>
          <Button
            size="small"
            icon={<EditOutlined />}
            aria-label={`编辑 ${record.name}`}
            onClick={() => openEditProvider(record)}
          />
          <Popconfirm
            title={`确认删除 CLI 提供方「${record.name}」？`}
            okText="删除"
            cancelText="取消"
            onConfirm={() => handleDeleteProvider(record.providerId)}
          >
            <Button
              size="small"
              danger
              icon={<DeleteOutlined />}
              aria-label={`删除 ${record.name}`}
            />
          </Popconfirm>
        </Space>
      ),
    },
  ];

  const modelColumns: ColumnsType<CliProviderModel> = [
    {
      title: '模型',
      dataIndex: 'modelId',
      render: (_, record) => (
        <Space direction="vertical" size={2}>
          <Space size={4}>
            <Typography.Text code>{record.modelId}</Typography.Text>
            <span>{record.name}</span>
          </Space>
          {record.defaultParameters && (
            <Typography.Text type="secondary" style={{ fontSize: 12 }}>
              默认参数：{formatModelParametersSummary(record.defaultParameters)}
            </Typography.Text>
          )}
        </Space>
      ),
    },
    {
      title: '来源',
      dataIndex: 'source',
      width: 100,
      render: (_, record) => (
        <Tag color={record.source === 'manual' ? 'purple' : 'cyan'}>
          {CLI_MODEL_SOURCE_LABELS[record.source]}
        </Tag>
      ),
    },
    {
      title: '并发上限',
      dataIndex: 'maxConcurrent',
      width: 90,
      render: (value: number) => `${value}`,
    },
    {
      title: '能力标签',
      dataIndex: 'capabilityTags',
      width: 180,
      render: (tags: string[]) =>
        tags?.length ? (
          <Space size={[4, 4]} wrap>
            {tags.map((tag) => (
              <Tag key={tag}>{tag}</Tag>
            ))}
          </Space>
        ) : (
          <Typography.Text type="secondary">—</Typography.Text>
        ),
    },
    {
      title: '启用',
      dataIndex: 'enabled',
      width: 80,
      render: (_, record) => (
        <Switch
          size="small"
          checked={record.enabled}
          disabled={saving}
          aria-label={`启停模型 ${record.modelId}`}
          onChange={(checked) => handleToggleModelEnabled(record, checked)}
        />
      ),
    },
    {
      title: '操作',
      width: 110,
      render: (_, record) => (
        <Space size={4}>
          <Button
            size="small"
            icon={<EditOutlined />}
            disabled={saving}
            aria-label={`编辑模型 ${record.modelId}`}
            onClick={() => openEditModel(record)}
          />
          <Popconfirm
            title={`确认移除模型「${record.modelId}」？`}
            okText="移除"
            cancelText="取消"
            disabled={saving}
            onConfirm={() => handleDeleteModel(record)}
          >
            <Button
              size="small"
              danger
              disabled={saving}
              icon={<DeleteOutlined />}
              aria-label={`移除模型 ${record.modelId}`}
            />
          </Popconfirm>
        </Space>
      ),
    },
  ];

  return (
    <Space direction="vertical" style={{ width: '100%' }} size="middle">
      <Space wrap>
        <Button
          type="primary"
          icon={<ScanOutlined />}
          loading={scanning}
          onClick={handleScan}
        >
          扫描本机 CLI
        </Button>
        <Button icon={<PlusOutlined />} onClick={() => openCreateProvider()}>
          新增 CLI 提供方
        </Button>
        <Button
          icon={<ReloadOutlined />}
          loading={loading}
          onClick={() => void loadProviders()}
        >
          刷新列表
        </Button>
      </Space>

      {notice && (
        <Alert
          showIcon
          type="warning"
          message={notice}
          closable
          onClose={() => setNotice('')}
        />
      )}

      {scannedTools && (
        <Card
          size="small"
          title="本机 CLI 扫描结果（仅扫描不自动授权）"
          extra={
            <Button size="small" onClick={() => setScannedTools(null)}>
              收起
            </Button>
          }
        >
          {scannedTools.length === 0 ? (
            <Empty description="未检测到本机 CLI 工具" />
          ) : (
            <Space direction="vertical" style={{ width: '100%' }} size="small">
              {scannedTools.map((tool) => {
                const canAuthorize = tool.supported && !!tool.executable;
                return (
                  <Card key={tool.driver} size="small">
                    <Space
                      style={{ width: '100%', justifyContent: 'space-between' }}
                      wrap
                    >
                      <Space wrap>
                        <strong>{tool.name}</strong>
                        <Tag color="blue">{formatCliDriver(tool.driver)}</Tag>
                        {!tool.supported ? (
                          <Tag color="default">仅展示，暂不支持自动接入</Tag>
                        ) : tool.executable ? (
                          <Tag color="green">已检测到可执行文件</Tag>
                        ) : (
                          <Tag color="orange">未检测到安装路径</Tag>
                        )}
                      </Space>
                      <Button
                        size="small"
                        type="primary"
                        disabled={!canAuthorize}
                        onClick={() => openCreateProvider(tool)}
                      >
                        授权登记
                      </Button>
                    </Space>
                    {tool.executable && (
                      <Typography.Text
                        type="secondary"
                        style={{ display: 'block', marginTop: 6, fontSize: 12 }}
                      >
                        安装路径：{tool.executable}
                      </Typography.Text>
                    )}
                  </Card>
                );
              })}
            </Space>
          )}
        </Card>
      )}

      <Table<CliProvider>
        rowKey="providerId"
        loading={loading}
        columns={providerColumns}
        dataSource={providers}
        pagination={false}
        locale={{ emptyText: '尚未登记本机 CLI 提供方，请先点击“扫描本机 CLI”' }}
      />

      <Drawer
        open={providerDrawerOpen}
        width={520}
        title={editingProvider ? '编辑 CLI 提供方' : '新增 CLI 提供方'}
        onClose={() => setProviderDrawerOpen(false)}
        extra={
          <Button
            type="primary"
            loading={saving}
            onClick={handleSaveProvider}
          >
            保存
          </Button>
        }
      >
        <Form<ProviderFormValues> form={providerForm} layout="vertical">
          <Form.Item
            name="providerId"
            label="提供方标识"
            rules={[
              { required: true, whitespace: true, message: '请填写提供方标识' },
              {
                pattern: MODEL_CONFIG_ID_PATTERN,
                message: '仅允许字母、数字、点、短横线或下划线',
              },
            ]}
          >
            <Input
              disabled={!!editingProvider}
              maxLength={128}
              placeholder="如 cli-codex-default"
            />
          </Form.Item>
          <Form.Item
            name="name"
            label="显示名称"
            rules={[
              { required: true, whitespace: true, message: '请填写显示名称' },
            ]}
          >
            <Input maxLength={100} placeholder="如 Codex 本机 CLI" />
          </Form.Item>
          <Form.Item
            name="driver"
            label="CLI 工具类型"
            rules={[{ required: true, message: '请选择工具类型' }]}
          >
            <Select disabled={!!editingProvider} options={CLI_DRIVER_OPTIONS} />
          </Form.Item>
          <Form.Item
            name="maxConcurrent"
            label="提供方最大并发进程数"
            rules={[
              {
                type: 'integer',
                min: 1,
                required: true,
                message: '请输入不小于 1 的整数',
              },
            ]}
          >
            <InputNumber min={1} precision={0} style={{ width: '100%' }} />
          </Form.Item>
          <Form.Item
            name="desktopAccount"
            label="使用桌面端登录账号"
            valuePropName="checked"
          >
            <Switch />
          </Form.Item>
          <Form.Item
            name="isEnabled"
            label="授权启用"
            valuePropName="checked"
            extra="启用后服务端将自动绑定扫描到的本机可执行路径，并允许刷新探测模型"
          >
            <Switch />
          </Form.Item>
        </Form>
      </Drawer>

      <Drawer
        open={!!modelsProvider}
        width={880}
        title={
          modelsProvider
            ? `${modelsProvider.name} — 模型清单管理`
            : '模型清单管理'
        }
        onClose={() => setModelsProvider(null)}
        extra={
          modelsProvider && (
            <Space>
              <Button
                icon={
                  <SyncOutlined
                    spin={refreshingId === modelsProvider.providerId}
                  />
                }
                disabled={!modelsProvider.isEnabled || refreshingId !== null}
                onClick={() => handleRefreshModels(modelsProvider)}
              >
                刷新探测模型
              </Button>
              <Button
                type="primary"
                icon={<PlusOutlined />}
                onClick={openAddModel}
              >
                手工补录模型
              </Button>
            </Space>
          )
        }
      >
        {modelsProvider && (
          <Space direction="vertical" style={{ width: '100%' }} size="middle">
            {notice && (
              <Alert
                showIcon
                type="warning"
                message={notice}
                closable
                onClose={() => setNotice('')}
              />
            )}
            <div
              style={{
                display: 'flex',
                alignItems: 'center',
                justifyContent: 'space-between',
                flexWrap: 'wrap',
                gap: 8,
              }}
            >
              <Space size="small" wrap>
                <Typography.Text type="secondary">
                  {modelStatusFilter === 'all'
                    ? `已选 ${selectedModelIds.length} 项 / 共 ${allDrawerModels.length} 项`
                    : `已选 ${selectedModelIds.length} 项 / 当前 ${filteredDrawerModels.length} 项（共 ${allDrawerModels.length} 项）`}
                </Typography.Text>
                <Button
                  size="small"
                  type="primary"
                  loading={batchAction === 'enable'}
                  disabled={selectedModelIds.length === 0 || saving}
                  onClick={() => void handleBatchToggleModels(true)}
                >
                  批量启用
                </Button>
                <Button
                  size="small"
                  loading={batchAction === 'disable'}
                  disabled={selectedModelIds.length === 0 || saving}
                  onClick={() => void handleBatchToggleModels(false)}
                >
                  批量禁用
                </Button>
                {selectedModelIds.length > 0 && (
                  <Button
                    size="small"
                    type="link"
                    disabled={saving}
                    onClick={() => setSelectedModelIds([])}
                  >
                    清空选择
                  </Button>
                )}
              </Space>
              <Radio.Group
                size="small"
                optionType="button"
                value={modelStatusFilter}
                disabled={saving}
                onChange={(event) =>
                  handleModelStatusFilterChange(
                    event.target.value as ModelStatusFilter,
                  )
                }
              >
                <Radio.Button value="all">
                  全部 ({allDrawerModels.length})
                </Radio.Button>
                <Radio.Button value="enabled">
                  仅看已启用 ({enabledDrawerModelCount})
                </Radio.Button>
                <Radio.Button value="disabled">
                  仅看未启用 ({disabledDrawerModelCount})
                </Radio.Button>
              </Radio.Group>
            </div>
            <Table<CliProviderModel>
              rowKey="modelId"
              size="small"
              columns={modelColumns}
              dataSource={filteredDrawerModels}
              pagination={false}
              rowSelection={{
                selectedRowKeys: selectedModelIds,
                onChange: (keys) =>
                  setSelectedModelIds(keys.map((key) => String(key))),
                getCheckboxProps: (record) => ({
                  disabled: saving,
                  'aria-label': `选择模型 ${record.modelId}`,
                }),
              }}
              locale={{
                emptyText:
                  allDrawerModels.length > 0 && modelStatusFilter !== 'all' ? (
                    <Space direction="vertical" size={4}>
                      <span>当前筛选条件下暂无模型</span>
                      <Button
                        type="link"
                        size="small"
                        onClick={() => handleModelStatusFilterChange('all')}
                      >
                        查看全部模型
                      </Button>
                    </Space>
                  ) : (
                    '暂无模型，请点击“刷新探测模型”或“手工补录模型”'
                  ),
              }}
            />
          </Space>
        )}
      </Drawer>

      <Drawer
        open={modelFormOpen}
        width={560}
        title={editingModel ? '编辑 CLI 模型配置' : '手工补录 CLI 模型'}
        onClose={() => setModelFormOpen(false)}
        extra={
          <Button type="primary" loading={saving} onClick={handleSaveModel}>
            保存模型
          </Button>
        }
      >
        <Form<CliModelFormValues> form={modelForm} layout="vertical">
          <div style={formGrid}>
            <Form.Item
              name="modelId"
              label="模型标识"
              rules={[
                { required: true, whitespace: true, message: '请填写模型标识' },
              ]}
            >
              <Input
                disabled={!!editingModel}
                placeholder="如 gpt-6.3-astra"
              />
            </Form.Item>
            <Form.Item
              name="name"
              label="显示名称"
              rules={[
                { required: true, whitespace: true, message: '请填写显示名称' },
              ]}
            >
              <Input placeholder="如 GPT-6.3 Astra" />
            </Form.Item>
            <Form.Item
              name="maxConcurrent"
              label="模型最大并发"
              rules={[
                {
                  type: 'integer',
                  min: 1,
                  required: true,
                  message: '请填写不小于 1 的整数',
                },
              ]}
            >
              <InputNumber min={1} precision={0} style={{ width: '100%' }} />
            </Form.Item>
            <Form.Item name="enabled" label="启用模型" valuePropName="checked">
              <Switch />
            </Form.Item>
          </div>
          <Form.Item name="capabilityTags" label="能力标签">
            <Select
              mode="tags"
              options={CAPABILITY_OPTIONS}
              placeholder="选择或输入能力标签"
            />
          </Form.Item>
          <div style={formGrid}>
            <Form.Item name="reasoningEffort" label="默认推理强度">
              <Select
                allowClear
                options={REASONING_EFFORT_OPTIONS}
                placeholder="可选"
              />
            </Form.Item>
            <Form.Item name="thinkingMode" label="默认思考模式">
              <Select
                allowClear
                options={THINKING_MODE_OPTIONS}
                placeholder="可选"
              />
            </Form.Item>
            <Form.Item
              name="temperature"
              label="默认温度（0 至 2）"
              rules={[
                {
                  type: 'number',
                  min: 0,
                  max: 2,
                  message: '温度须在 0 到 2 之间',
                },
              ]}
            >
              <InputNumber
                min={0}
                max={2}
                step={0.1}
                style={{ width: '100%' }}
              />
            </Form.Item>
            <Form.Item
              name="maxOutputTokens"
              label="默认最大输出上限"
              rules={[
                {
                  type: 'integer',
                  min: 1,
                  message: '输出上限须为正整数',
                },
              ]}
            >
              <InputNumber min={1} precision={0} style={{ width: '100%' }} />
            </Form.Item>
          </div>
          <Form.Item
            name="extraJson"
            label="默认扩展参数（可选 JSON 对象）"
            extra="仅填写模型选项，请勿包含密钥或启动命令"
          >
            <Input.TextArea rows={3} placeholder="留空表示不配置扩展参数" />
          </Form.Item>
        </Form>
      </Drawer>
    </Space>
  );
};
