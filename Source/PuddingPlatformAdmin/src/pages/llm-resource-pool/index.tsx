import {
  PageContainer,
  ProTable,
  ProForm,
  ProFormText,
  ProFormSelect,
  ProFormSwitch,
  ProFormTextArea,
  ProFormDigit,
} from '@ant-design/pro-components';
import type { ProColumns, ActionType } from '@ant-design/pro-components';
import {
  Alert,
  Button,
  Drawer,
  Form,
  Modal,
  Popconfirm,
  Radio,
  Space,
  Tag,
  Tabs,
  Typography,
  Badge,
  Statistic,
  Progress,
  Divider,
  Input,
  Select,
  message,
  Tooltip,
} from 'antd';
import { PlusOutlined, EditOutlined, DeleteOutlined, KeyOutlined, BarChartOutlined } from '@ant-design/icons';
import React, { useRef, useState } from 'react';
import {
  listLlmProviders,
  getLlmProvider,
  createLlmProvider,
  updateLlmProvider,
  deleteLlmProvider,
  updateLlmProviderQuota,
  resetDailyQuota,
  createLlmModel,
  updateLlmModel,
  deleteLlmModel,
  type LlmProviderDto,
  type LlmProviderDetailDto,
  type LlmProviderNetworkScope,
  type LlmModelDto,
  type UpsertLlmProviderRequest,
  type UpsertLlmModelRequest,
  type UpdateQuotaRequest,
} from '@/services/platform/api';
import {
  DEFAULT_NETWORK_SCOPE,
  NETWORK_SCOPE_OPTIONS,
  analyzeProviderBaseUrl,
  getNetworkScopeMeta,
  normalizeNetworkScope,
  validateProviderBaseUrl,
} from './networkScope';
import {
  LLM_PROVIDER_TEMPLATES,
  getProviderTemplateModelValues,
  getProviderTemplateProviderValues,
} from './providerTemplates';
import {
  formatPricePer1MTokensRmb,
  modelFormValuesToApiValues,
  modelToFormValues,
} from './pricing';
import { CliProvidersTab } from './CliProvidersTab';
import { GlobalModelPoolsTab } from './GlobalModelPoolsTab';

const { Text } = Typography;

const ProviderNetworkScopeFields: React.FC<{
  form: ReturnType<typeof Form.useForm<UpsertLlmProviderRequest>>[0];
}> = ({ form }) => {
  const watchedNetworkScope = Form.useWatch('networkScope', form);
  const watchedBaseUrl = Form.useWatch('baseUrl', form);
  const activeNetworkScope = normalizeNetworkScope(watchedNetworkScope);
  const scopeMeta = getNetworkScopeMeta(activeNetworkScope);
  const baseUrlAdvice = analyzeProviderBaseUrl(
    typeof watchedBaseUrl === 'string' ? watchedBaseUrl : undefined,
    activeNetworkScope,
  );

  const applyNetworkScope = (nextScope: LlmProviderNetworkScope) => {
    form.setFieldValue('networkScope', nextScope);
    if (form.getFieldValue('baseUrl')) {
      void form.validateFields(['baseUrl']).catch(() => undefined);
    }
  };

  const applyHttpsUrl = (nextUrl: string) => {
    form.setFieldValue('baseUrl', nextUrl);
    void form.validateFields(['baseUrl']).catch(() => undefined);
  };

  return (
    <>
      <Form.Item
        name="networkScope"
        label="服务位置"
        initialValue={DEFAULT_NETWORK_SCOPE}
        rules={[{ required: true, message: '请选择服务位置' }]}
        extra={
          <Text
            type="secondary"
            data-testid="network-scope-hint"
            style={{ fontSize: 12 }}
          >
            {scopeMeta.hint}
          </Text>
        }
      >
        <Radio.Group
          optionType="button"
          buttonStyle="solid"
          options={NETWORK_SCOPE_OPTIONS.map((item) => ({
            label: item.label,
            value: item.value,
          }))}
          onChange={() => {
            if (form.getFieldValue('baseUrl')) {
              void form.validateFields(['baseUrl']).catch(() => undefined);
            }
          }}
        />
      </Form.Item>
      <ProFormText
        name="baseUrl"
        label="API 基础地址"
        dependencies={['networkScope']}
        rules={[
          { required: true, message: '请输入 API 基础地址' },
          {
            validator: (_, value) =>
              validateProviderBaseUrl(
                typeof value === 'string' ? value : undefined,
                form.getFieldValue('networkScope'),
              ),
          },
        ]}
        placeholder={scopeMeta.placeholder}
      />
      {baseUrlAdvice.noticeText && (
        <Alert
          type={baseUrlAdvice.noticeType ?? 'info'}
          showIcon
          style={{ marginBottom: 16 }}
          message={baseUrlAdvice.noticeText}
          action={
            (baseUrlAdvice.suggestedHttpsUrl || baseUrlAdvice.suggestedScope) && (
              <Space size={4} wrap>
                {baseUrlAdvice.suggestedHttpsUrl && (
                  <Button
                    size="small"
                    type="primary"
                    onClick={() => {
                      if (baseUrlAdvice.suggestedHttpsUrl) {
                        applyHttpsUrl(baseUrlAdvice.suggestedHttpsUrl);
                      }
                    }}
                  >
                    改用 https://
                  </Button>
                )}
                {baseUrlAdvice.suggestedScope &&
                  baseUrlAdvice.suggestedScopeLabel && (
                    <Button
                      size="small"
                      type={
                        baseUrlAdvice.suggestedHttpsUrl ? 'default' : 'primary'
                      }
                      onClick={() => {
                        if (baseUrlAdvice.suggestedScope) {
                          applyNetworkScope(baseUrlAdvice.suggestedScope);
                        }
                      }}
                    >
                      {baseUrlAdvice.suggestedScopeLabel}
                    </Button>
                  )}
              </Space>
            )
          }
        />
      )}
    </>
  );
};

const PROTOCOLS = [
  { label: 'Chat Completions', value: 'openai' },
  { label: 'Responses API', value: 'responses' },
  { label: 'Anthropic Messages', value: 'anthropic' },
];

const protocolTagColor: Record<string, string> = {
  openai: 'blue',
  responses: 'purple',
  anthropic: 'orange',
};

const CAPABILITY_TAGS = [
  { label: '文本', value: 'text' },
  { label: '视觉', value: 'vision' },
  { label: '函数调用', value: 'function-calling' },
  { label: 'JSON 模式', value: 'json-mode' },
  { label: '流式输出', value: 'streaming' },
  { label: '长文本', value: 'long-context' },
  { label: '代码', value: 'code' },
  { label: '推理', value: 'reasoning' },
];

const tagColorMap: Record<string, string> = {
  text: 'blue',
  vision: 'purple',
  'function-calling': 'green',
  'json-mode': 'orange',
  streaming: 'cyan',
  'long-context': 'geekblue',
  code: 'volcano',
  reasoning: 'magenta',
};

// ── 模型子表格 ────────────────────────────────────────────────────
const ModelTable: React.FC<{ provider: LlmProviderDetailDto; onRefresh: () => void }> = ({
  provider,
  onRefresh,
}) => {
  const [editModel, setEditModel] = useState<LlmModelDto | null>(null);
  const [modelDrawer, setModelDrawer] = useState(false);
  const [modelForm] = Form.useForm<UpsertLlmModelRequest>();

  const openCreate = () => {
    setEditModel(null);
    modelForm.resetFields();
    modelForm.setFieldsValue({
      protocol: 'openai',
      sortOrder: 100,
      maxContextTokens: 8192,
      maxOutputTokens: 2048,
      cacheHitPricePer1MTokens: 0,
      isDefault: false,
      isDeprecated: false,
      isEmbedding: false,
    });
    setModelDrawer(true);
  };

  const openEdit = (m: LlmModelDto) => {
    setEditModel(m);
    modelForm.setFieldsValue(modelToFormValues(m));
    setModelDrawer(true);
  };

  const handleSave = async () => {
    const values = modelFormValuesToApiValues(await modelForm.validateFields());
    if (editModel) {
      await updateLlmModel(provider.providerId, editModel.modelId, values);
      message.success('模型已更新');
    } else {
      await createLlmModel(provider.providerId, values);
      message.success('模型已创建');
    }
    setModelDrawer(false);
    onRefresh();
  };

  const handleDelete = async (m: LlmModelDto) => {
    await deleteLlmModel(provider.providerId, m.modelId);
    message.success('模型已删除');
    onRefresh();
  };

  const columns: ProColumns<LlmModelDto>[] = [
    {
      title: '模型 ID',
      dataIndex: 'modelId',
      copyable: true,
      width: 180,
      render: (_, r) => (
        <Space size={4}>
          <Text code>{r.modelId}</Text>
          {r.isDefault && <Tag color="gold">默认</Tag>}
          {r.isDeprecated && <Tag color="default">已弃用</Tag>}
          {r.isEmbedding && <Tag color="purple">Embedding</Tag>}
        </Space>
      ),
    },
    {
      title: '协议',
      dataIndex: 'protocol',
      width: 150,
      render: (_, r) => {
        const protocol = PROTOCOLS.find((item) => item.value === r.protocol);
        return <Tag color={protocolTagColor[r.protocol] ?? 'default'}>{protocol?.label ?? r.protocol}</Tag>;
      },
    },
    { title: '名称', dataIndex: 'name', width: 160 },
    {
      title: '上下文长度',
      dataIndex: 'maxContextTokens',
      width: 120,
      render: (_, r) => `${(r.maxContextTokens / 1000).toFixed(0)}K tokens`,
    },
    {
      title: '输出长度',
      dataIndex: 'maxOutputTokens',
      width: 120,
      render: (_, r) => `${r.maxOutputTokens.toLocaleString()} tokens`,
    },
    {
      title: '输入上限',
      dataIndex: 'maxInputTokens',
      width: 120,
      render: (_, r) => r.maxInputTokens
        ? `${r.maxInputTokens.toLocaleString()} tokens`
        : '自动计算',
    },
    {
      title: '输入价格 (RMB/1M)',
      dataIndex: 'inputPricePer1MTokens',
      width: 130,
      render: (_, r) => formatPricePer1MTokensRmb(r.inputPricePer1MTokens),
    },
    {
      title: '输出价格 (RMB/1M)',
      dataIndex: 'outputPricePer1MTokens',
      width: 130,
      render: (_, r) => formatPricePer1MTokensRmb(r.outputPricePer1MTokens),
    },
    {
      title: '缓存命中价格 (RMB/1M)',
      dataIndex: 'cacheHitPricePer1MTokens',
      width: 150,
      render: (_, r) =>
        r.cacheHitPricePer1MTokens > 0
          ? formatPricePer1MTokensRmb(r.cacheHitPricePer1MTokens)
          : <Text type="secondary">同输入价格</Text>,
    },
    {
      title: '能力标签',
      dataIndex: 'capabilityTags',
      width: 220,
      render: (_, r) =>
        r.capabilityTags.map((t) => (
          <Tag key={t} color={tagColorMap[t] ?? 'default'} style={{ marginBottom: 2 }}>
            {CAPABILITY_TAGS.find((c) => c.value === t)?.label ?? t}
          </Tag>
        )),
    },
    {
      title: '操作',
      width: 120,
      render: (_, r) => (
        <Space>
          <Button size="small" icon={<EditOutlined />} onClick={() => openEdit(r)} />
          <Popconfirm title="确认删除该模型？" onConfirm={() => handleDelete(r)}>
            <Button size="small" danger icon={<DeleteOutlined />} />
          </Popconfirm>
        </Space>
      ),
    },
  ];

  return (
    <>
      <ProTable<LlmModelDto>
        dataSource={provider.models}
        rowKey="id"
        columns={columns}
        search={false}
        options={false}
        size="small"
        pagination={false}
        scroll={{ x: 'max-content' }}
        toolBarRender={() => [
          <Button key="add" type="primary" size="small" icon={<PlusOutlined />} onClick={openCreate}>
            添加模型
          </Button>,
        ]}
      />

      <Drawer
        title={editModel ? '编辑模型' : '添加模型'}
        open={modelDrawer}
        width={540}
        onClose={() => setModelDrawer(false)}
        extra={
          <Button type="primary" onClick={handleSave}>
            保存
          </Button>
        }
      >
        <ProForm form={modelForm} submitter={false} layout="vertical">
          <ProFormText name="modelId" label="模型 ID" rules={[{ required: true }]}
            disabled={!!editModel} placeholder="如 gpt-4o-mini" />
          <ProFormText name="name" label="显示名称" rules={[{ required: true }]} />
          <ProFormSelect
            name="protocol"
            label="API 协议"
            options={PROTOCOLS}
            rules={[{ required: true, message: '请选择模型使用的 API 协议' }]}
          />
          <ProFormTextArea name="description" label="描述" rows={3} />
          <ProFormDigit name="maxContextTokens" label="上下文长度 (tokens)"
            rules={[{ required: true }]} min={1024} />
          <ProFormDigit name="maxInputTokens" label="Provider 输入上限 (tokens)"
            min={1}
            tooltip="可选。仅当 Provider 的最大输入长度小于完整上下文窗口时填写。" />
          <ProFormDigit name="maxOutputTokens" label="输出长度 (tokens)"
            rules={[{ required: true }]} min={1} />
          <ProFormDigit name="inputPricePer1MTokens" label="输入价格 (RMB/1M tokens)"
            fieldProps={{ precision: 6 }} />
          <ProFormDigit name="outputPricePer1MTokens" label="输出价格 (RMB/1M tokens)"
            fieldProps={{ precision: 6 }} />
          <ProFormDigit name="cacheHitPricePer1MTokens" label="缓存命中价格 (RMB/1M tokens)"
            fieldProps={{ precision: 6 }}
            tooltip="缓存命中的 prompt tokens 计费单价（RMB/百万 tokens），0 表示与输入价格相同"
            placeholder="0" />
          <ProFormSelect
            name="capabilityTags"
            label="能力标签"
            mode="multiple"
            options={CAPABILITY_TAGS}
          />
          <Space>
            <ProFormSwitch name="isDefault" label="设为默认" />
            <ProFormSwitch name="isDeprecated" label="标记已弃用" />
            <ProFormSwitch name="isEmbedding" label="Embedding 模型" />
          </Space>
          <ProFormDigit name="sortOrder" label="排序权重" min={0} />
          <ProFormDigit name="maxConcurrentRequests" label="最大并发请求数"
            min={0} max={9999}
            tooltip="针对该模型的最大并发请求数限制，留空则使用服务商级别默认值"
            placeholder="留空使用服务商默认值" />
        </ProForm>
      </Drawer>
    </>
  );
};

// ── 主页面 ────────────────────────────────────────────────────────
const LlmResourcePoolPage: React.FC = () => {
  const tableRef = useRef<ActionType | null>(null);
  const [detailDrawer, setDetailDrawer] = useState(false);
  const [detailProvider, setDetailProvider] = useState<LlmProviderDetailDto | null>(null);
  const [providerDrawer, setProviderDrawer] = useState(false);
  const [editProvider, setEditProvider] = useState<LlmProviderDto | null>(null);
  const [providerForm] = Form.useForm<UpsertLlmProviderRequest>();
  const [quotaModal, setQuotaModal] = useState(false);
  const [quotaProviderId, setQuotaProviderId] = useState('');
  const [quotaForm] = Form.useForm<UpdateQuotaRequest>();
  const [apiKeyVisible, setApiKeyVisible] = useState(false);
  const [providerTemplateValue, setProviderTemplateValue] = useState<string>();

  const openDetail = async (provider: LlmProviderDto) => {
    const detail = await getLlmProvider(provider.providerId);
    setDetailProvider(detail);
    setDetailDrawer(true);
  };

  const openCreate = () => {
    setEditProvider(null);
    setProviderTemplateValue(undefined);
    providerForm.resetFields();
    providerForm.setFieldsValue({
      isEnabled: true,
      networkScope: DEFAULT_NETWORK_SCOPE,
    });
    setApiKeyVisible(false);
    setProviderDrawer(true);
  };

  const openEdit = (p: LlmProviderDto) => {
    setEditProvider(p);
    setProviderTemplateValue(undefined);
    providerForm.setFieldsValue({
      ...p,
      networkScope: normalizeNetworkScope(p.networkScope),
      apiKey: undefined,
    });
    setApiKeyVisible(false);
    setProviderDrawer(true);
  };

  const handleProviderTemplateChange = (value?: string) => {
    setProviderTemplateValue(value);
    const template = LLM_PROVIDER_TEMPLATES.find((item) => item.value === value);
    if (!template) return;
    const templateValues = getProviderTemplateProviderValues(template);
    providerForm.setFieldsValue({
      ...templateValues,
      networkScope: normalizeNetworkScope(templateValues.networkScope),
    });
  };

  const handleSaveProvider = async () => {
    let rawValues: UpsertLlmProviderRequest;
    try {
      rawValues = await providerForm.validateFields();
    } catch {
      return;
    }
    const values: UpsertLlmProviderRequest = {
      ...rawValues,
      networkScope: normalizeNetworkScope(rawValues.networkScope),
    };
    if (editProvider) {
      await updateLlmProvider(editProvider.providerId, values);
      message.success('服务商已更新');
    } else {
      await createLlmProvider(values);
      const template = LLM_PROVIDER_TEMPLATES.find((item) => item.value === providerTemplateValue);
      const templateModels = template ? getProviderTemplateModelValues(template) : [];
      for (const model of templateModels) {
        await createLlmModel(values.providerId, model);
      }
      message.success(
        templateModels.length > 0
          ? `服务商已创建，已添加 ${templateModels.length} 个模型`
          : '服务商已创建',
      );
    }
    setProviderDrawer(false);
    tableRef.current?.reload();
  };

  const handleDelete = async (providerId: string) => {
    await deleteLlmProvider(providerId);
    message.success('服务商已删除');
    tableRef.current?.reload();
  };

  const openQuota = (providerId: string) => {
    setQuotaProviderId(providerId);
    quotaForm.resetFields();
    setQuotaModal(true);
  };

  const handleSaveQuota = async () => {
    const values = await quotaForm.validateFields();
    await updateLlmProviderQuota(quotaProviderId, values);
    message.success('配额已更新');
    setQuotaModal(false);
  };

  const handleResetDaily = async (providerId: string) => {
    await resetDailyQuota(providerId);
    message.success('今日配额已重置');
  };

  const refreshDetail = async () => {
    if (detailProvider) {
      const updated = await getLlmProvider(detailProvider.providerId);
      setDetailProvider(updated);
    }
    tableRef.current?.reload();
  };

  const columns: ProColumns<LlmProviderDto>[] = [
    {
      title: '服务商',
      dataIndex: 'name',
      render: (_, r) => (
        <Space>
          <span style={{ fontWeight: 500 }}>{r.name}</span>
          <Text type="secondary" style={{ fontSize: 12 }}>
            {r.providerId}
          </Text>
        </Space>
      ),
    },
    {
      title: 'API 地址',
      dataIndex: 'baseUrl',
      ellipsis: true,
      render: (_, r) => <Text type="secondary">{r.baseUrl}</Text>,
    },
    {
      title: '服务位置',
      dataIndex: 'networkScope',
      width: 110,
      render: (_, r) => {
        const meta = getNetworkScopeMeta(r.networkScope);
        return <Tag color={meta.tagColor}>{meta.shortLabel}</Tag>;
      },
    },
    {
      title: 'API Key',
      width: 100,
      render: (_, r) =>
        r.hasApiKey ? <Badge status="success" text="已配置" /> : <Badge status="default" text="未配置" />,
    },
    {
      title: '状态',
      dataIndex: 'isEnabled',
      width: 80,
      render: (_, r) =>
        r.isEnabled ? <Badge status="processing" text="启用" /> : <Badge status="default" text="停用" />,
    },
    {
      title: '操作',
      width: 200,
      render: (_, r) => (
        <Space size={4}>
          <Button size="small" onClick={() => openDetail(r)}>
            模型
          </Button>
          <Tooltip title="配置配额">
            <Button size="small" icon={<BarChartOutlined />} onClick={() => openQuota(r.providerId)} />
          </Tooltip>
          <Button size="small" icon={<EditOutlined />} onClick={() => openEdit(r)} />
          <Popconfirm title="确认删除该服务商及其所有模型？" onConfirm={() => handleDelete(r.providerId)}>
            <Button size="small" danger icon={<DeleteOutlined />} />
          </Popconfirm>
        </Space>
      ),
    },
  ];

  return (
    <PageContainer
      title="LLM 资源池"
      subTitle="统一管理 API 服务商、本机 CLI 提供方与全局模型池"
    >
      <Tabs
        defaultActiveKey="api"
        items={[
          {
            key: 'api',
            label: 'API 服务商',
            children: (
              <ProTable<LlmProviderDto>
                actionRef={tableRef}
                rowKey="id"
                columns={columns}
                request={async () => {
                  const data = await listLlmProviders();
                  return { data, success: true };
                }}
                search={false}
                toolBarRender={() => [
                  <Button
                    key="add"
                    type="primary"
                    icon={<PlusOutlined />}
                    onClick={openCreate}
                  >
                    添加服务商
                  </Button>,
                ]}
              />
            ),
          },
          {
            key: 'cli',
            label: 'CLI 提供方',
            children: <CliProvidersTab />,
          },
          {
            key: 'pools',
            label: '全局模型池',
            children: <GlobalModelPoolsTab />,
          },
        ]}
      />

      {/* ── 服务商表单 Drawer ── */}
      <Drawer
        title={editProvider ? '编辑服务商' : '添加服务商'}
        open={providerDrawer}
        width={520}
        onClose={() => setProviderDrawer(false)}
        extra={
          <Button type="primary" onClick={handleSaveProvider}>
            保存
          </Button>
        }
      >
        <ProForm form={providerForm} submitter={false} layout="vertical">
          {!editProvider && (
            <Form.Item label="服务商模板">
              <Select
                allowClear
                value={providerTemplateValue}
                options={LLM_PROVIDER_TEMPLATES.map((template) => ({
                  label: template.label,
                  value: template.value,
                }))}
                placeholder="选择预设模板"
                onChange={handleProviderTemplateChange}
              />
            </Form.Item>
          )}
          <ProFormText
            name="providerId"
            label="服务商标识 (ID)"
            rules={[{ required: true }, { pattern: /^[a-z0-9-]+$/, message: '仅允许小写字母、数字、连字符' }]}
            disabled={!!editProvider}
            placeholder="如 openai、deepseek、my-provider"
          />
          <ProFormText name="name" label="名称" rules={[{ required: true }]} />
          <ProviderNetworkScopeFields form={providerForm} />
          <Form.Item label="API Key" name="apiKey">
            <Input.Password
              placeholder={editProvider ? '留空表示不修改现有 Key' : '输入 API Key'}
              visibilityToggle={{ visible: apiKeyVisible, onVisibleChange: setApiKeyVisible }}
              prefix={<KeyOutlined />}
            />
          </Form.Item>
          <ProFormTextArea name="description" label="描述" rows={3} />
          <ProFormDigit
            name="maxConcurrentRequests"
            label="最大并发请求数"
            tooltip="限制该服务商的并发 API 请求数，防止触发 429 限流。留空使用默认值 (50)"
            min={0}
            max={1000}
            placeholder="留空使用默认值 (50)"
            fieldProps={{ precision: 0 }}
          />
          <ProFormDigit
            name="tokensPerMinute"
            label="TPM（每分钟 Token 配额）"
            min={1}
            fieldProps={{ precision: 0 }}
          />
          <ProFormDigit
            name="requestsPerMinute"
            label="RPM（每分钟请求配额）"
            min={1}
            fieldProps={{ precision: 0 }}
          />
          <ProFormSwitch name="isEnabled" label="启用" />
        </ProForm>
      </Drawer>

      {/* ── 服务商详情（含模型列表）Drawer ── */}
      <Drawer
        title={detailProvider ? `${detailProvider.name} — 模型管理` : '模型管理'}
        open={detailDrawer}
        width={900}
        onClose={() => setDetailDrawer(false)}
      >
        {detailProvider && (
          <Tabs
            items={[
              {
                key: 'models',
                label: '模型列表',
                children: <ModelTable provider={detailProvider} onRefresh={refreshDetail} />,
              },
              {
                key: 'quota',
                label: '配额状态',
                children: (
                  <div style={{ padding: '16px 0' }}>
                    {detailProvider.quota ? (
                      <>
                        <Space size="large" style={{ marginBottom: 24 }}>
                          <Statistic
                            title="今日已用 tokens"
                            value={detailProvider.quota.dailyTokensUsed.toLocaleString()}
                            suffix={
                              detailProvider.quota.dailyTokenLimit
                                ? `/ ${detailProvider.quota.dailyTokenLimit.toLocaleString()}`
                                : '（无限制）'
                            }
                          />
                          <Statistic
                            title="本月已用 tokens"
                            value={detailProvider.quota.monthlyTokensUsed.toLocaleString()}
                            suffix={
                              detailProvider.quota.monthlyTokenLimit
                                ? `/ ${detailProvider.quota.monthlyTokenLimit.toLocaleString()}`
                                : '（无限制）'
                            }
                          />
                        </Space>
                        {detailProvider.quota.dailyTokenLimit && (
                          <>
                            <Text type="secondary">今日配额使用率</Text>
                            <Progress
                              percent={Math.min(
                                100,
                                Math.round(
                                  (detailProvider.quota.dailyTokensUsed /
                                    detailProvider.quota.dailyTokenLimit) *
                                    100,
                                ),
                              )}
                              status={detailProvider.quota.isSuspended ? 'exception' : 'active'}
                            />
                          </>
                        )}
                        <Divider />
                        <Space>
                          <Button onClick={() => handleResetDaily(detailProvider.providerId)}>
                            重置今日配额
                          </Button>
                          <Button type="primary" onClick={() => openQuota(detailProvider.providerId)}>
                            修改配额限制
                          </Button>
                        </Space>
                      </>
                    ) : (
                      <Text type="secondary">尚未配置配额限制（不限量）</Text>
                    )}
                  </div>
                ),
              },
            ]}
          />
        )}
      </Drawer>

      {/* ── 配额设置 Modal ── */}
      <Modal
        title="配置配额限制"
        open={quotaModal}
        onOk={handleSaveQuota}
        onCancel={() => setQuotaModal(false)}
        okText="保存"
      >
        <ProForm form={quotaForm} submitter={false} layout="vertical">
          <ProFormDigit
            name="dailyTokenLimit"
            label="每日 Token 限额"
            min={0}
            placeholder="留空表示不限制"
            fieldProps={{ precision: 0 }}
          />
          <ProFormDigit
            name="monthlyTokenLimit"
            label="每月 Token 限额"
            min={0}
            placeholder="留空表示不限制"
            fieldProps={{ precision: 0 }}
          />
        </ProForm>
      </Modal>
    </PageContainer>
  );
};

export default LlmResourcePoolPage;
