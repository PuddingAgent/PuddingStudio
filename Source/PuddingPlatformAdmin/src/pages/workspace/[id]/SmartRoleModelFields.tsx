import { ProFormSelect } from '@ant-design/pro-components';
import { Alert, Button, Form, Select, Space, Typography } from 'antd';
import React, { useEffect, useState } from 'react';
import {
  listLlmModels,
  listLlmProviders,
  type LlmModelDto,
  type LlmProviderDto,
} from '@/services/platform/api';

const { Text } = Typography;

const SMART_ROLE_FIELDS = [
  {
    name: 'explorerModel',
    label: 'Explorer 探索者',
    description: '文件、代码库和会话记录探索',
  },
  {
    name: 'researcherModel',
    label: 'Researcher 研究员',
    description: '多源深度研究与分析',
  },
  {
    name: 'plannerModel',
    label: 'Planner 规划者',
    description: '任务规划与步骤分解',
  },
  {
    name: 'reviewerModel',
    label: 'Reviewer 审查者',
    description: '代码和方案质量审查',
  },
  {
    name: 'developerModel',
    label: 'Developer 开发者',
    description: '代码实现与构建',
  },
  {
    name: 'deployerModel',
    label: 'Deployer 部署者',
    description: '部署与运维任务',
  },
  {
    name: 'testerModel',
    label: 'Tester 测试者',
    description: '测试执行与结果分析',
  },
] as const;

interface ModelOption {
  label: string;
  value: string;
}

function toModelOptions(
  provider: LlmProviderDto,
  models: LlmModelDto[],
): ModelOption[] {
  return models
    .filter((model) => !model.isDeprecated && !model.isEmbedding)
    .sort((left, right) => left.sortOrder - right.sortOrder || left.name.localeCompare(right.name))
    .map((model) => ({
      label: `${provider.name} / ${model.name} (${Math.round(model.maxContextTokens / 1024)}K)`,
      value: `${provider.providerId}/${model.modelId}`,
    }));
}

const SmartRoleModelFields: React.FC<{ onChanged?: () => void }> = ({ onChanged }) => {
  const form = Form.useFormInstance();
  const [options, setOptions] = useState<ModelOption[]>([]);
  const [loading, setLoading] = useState(true);
  const [loadWarning, setLoadWarning] = useState<string>();
  const [batchModel, setBatchModel] = useState<string>();

  useEffect(() => {
    let active = true;

    void (async () => {
      setLoading(true);
      setLoadWarning(undefined);

      try {
        const providers = (await listLlmProviders())
          .filter((provider) => provider.isEnabled)
          .sort((left, right) => left.name.localeCompare(right.name));
        const modelResults = await Promise.allSettled(
          providers.map(async (provider) => ({
            provider,
            models: await listLlmModels(provider.providerId),
          })),
        );

        if (!active) return;

        const loadedOptions = modelResults.flatMap((result) =>
          result.status === 'fulfilled'
            ? toModelOptions(result.value.provider, result.value.models)
            : [],
        );
        setOptions(loadedOptions);

        const failedCount = modelResults.filter((result) => result.status === 'rejected').length;
        if (failedCount > 0) {
          setLoadWarning(`${failedCount} 个服务商的模型列表加载失败，当前仅显示已成功加载的模型。`);
        }
      } catch {
        if (active) {
          setOptions([]);
          setLoadWarning('LLM 服务商列表加载失败，已保存的配置仍会保留。');
        }
      } finally {
        if (active) setLoading(false);
      }
    })();

    return () => {
      active = false;
    };
  }, []);

  const applyBatchModel = (onlyEmpty: boolean) => {
    if (!batchModel) return;
    const nextValues = Object.fromEntries(
      SMART_ROLE_FIELDS
        .filter((role) => !onlyEmpty || !form.getFieldValue(role.name))
        .map((role) => [role.name, batchModel]),
    );
    form.setFieldsValue(nextValues);
    onChanged?.();
  };

  return (
    <>
      <Alert
        showIcon
        type="info"
        message="这些字段属于当前智能体实例"
        description="Smart 工具按角色选用下方配置的服务商和模型。留空时使用子智能体的默认模型策略。"
        style={{ marginBottom: 12 }}
      />
      <div
        style={{
          display: 'flex',
          alignItems: 'flex-end',
          gap: 8,
          padding: 12,
          marginBottom: 16,
          borderRadius: 8,
          background: 'rgba(124, 58, 237, 0.05)',
        }}
      >
        <div style={{ flex: 1, minWidth: 0 }}>
          <Text type="secondary" style={{ display: 'block', marginBottom: 6 }}>
            批量设置角色模型
          </Text>
          <Select
            value={batchModel}
            onChange={setBatchModel}
            options={options}
            loading={loading}
            showSearch
            allowClear
            optionFilterProp="label"
            placeholder="选择服务商 / 模型"
            style={{ width: '100%' }}
          />
        </div>
        <Space>
          <Button disabled={!batchModel} onClick={() => applyBatchModel(true)}>
            应用到未配置
          </Button>
          <Button disabled={!batchModel} onClick={() => applyBatchModel(false)}>
            全部应用
          </Button>
        </Space>
      </div>
      {loadWarning && (
        <Alert
          showIcon
          type="warning"
          message={loadWarning}
          style={{ marginBottom: 12 }}
        />
      )}
      <div
        style={{
          display: 'grid',
          gridTemplateColumns: 'repeat(2, minmax(0, 1fr))',
          columnGap: 16,
        }}
      >
        {SMART_ROLE_FIELDS.map((role) => (
          <ProFormSelect
            key={role.name}
            name={role.name}
            label={role.label}
            options={options}
            placeholder="选择服务商 / 模型"
            extra={role.description}
            fieldProps={{
              allowClear: true,
              loading,
              showSearch: true,
              optionFilterProp: 'label',
            }}
          />
        ))}
      </div>
    </>
  );
};

export default SmartRoleModelFields;
