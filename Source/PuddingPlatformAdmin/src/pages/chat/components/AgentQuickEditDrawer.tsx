import { CameraOutlined, ReloadOutlined } from '@ant-design/icons';
import {
  Alert,
  Button,
  ConfigProvider,
  Drawer,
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
import { useEffect, useState } from 'react';
import { useChatModelCatalog } from '@/hooks/useChatModelCatalog';
import AgentToolModeField from '@/components/AgentToolMode';
import {
  getWorkspaceAgent,
  listAgentCliModels,
  updateWorkspaceAgent,
} from '@/services/platform/api';
import type { WorkspaceAgentDto } from '@/services/platform/api';
import { getAgentName } from '../hooks/useChatState';
import AgentAvatarPicker from './AgentAvatarPicker';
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
}

interface QuickEditFields {
  name: string;
  description?: string;
  model?: string;
  isEnabled: boolean;
  toolCalling?: WorkspaceAgentDto['toolCalling'];
  maxRounds?: number;
  maxToolCallsTotal?: number;
}

function CliModelField({ workspaceId, agent }: Pick<AgentQuickEditDrawerProps, 'workspaceId' | 'agent'>) {
  const [choices, setChoices] = useState<Record<string, string>>({});
  const [loading, setLoading] = useState(true);
  const [revision, setRevision] = useState(0);
  const [search, setSearch] = useState('');
  const source = agentSource(agent.cliDriver, agent.cliInstallationId).label;
  const value = Form.useWatch('model') as string | undefined;

  useEffect(() => {
    const controller = new AbortController();
    setLoading(true);
    setChoices({});
    listAgentCliModels(workspaceId, agent.agentId, controller.signal)
      .then(items => { if (!controller.signal.aborted) setChoices(items); })
      .catch(() => { if (!controller.signal.aborted) setChoices({}); })
      .finally(() => { if (!controller.signal.aborted) setLoading(false); });
    return () => controller.abort();
  }, [workspaceId, agent.agentId, revision]);

  const models = Object.entries(choices).map(([id, name]) => ({ value: id, label: name }));
  if (value && !Object.hasOwn(choices, value)) models.unshift({ value, label: value });
  const query = search.trim();
  const options = [{ value: '', label: `跟随${source}默认模型` }, ...models].filter(
    item => [item.label, item.value].some(s => s.toLowerCase().includes(query.toLowerCase())),
  );
  if (/^[\w][\w./:+-]{0,127}$/.test(query) && !options.length) {
    options.push({ value: query, label: `使用「${query}」` });
  }
  return (
    <Form.Item label={`对话模型 · ${source}`} htmlFor="model"
      extra={<>
        <div>下一条消息生效，之前的回复保留原模型。</div>
        {!loading && !Object.keys(choices).length && (
          <div>没能读取模型列表，可以输入模型名称或
            <Button type="link" size="small" onClick={() => setRevision(n => n + 1)}>重试</Button>
          </div>
        )}
      </>}>
      <Form.Item name="model" noStyle>
        <Select showSearch loading={loading} options={options} filterOption={false}
          searchValue={search} onSearch={setSearch} onChange={() => setSearch('')}
          onOpenChange={open => { if (!open) setSearch(''); }}
          notFoundContent="请检查名称，或清空搜索查看全部模型"
          placeholder="选择或输入模型名称" />
      </Form.Item>
    </Form.Item>
  );
}

const AgentQuickEditDrawer: React.FC<AgentQuickEditDrawerProps> = ({
  workspaceId,
  agent,
  onClose,
  onUpdated,
}) => {
  const [form] = Form.useForm<QuickEditFields>();
  const selectedModel = Form.useWatch('model', form);
  const [detail, setDetail] = useState<WorkspaceAgentDto>(agent);
  const [loadingDetail, setLoadingDetail] = useState(true);
  const [saving, setSaving] = useState(false);
  const [pickerOpen, setPickerOpen] = useState(false);
  const [error, setError] = useState('');
  const [detailFailed, setDetailFailed] = useState(false);
  const [revision, setRevision] = useState(0);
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
          cliDriver: full.cliDriver ?? agent.cliDriver,
          cliInstallationId: full.cliInstallationId ?? agent.cliInstallationId,
        };
        setDetail(merged);
        const routeKey =
          merged.preferredProviderId && merged.preferredModelId
            ? `${merged.preferredProviderId}/${merged.preferredModelId}`
            : undefined;
        form.setFieldsValue({
          name: getAgentName(merged),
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
  }, [workspaceId, agent, form, revision]);

  const handleSubmit = async (values: QuickEditFields) => {
    if (saving || loadingDetail || detailFailed) return;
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

      const updated = await updateWorkspaceAgent(workspaceId, detail.agentId, {
        name: values.name.trim(),
        description: values.description?.trim() ?? '',
        isEnabled: values.isEnabled,
        toolCalling: isCli ? undefined : values.toolCalling,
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
      const toolModeChanged = !isCli && JSON.stringify(values.toolCalling) !== JSON.stringify(detail.toolCalling);
      message.success(toolModeChanged ? '工具设置已保存，请新建会话使用' :
        changed ? '对话模型已更新，下一条消息生效' : '智能体配置已保存');
      onUpdated({
        ...updated,
        cliModelId: updated.cliModelId,
        cliDriver: updated.cliDriver ?? detail.cliDriver,
        cliInstallationId:
          updated.cliInstallationId ?? detail.cliInstallationId,
      });
      onClose();
    } catch (err) {
      const msg = (err as { response?: { data?: { message?: string } } })
        ?.response?.data?.message;
      setError(msg || '保存失败，请重试');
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
          <Button type="primary" disabled={loadingDetail || detailFailed} loading={saving} onClick={() => form.submit()}>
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

          <Form.Item name="description" label="职责描述">
            <Input.TextArea
              autoSize={{ minRows: 2, maxRows: 4 }}
              placeholder="用一句话说明它负责什么"
            />
          </Form.Item>

          <ConfigProvider theme={modelTheme}>
            {!loadingDetail && !detailFailed && (isCli ? (
              <CliModelField agent={detail} workspaceId={workspaceId} />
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

          {error && <Alert type="error" showIcon message={error} />}
        </Form>
      </Spin>
    </Drawer>
  );
};

export default AgentQuickEditDrawer;
