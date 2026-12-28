import React, { useEffect, useMemo, useState } from 'react';
import {
  Alert,
  Button,
  Card,
  Drawer,
  Form,
  Input,
  InputNumber,
  Select,
  Space,
  Switch,
  Tag,
  Typography,
} from 'antd';
import { DeleteOutlined, PlusOutlined } from '@ant-design/icons';
import type {
  ModelPool,
  ModelPoolMember,
  ModelRoutingStrategy,
  PoolAgentAcquisitionMode,
  UnifiedModel,
} from '@/services/modelPoolApi';
import {
  MODEL_CONFIG_ID_PATTERN,
  POOL_ACQUISITION_OPTIONS,
  REASONING_EFFORT_OPTIONS,
  ROUTING_STRATEGY_OPTIONS,
  THINKING_MODE_OPTIONS,
  formatCatalogModelTitle,
  formatCatalogOptionLabel,
  formatCatalogUnavailableHint,
  formatModelRef,
  makeCatalogModelKey,
  normalizeModelParameters,
  parseCatalogModelKey,
  parseExtraJson,
} from './modelPoolMeta';

export type PoolEditorMode =
  | 'create-global'
  | 'edit-global'
  | 'create-workspace'
  | 'override-global'
  | 'edit-workspace';

interface MemberFormRow {
  memberId: string;
  modelKey?: string;
  priority: number;
  weight: number;
  maxConcurrent: number;
  enabled: boolean;
  reasoningEffort?: string;
  thinkingMode?: string;
  temperature?: number | null;
  maxOutputTokens?: number | null;
  extraJson?: string;
}

interface CatalogSelectOption {
  value: string;
  label: string;
  title: string;
  searchText: string;
  disabled: boolean;
  available: boolean;
  unavailableHint?: string;
  missingFromCatalog?: boolean;
}

interface PoolFormValues {
  poolId: string;
  name: string;
  description?: string;
  isEnabled: boolean;
  allowCodeWrite: boolean;
  routingStrategy: ModelRoutingStrategy;
  agentAcquisitionMode: PoolAgentAcquisitionMode;
  maxConcurrent: number;
  excludedModelPatterns: string[];
  members: MemberFormRow[];
}

export interface ModelPoolEditorDrawerProps {
  open: boolean;
  mode: PoolEditorMode;
  initialPool?: ModelPool | null;
  catalog: UnifiedModel[];
  saving?: boolean;
  notice?: string;
  onCancel: () => void;
  onSave: (pool: ModelPool) => Promise<void> | void;
}

const formGrid: React.CSSProperties = {
  display: 'grid',
  gridTemplateColumns: 'repeat(auto-fit, minmax(220px, 1fr))',
  columnGap: 14,
};

function toMemberFormRow(member: ModelPoolMember): MemberFormRow {
  const extra = member.parameters?.extra;
  return {
    memberId: member.memberId,
    modelKey: makeCatalogModelKey(
      member.sourceKind,
      member.providerId,
      member.modelId,
    ),
    priority: member.priority,
    weight: member.weight,
    maxConcurrent: member.maxConcurrent,
    enabled: member.enabled,
    reasoningEffort: member.parameters?.reasoningEffort ?? undefined,
    thinkingMode: member.parameters?.thinkingMode ?? undefined,
    temperature: member.parameters?.temperature ?? undefined,
    maxOutputTokens: member.parameters?.maxOutputTokens ?? undefined,
    extraJson:
      extra && Object.keys(extra).length > 0
        ? JSON.stringify(extra, null, 2)
        : '',
  };
}

function nextMemberId(rows: MemberFormRow[]): string {
  const used = new Set(rows.map((row) => row?.memberId).filter(Boolean));
  let index = rows.length + 1;
  while (used.has(`m${index}`)) {
    index += 1;
  }
  return `m${index}`;
}

function drawerTitle(mode: PoolEditorMode): string {
  switch (mode) {
    case 'create-global':
      return '新建全局模型池';
    case 'edit-global':
      return '编辑全局模型池';
    case 'create-workspace':
      return '新建工作区专属模型池';
    case 'override-global':
      return '编辑全局模型池（保存为工作区覆盖）';
    case 'edit-workspace':
      return '编辑工作区模型池';
  }
}

export const ModelPoolEditorDrawer: React.FC<ModelPoolEditorDrawerProps> = ({
  open,
  mode,
  initialPool,
  catalog,
  saving = false,
  notice,
  onCancel,
  onSave,
}) => {
  const [form] = Form.useForm<PoolFormValues>();
  const [validationNotice, setValidationNotice] = useState('');

  const lockPoolId =
    mode === 'edit-global' ||
    mode === 'edit-workspace' ||
    mode === 'override-global';

  const catalogOptions = useMemo<CatalogSelectOption[]>(() => {
    const map = new Map<string, CatalogSelectOption>();
    for (const item of catalog) {
      const value = makeCatalogModelKey(
        item.sourceKind,
        item.providerId,
        item.modelId,
      );
      const available = item.isAvailable === true;
      const title = formatCatalogModelTitle(item);
      const label = formatCatalogOptionLabel(item);
      map.set(value, {
        value,
        label,
        title,
        searchText: [
          label,
          item.providerId,
          item.providerName,
          item.modelId,
          item.name,
        ]
          .filter(Boolean)
          .join(' ')
          .toLowerCase(),
        disabled: !available,
        available,
        unavailableHint: available
          ? undefined
          : formatCatalogUnavailableHint(item),
      });
    }
    for (const member of initialPool?.members ?? []) {
      const value = makeCatalogModelKey(
        member.sourceKind,
        member.providerId,
        member.modelId,
      );
      if (!map.has(value)) {
        const title = formatModelRef(
          member.sourceKind,
          member.providerId,
          member.modelId,
        );
        const label = `[目录未收录] ${title}`;
        map.set(value, {
          value,
          label,
          title,
          searchText: [label, member.providerId, member.modelId]
            .filter(Boolean)
            .join(' ')
            .toLowerCase(),
          disabled: true,
          available: false,
          missingFromCatalog: true,
          unavailableHint: '该成员模型未在当前模型目录中收录，建议更换为可用模型',
        });
      }
    }
    const rank = (option: CatalogSelectOption) => {
      if (option.available) return 0;
      if (!option.missingFromCatalog) return 1;
      return 2;
    };
    return Array.from(map.values()).sort((a, b) => rank(a) - rank(b));
  }, [catalog, initialPool]);

  const catalogOptionMap = useMemo(
    () => new Map(catalogOptions.map((option) => [option.value, option])),
    [catalogOptions],
  );

  const watchedMembers = Form.useWatch('members', form);

  useEffect(() => {
    if (!open) return;
    setValidationNotice('');
    if (initialPool) {
      form.setFieldsValue({
        poolId: initialPool.poolId,
        name: initialPool.name,
        description: initialPool.description ?? '',
        isEnabled: initialPool.isEnabled,
        allowCodeWrite: initialPool.allowCodeWrite,
        routingStrategy: initialPool.routingStrategy,
        agentAcquisitionMode: initialPool.agentAcquisitionMode,
        maxConcurrent: initialPool.maxConcurrent,
        excludedModelPatterns: initialPool.excludedModelPatterns ?? [],
        members: (initialPool.members ?? []).map(toMemberFormRow),
      });
    } else {
      form.resetFields();
      form.setFieldsValue({
        poolId: '',
        name: '',
        description: '',
        isEnabled: true,
        allowCodeWrite: false,
        routingStrategy: 'priority_overflow',
        agentAcquisitionMode: 'reuse_then_spawn',
        maxConcurrent: 4,
        excludedModelPatterns: [],
        members: [],
      });
    }
  }, [open, initialPool, mode, form]);

  const handleSubmit = async () => {
    setValidationNotice('');
    let values: PoolFormValues;
    try {
      values = await form.validateFields();
    } catch {
      return;
    }
    const seenMemberIds = new Set<string>();
    const normalizedMembers: ModelPoolMember[] = [];

    for (const row of values.members ?? []) {
      const memberId = row.memberId.trim();
      const lowerId = memberId.toLowerCase();
      if (seenMemberIds.has(lowerId)) {
        setValidationNotice(`成员标识 ${memberId} 重复，请修改为唯一标识。`);
        return;
      }
      seenMemberIds.add(lowerId);

      const parsedRef = parseCatalogModelKey(row.modelKey ?? '');
      if (!parsedRef) {
        setValidationNotice(`成员 ${memberId} 未选择有效模型。`);
        return;
      }

      const extraResult = parseExtraJson(row.extraJson);
      if (extraResult.problem) {
        setValidationNotice(`成员 ${memberId}：${extraResult.problem}`);
        return;
      }

      const parameters = normalizeModelParameters({
        reasoningEffort: row.reasoningEffort,
        thinkingMode: row.thinkingMode,
        temperature: row.temperature,
        maxOutputTokens: row.maxOutputTokens,
        extra: extraResult.value,
      });

      normalizedMembers.push({
        memberId,
        sourceKind: parsedRef.sourceKind,
        providerId: parsedRef.providerId,
        modelId: parsedRef.modelId,
        priority: Math.trunc(row.priority),
        weight: Math.trunc(row.weight),
        maxConcurrent: Math.trunc(row.maxConcurrent),
        enabled: row.enabled !== false,
        ...(parameters ? { parameters } : {}),
      });
    }

    const isWorkspaceMode =
      mode === 'create-workspace' ||
      mode === 'override-global' ||
      mode === 'edit-workspace';

    const payload: ModelPool = {
      poolId: values.poolId.trim(),
      scope: isWorkspaceMode ? 'workspace' : 'global',
      name: values.name.trim(),
      description: values.description?.trim() || undefined,
      isSystem: mode === 'edit-global' ? !!initialPool?.isSystem : false,
      isEnabled: values.isEnabled !== false,
      allowCodeWrite: !!values.allowCodeWrite,
      routingStrategy: values.routingStrategy,
      agentAcquisitionMode: values.agentAcquisitionMode,
      maxConcurrent: Math.trunc(values.maxConcurrent),
      excludedModelPatterns: (values.excludedModelPatterns ?? [])
        .map((pattern) => pattern.trim())
        .filter(Boolean),
      members: normalizedMembers,
      version: mode === 'edit-workspace' ? (initialPool?.version ?? 1) : 0,
    };

    await onSave(payload);
  };

  return (
    <Drawer
      open={open}
      width={760}
      title={drawerTitle(mode)}
      destroyOnClose
      onClose={() => {
        if (!saving) onCancel();
      }}
      extra={
        <Space>
          <Button disabled={saving} onClick={onCancel}>
            取消
          </Button>
          <Button type="primary" loading={saving} onClick={handleSubmit}>
            保存模型池
          </Button>
        </Space>
      }
    >
      {mode === 'override-global' && (
        <Alert
          showIcon
          type="info"
          style={{ marginBottom: 14 }}
          message="将为当前工作区保存同标识覆盖副本；删除后可立即恢复继承全局默认。"
        />
      )}
      {(notice || validationNotice) && (
        <Alert
          showIcon
          type="warning"
          style={{ marginBottom: 14 }}
          message={validationNotice || notice}
        />
      )}

      <Form<PoolFormValues> form={form} layout="vertical">
        <div style={formGrid}>
          <Form.Item
            name="poolId"
            label="模型池标识"
            rules={[
              { required: true, whitespace: true, message: '请填写模型池标识' },
              {
                pattern: MODEL_CONFIG_ID_PATTERN,
                message:
                  '首字符须为字母或数字，仅允许字母、数字、点、短横线或下划线',
              },
            ]}
          >
            <Input
              disabled={lockPoolId}
              maxLength={128}
              placeholder="如 custom-coding-pool"
            />
          </Form.Item>
          <Form.Item
            name="name"
            label="展示名称"
            rules={[
              { required: true, whitespace: true, message: '请填写展示名称' },
            ]}
          >
            <Input maxLength={100} placeholder="如 主力混合编码池" />
          </Form.Item>
        </div>

        <Form.Item name="description" label="说明">
          <Input.TextArea
            autoSize={{ minRows: 2, maxRows: 4 }}
            placeholder="简述该模型池的适用阶段或成本策略"
          />
        </Form.Item>

        <div style={formGrid}>
          <Form.Item
            name="routingStrategy"
            label="路由策略"
            rules={[{ required: true, message: '请选择路由策略' }]}
          >
            <Select options={ROUTING_STRATEGY_OPTIONS} />
          </Form.Item>
          <Form.Item
            name="agentAcquisitionMode"
            label="智能体获取策略"
            rules={[{ required: true, message: '请选择智能体获取策略' }]}
          >
            <Select options={POOL_ACQUISITION_OPTIONS} />
          </Form.Item>
          <Form.Item
            name="maxConcurrent"
            label="池最大并发数"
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
          <Form.Item
            name="excludedModelPatterns"
            label="排除模型通配符"
            extra="命中通配符的模型将被自动跳过，例如 *flash*"
          >
            <Select
              mode="tags"
              tokenSeparators={[',', '，']}
              options={[{ value: '*flash*', label: '*flash*' }]}
              placeholder="输入通配符后按回车"
            />
          </Form.Item>
        </div>

        <div style={formGrid}>
          <Form.Item
            name="isEnabled"
            label="启用模型池"
            valuePropName="checked"
            extra="停用后不会返回任何候选模型"
          >
            <Switch />
          </Form.Item>
          <Form.Item
            name="allowCodeWrite"
            label="允许代码写入"
            valuePropName="checked"
            extra="护栏开关：仅开启后方可用于实施阶段修改代码文件"
          >
            <Switch />
          </Form.Item>
        </div>

        <Space
          align="center"
          style={{
            width: '100%',
            justifyContent: 'space-between',
            marginBottom: 8,
            marginTop: 8,
          }}
        >
          <Typography.Title level={5} style={{ margin: 0 }}>
            模型成员编排（支持跨 API 与 CLI 混编）
          </Typography.Title>
          <Typography.Text type="secondary">
            优先级数字越小越优先（允许 0）
          </Typography.Text>
        </Space>

        <Form.List name="members">
          {(fields, { add, remove }) => (
            <Space direction="vertical" style={{ width: '100%' }} size="middle">
              {fields.length === 0 && (
                <Typography.Text type="secondary">
                  暂未添加模型成员。可点击下方按钮从统一模型目录中添加 API 或
                  CLI 模型。
                </Typography.Text>
              )}
              {fields.map(({ key, name }, index) => {
                const selectedModelKey = watchedMembers?.[name]?.modelKey;
                const selectedOption = selectedModelKey
                  ? catalogOptionMap.get(selectedModelKey)
                  : undefined;
                return (
                <Card
                  key={key}
                  size="small"
                  title={
                    <Space>
                      <Tag color="blue">成员 {index + 1}</Tag>
                      <Typography.Text type="secondary">
                        同模型可按不同成员标识配置多组运行参数
                      </Typography.Text>
                    </Space>
                  }
                  extra={
                    <Button
                      size="small"
                      danger
                      icon={<DeleteOutlined />}
                      onClick={() => remove(name)}
                    >
                      移除
                    </Button>
                  }
                >
                  <div style={formGrid}>
                    <Form.Item
                      name={[name, 'memberId']}
                      label="成员标识"
                      rules={[
                        {
                          required: true,
                          whitespace: true,
                          message: '请填写成员标识',
                        },
                        {
                          pattern: MODEL_CONFIG_ID_PATTERN,
                          message: '仅允许字母、数字、点、短横线或下划线',
                        },
                      ]}
                    >
                      <Input maxLength={128} placeholder="如 m1" />
                    </Form.Item>
                    <Form.Item
                      name={[name, 'modelKey']}
                      label="选择模型（API / CLI）"
                      rules={[{ required: true, message: '请选择模型' }]}
                      extra={
                        selectedOption &&
                        !selectedOption.available &&
                        selectedOption.unavailableHint ? (
                          <Typography.Text
                            type="warning"
                            style={{ fontSize: 12 }}
                          >
                            {selectedOption.unavailableHint}
                          </Typography.Text>
                        ) : undefined
                      }
                    >
                      <Select
                        showSearch
                        optionFilterProp="label"
                        filterOption={(input, option) => {
                          const keyword = input.trim().toLowerCase();
                          if (!keyword) return true;
                          const opt = option as CatalogSelectOption | undefined;
                          const haystack =
                            opt?.searchText ??
                            String(opt?.label ?? '').toLowerCase();
                          return haystack.includes(keyword);
                        }}
                        popupMatchSelectWidth={false}
                        styles={{ popup: { root: { maxWidth: 520 } } }}
                        options={catalogOptions}
                        optionRender={(option) => {
                          const data = option.data as CatalogSelectOption;
                          return (
                            <div
                              style={{
                                whiteSpace: 'normal',
                                lineHeight: 1.4,
                                paddingBlock: 2,
                              }}
                            >
                              <div>
                                {!data.available && (
                                  <Tag
                                    color={
                                      data.missingFromCatalog
                                        ? 'orange'
                                        : 'default'
                                    }
                                    style={{ marginInlineEnd: 6 }}
                                  >
                                    {data.missingFromCatalog
                                      ? '目录未收录'
                                      : '不可用'}
                                  </Tag>
                                )}
                                <span>{data.title}</span>
                              </div>
                              {data.unavailableHint && (
                                <Typography.Text
                                  type="secondary"
                                  style={{
                                    display: 'block',
                                    fontSize: 12,
                                    marginTop: 2,
                                    whiteSpace: 'normal',
                                  }}
                                >
                                  {data.unavailableHint}
                                </Typography.Text>
                              )}
                            </div>
                          );
                        }}
                        placeholder="搜索服务商或模型名称"
                      />
                    </Form.Item>
                    <Form.Item
                      name={[name, 'priority']}
                      label="优先级（越小越先）"
                      rules={[
                        {
                          type: 'integer',
                          min: 0,
                          required: true,
                          message: '请填写不小于 0 的整数',
                        },
                      ]}
                    >
                      <InputNumber
                        min={0}
                        precision={0}
                        style={{ width: '100%' }}
                      />
                    </Form.Item>
                    <Form.Item
                      name={[name, 'weight']}
                      label="权重"
                      rules={[
                        {
                          type: 'integer',
                          min: 1,
                          required: true,
                          message: '请填写不小于 1 的整数',
                        },
                      ]}
                    >
                      <InputNumber
                        min={1}
                        precision={0}
                        style={{ width: '100%' }}
                      />
                    </Form.Item>
                    <Form.Item
                      name={[name, 'maxConcurrent']}
                      label="成员最大并发"
                      rules={[
                        {
                          type: 'integer',
                          min: 1,
                          required: true,
                          message: '请填写不小于 1 的整数',
                        },
                      ]}
                    >
                      <InputNumber
                        min={1}
                        precision={0}
                        style={{ width: '100%' }}
                      />
                    </Form.Item>
                    <Form.Item
                      name={[name, 'enabled']}
                      label="启用成员"
                      valuePropName="checked"
                    >
                      <Switch />
                    </Form.Item>
                  </div>

                  <div style={formGrid}>
                    <Form.Item
                      name={[name, 'reasoningEffort']}
                      label="推理强度"
                    >
                      <Select
                        allowClear
                        options={REASONING_EFFORT_OPTIONS}
                        placeholder="留空继承模型默认"
                      />
                    </Form.Item>
                    <Form.Item
                      name={[name, 'thinkingMode']}
                      label="思考模式"
                    >
                      <Select
                        allowClear
                        options={THINKING_MODE_OPTIONS}
                        placeholder="留空继承模型默认"
                      />
                    </Form.Item>
                    <Form.Item
                      name={[name, 'temperature']}
                      label="采样温度（0 至 2）"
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
                        placeholder="留空继承默认"
                      />
                    </Form.Item>
                    <Form.Item
                      name={[name, 'maxOutputTokens']}
                      label="最大输出上限（tokens）"
                      rules={[
                        {
                          type: 'integer',
                          min: 1,
                          message: '输出上限须为正整数',
                        },
                      ]}
                    >
                      <InputNumber
                        min={1}
                        precision={0}
                        style={{ width: '100%' }}
                        placeholder="留空继承默认"
                      />
                    </Form.Item>
                  </div>

                  <Form.Item
                    name={[name, 'extraJson']}
                    label="扩展模型参数（可选 JSON 对象）"
                    extra="仅填写模型选项，请勿包含密钥或启动命令"
                    style={{ marginBottom: 0 }}
                  >
                    <Input.TextArea
                      rows={2}
                      placeholder="留空表示不覆盖扩展参数"
                    />
                  </Form.Item>
                </Card>
                );
              })}

              <Button
                block
                type="dashed"
                icon={<PlusOutlined />}
                onClick={() => {
                  const currentRows =
                    (form.getFieldValue('members') as MemberFormRow[]) ?? [];
                  const firstAvailableModelKey = catalogOptions.find(
                    (option) => !option.disabled,
                  )?.value;
                  add({
                    memberId: nextMemberId(currentRows),
                    modelKey: firstAvailableModelKey,
                    priority: currentRows.length + 1,
                    weight: 100,
                    maxConcurrent: 1,
                    enabled: true,
                    extraJson: '',
                  });
                }}
              >
                添加模型成员
              </Button>
            </Space>
          )}
        </Form.List>
      </Form>
    </Drawer>
  );
};
