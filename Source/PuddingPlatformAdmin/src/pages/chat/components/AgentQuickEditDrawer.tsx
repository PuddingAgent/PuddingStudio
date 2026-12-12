import { CameraOutlined } from '@ant-design/icons';
import {
  Alert,
  Button,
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
import {
  getWorkspaceAgent,
  updateWorkspaceAgent,
} from '@/services/platform/api';
import type { WorkspaceAgentDto } from '@/services/platform/api';
import { getAgentName } from '../hooks/useChatState';
import AgentAvatarPicker from './AgentAvatarPicker';
import { ProfileAvatar } from './ProfileAvatar';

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
  maxRounds?: number;
  maxToolCallsTotal?: number;
}

const AgentQuickEditDrawer: React.FC<AgentQuickEditDrawerProps> = ({
  workspaceId,
  agent,
  onClose,
  onUpdated,
}) => {
  const [form] = Form.useForm<QuickEditFields>();
  const [detail, setDetail] = useState<WorkspaceAgentDto>(agent);
  const [loadingDetail, setLoadingDetail] = useState(true);
  const [saving, setSaving] = useState(false);
  const [pickerOpen, setPickerOpen] = useState(false);
  const [error, setError] = useState('');
  const isCli = Boolean(detail.cliInstallationId);
  const { groups, loading: loadingModels } = useChatModelCatalog(!isCli);

  useEffect(() => {
    let active = true;
    setLoadingDetail(true);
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
          model: routeKey,
          isEnabled: merged.isEnabled,
          maxRounds: merged.maxRounds ?? undefined,
          maxToolCallsTotal: merged.maxToolCallsTotal ?? undefined,
        });
      })
      .catch(() => {
        if (!active) return;
        setDetail(agent);
        form.setFieldsValue({
          name: getAgentName(agent),
          description: agent.description ?? '',
          isEnabled: agent.isEnabled,
        });
      })
      .finally(() => {
        if (active) setLoadingDetail(false);
      });
    return () => {
      active = false;
    };
  }, [workspaceId, agent, form]);

  const handleSubmit = async (values: QuickEditFields) => {
    setSaving(true);
    setError('');
    try {
      const group = !isCli
        ? groups.find((g) => g.models.some((m) => m.routeKey === values.model))
        : undefined;
      const model = group?.models.find((m) => m.routeKey === values.model);

      const updated = await updateWorkspaceAgent(workspaceId, detail.agentId, {
        name: values.name.trim(),
        description: values.description?.trim() ?? '',
        isEnabled: values.isEnabled,
        explorerModel: detail.explorerModel,
        researcherModel: detail.researcherModel,
        plannerModel: detail.plannerModel,
        reviewerModel: detail.reviewerModel,
        developerModel: detail.developerModel,
        deployerModel: detail.deployerModel,
        testerModel: detail.testerModel,
        preferredProviderId: isCli
          ? detail.preferredProviderId
          : values.model
            ? (group?.providerId ?? detail.preferredProviderId)
            : undefined,
        preferredModelId: isCli
          ? detail.preferredModelId
          : values.model
            ? (model?.modelId ?? detail.preferredModelId)
            : undefined,
        maxRounds: isCli ? detail.maxRounds : (values.maxRounds ?? undefined),
        maxToolCallsTotal: isCli
          ? detail.maxToolCallsTotal
          : (values.maxToolCallsTotal ?? undefined),
      });
      message.success('智能体配置已保存');
      onUpdated({
        ...updated,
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
          <Button type="primary" loading={saving} onClick={() => form.submit()}>
            保存修改
          </Button>
        </Space>
      }
    >
      <Spin spinning={loadingDetail}>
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
          disabled={saving}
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

          {!isCli && (
            <Form.Item name="model" label="对话模型">
              <Select
                allowClear
                showSearch
                loading={loadingModels}
                optionFilterProp="label"
                placeholder="使用系统默认模型"
                options={groups.map((g) => ({
                  label: g.providerName,
                  options: g.models.map((m) => ({
                    value: m.routeKey,
                    label: m.displayName,
                  })),
                }))}
              />
            </Form.Item>
          )}

          <Form.Item name="isEnabled" label="启用状态" valuePropName="checked">
            <Switch checkedChildren="已启用" unCheckedChildren="已停用" />
          </Form.Item>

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
