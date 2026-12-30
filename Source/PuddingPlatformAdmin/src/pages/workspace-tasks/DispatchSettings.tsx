import { TASK_STATUS_LABELS } from '@/services/platform/taskStatus';
import { ResponsiveDrawer as Drawer } from '@/components/ResponsiveOverlay';
import React, { useState } from 'react';
import {
  Alert,
  App,
  Button,
  Card,
  Collapse,
  Form,
  Input,
  InputNumber,
  Popconfirm,
  Slider,
  Select,
  Space,
  Switch,
  Tabs,
  Tag,
  Typography,
} from 'antd';
import type { WorkspaceAgentDto } from '@/services/platform/api';
import {
  stageError,
  type DispatchPolicyTemplateDto,
  type PackInput,
  type TemplateInput,
  type VerificationRulePackDto,
  type ThrottleInput,
  type WorkspaceDispatchThrottlingDto,
} from '@/services/taskStageV2Api';
import {
  agentOptions,
  defaultStep,
  flashHint,
  grid,
  implementPoolHint,
  readOnlyHint,
  stageKeys,
  stageNames,
  usePolicies,
  useSnapshot,
} from '@/components/tasks/stageShared';
import {
  stagePoolOptions,
  validateSteps,
} from '@/components/tasks/stagePolicy';
import { STAGE_ACQUISITION_OPTIONS } from '@/components/model-pools/modelPoolMeta';
import { WorkspaceModelPoolsTab } from './WorkspaceModelPoolsTab';

type Catalog = ReturnType<typeof usePolicies>;
type Editing =
  | { kind: 'template'; item?: DispatchPolicyTemplateDto; clone?: boolean }
  | { kind: 'pack'; item?: VerificationRulePackDto };
const required = [{ required: true, whitespace: true, message: '请填写此项' }];
const numberRules = [{ required: true, message: '请填写整数' }];

function TemplateForm({
  draft,
  agents,
  catalog,
  save,
}: {
  draft: Extract<Editing, { kind: 'template' }>;
  agents: WorkspaceAgentDto[];
  catalog: Catalog;
  save: (data: TemplateInput) => void;
}) {
  const { item, clone } = draft;
  const { message } = App.useApp();
  const locked = !!item?.isSystem && !clone;
  const [expanded, expand] = useState<string[]>(['research']);
  const sharedPacks =
    catalog.packs.data?.items
      ?.filter((pack) => pack.scope === 'workspace' && pack.isEnabled)
      .map((pack) => ({ value: pack.packId, label: pack.name })) ?? [];
  const steps = stageKeys.map((key) => ({
    ...defaultStep(key),
    ...item?.steps.find((s) => s.stageKey === key),
    ...(clone && key === 'archive' ? { autoPush: false } : {}),
  }));

  return (
    <Form<TemplateInput>
      layout="vertical"
      id="policy-edit"
      initialValues={{
        name: clone ? item?.name + ' 副本' : item?.name,
        description: item?.description,
        steps,
      }}
      onFinishFailed={({ errorFields }) => {
        const index = errorFields.find((error) => error.name[0] === 'steps')
          ?.name[1];
        if (typeof index === 'number') expand([stageKeys[index]]);
        message.error('请检查标红的设置后再保存。');
      }}
      onFinish={(values) => {
        const normalized = steps.map((step, index) => {
          const config = { ...step, ...values.steps[index] };
          if (config.stageKey === 'approve') {
            config.requireHumanApproval = true;
            config.gateMode = 'human_checkpoint';
          } else if (
            config.requireHumanApproval !== step.requireHumanApproval
          ) {
            config.gateMode = config.requireHumanApproval
              ? 'auto_then_human'
              : 'auto_gate';
          }
          if (config.stageKey !== 'archive') delete config.autoPush;
          return config;
        });
        const issue = validateSteps(normalized);
        if (issue) {
          message.error(issue);
          return;
        }
        save({
          ...values,
          isDefault: !clone && !!item?.isDefault,
          name: values.name.trim(),
          steps: normalized,
        });
      }}
    >
      <Form.Item name="name" label="模板名称" rules={required}>
        <Input maxLength={100} />
      </Form.Item>
      <Form.Item name="description" label="说明">
        <Input.TextArea autoSize />
      </Form.Item>
      <Alert
        showIcon
        type="warning"
        message={flashHint}
        description={
          locked
            ? '如需更改内置模板的启用阶段，请返回列表克隆模板。'
            : '调研与归档始终启用，实施与测试验收需一起启用或停用。'
        }
        style={{ marginBottom: 12 }}
      />
      {catalog.pools.feedback}
      {catalog.packs.feedback}
      <Collapse
        activeKey={expanded}
        onChange={expand}
        items={stageKeys.map((key, i) => {
          const path = (field: string) => ['steps', i, field];
          return {
            key,
            forceRender: true,
            label: i + 1 + ' · ' + stageNames[key],
            children: (
              <>
                <div style={grid}>
                  <Form.Item
                    name={path('enabled')}
                    label="启用阶段"
                    valuePropName="checked"
                  >
                    <Switch
                      disabled={
                        locked || key === 'research' || key === 'archive'
                      }
                    />
                  </Form.Item>
                  <Form.Item
                    name={path('requireHumanApproval')}
                    label="需要人工确认"
                    valuePropName="checked"
                  >
                    <Switch disabled={key === 'approve' || key === 'archive'} />
                  </Form.Item>
                  <Form.Item
                    name={path('allowedPoolIds')}
                    label="绑定模型池"
                    rules={
                      ['approve', 'archive'].includes(key)
                        ? []
                        : [{ required: true, message: '请选择模型池' }]
                    }
                    extra={key === 'implement' ? implementPoolHint : undefined}
                  >
                    <Select
                      mode="multiple"
                      optionFilterProp="label"
                      options={stagePoolOptions(catalog.poolOptions, key)}
                      placeholder="选择工作区有效模型池"
                    />
                  </Form.Item>
                  <Form.Item
                    name={path('agentAcquisitionMode')}
                    label="智能体获取策略"
                  >
                    <Select
                      options={STAGE_ACQUISITION_OPTIONS}
                      placeholder="选择智能体获取策略"
                    />
                  </Form.Item>
                  <Form.Item
                    name={path('excludedModelPatterns')}
                    label="排除的模型（输入后按回车）"
                  >
                    <Select
                      mode="tags"
                      tokenSeparators={[',', '，']}
                      options={[{ value: '*flash*' }]}
                    />
                  </Form.Item>
                  <Form.Item
                    name={path('preferredAgentIds')}
                    label="偏好智能体"
                  >
                    <Select
                      mode="multiple"
                      optionFilterProp="label"
                      options={agentOptions(agents)}
                    />
                  </Form.Item>
                  <Form.Item
                    name={path('rulePackIds')}
                    label="验收规则包"
                    extra={
                      key === 'verify'
                        ? '模板仅可绑定工作区规则包。个人规则包请在任务上添加。'
                        : undefined
                    }
                  >
                    <Select
                      mode="multiple"
                      optionFilterProp="label"
                      options={sharedPacks}
                    />
                  </Form.Item>
                  <Form.Item
                    name={path('maxRounds')}
                    label="最大轮次"
                    rules={numberRules}
                  >
                    <InputNumber min={1} max={100} precision={0} />
                  </Form.Item>
                  <Form.Item
                    name={path('timeoutSeconds')}
                    label="超时（秒）"
                    rules={numberRules}
                  >
                    <InputNumber min={1} max={86400} precision={0} />
                  </Form.Item>
                </div>
                <Form.Item name={path('promptTemplate')} label="阶段专属提示词">
                  <Input.TextArea rows={3} />
                </Form.Item>
                {key === 'archive' && (
                  <Form.Item
                    name={path('autoPush')}
                    label="归档时自动推送"
                    valuePropName="checked"
                    extra="默认关闭。仅显式开启后才会将提交推送到远端。"
                  >
                    <Switch />
                  </Form.Item>
                )}
              </>
            ),
          };
        })}
      />
    </Form>
  );
}

function PackForm({
  item,
  save,
}: {
  item?: VerificationRulePackDto;
  save: (data: PackInput) => void;
}) {
  return (
    <Form<PackInput>
      layout="vertical"
      id="policy-edit"
      initialValues={{
        name: item?.name,
        description: item?.description,
        scope: item?.scope ?? 'workspace',
        isEnabled: item?.isEnabled ?? true,
        promptInstructions: item?.promptInstructions ?? '',
        checklistItems: item?.checklistItems ?? [],
      }}
      onFinish={(values) =>
        save({
          ...values,
          name: values.name.trim(),
          checklistItems: values.checklistItems.map((x) => ({
            ...x,
            title: x.title.trim(),
            code: x.code.trim(),
          })),
        })
      }
    >
      <Form.Item name="name" label="规则包名称" rules={required}>
        <Input maxLength={100} />
      </Form.Item>
      <Form.Item name="description" label="说明">
        <Input.TextArea autoSize />
      </Form.Item>
      <div style={grid}>
        <Form.Item name="scope" label="可用范围">
          <Select
            disabled={!!item}
            options={[
              { value: 'workspace', label: '工作区' },
              { value: 'user', label: '仅自己' },
            ]}
          />
        </Form.Item>
        <Form.Item name="isEnabled" label="启用规则包" valuePropName="checked">
          <Switch />
        </Form.Item>
      </div>
      <Form.Item name="promptInstructions" label="验证提示词">
        <Input.TextArea
          rows={5}
          placeholder="告诉验收智能体需要检查哪些内容、提供哪些证据"
        />
      </Form.Item>
      <Form.List
        name="checklistItems"
        rules={[
          {
            validator: async (_, items) => {
              const codes = items.map((x: { code?: string }) => x.code?.trim());
              if (new Set(codes).size !== codes.length)
                throw new Error('检查项编号不能重复，请修改编号。');
            },
          },
        ]}
      >
        {(fields, { add, remove }, { errors }) => (
          <>
            {fields.map(({ key, name }) => (
              <div
                key={key}
                style={{
                  display: 'flex',
                  alignItems: 'center',
                  gap: 8,
                  flexWrap: 'wrap',
                }}
              >
                <Form.Item
                  name={[name, 'code']}
                  label="编号"
                  rules={required}
                  style={{ flex: '1 1 100px' }}
                >
                  <Input />
                </Form.Item>
                <Form.Item
                  name={[name, 'title']}
                  label="检查内容"
                  rules={required}
                  style={{ flex: '2 1 180px' }}
                >
                  <Input />
                </Form.Item>
                <Form.Item
                  name={[name, 'required']}
                  label="必勾"
                  valuePropName="checked"
                >
                  <Switch />
                </Form.Item>
                <Button danger onClick={() => remove(name)}>
                  移除
                </Button>
              </div>
            ))}
            <Form.ErrorList errors={errors} />
            <Button
              block
              type="dashed"
              onClick={() => add({ code: '', title: '', required: true })}
            >
              添加检查项
            </Button>
          </>
        )}
      </Form.List>
    </Form>
  );
}

const limits = [
  ['research', 'maxConcurrentResearch'],
  ['plan', 'maxConcurrentPlan'],
  ['implement', 'maxConcurrentImplement'],
  ['verify', 'maxConcurrentVerify'],
] as const;
function ConcurrencyLimit({
  id,
  label,
  value,
  onChange,
}: {
  id?: string;
  label: string;
  value?: number | null;
  onChange?: (value: number | null) => void;
}) {
  return (
    <div style={{ display: 'flex', gap: 12, alignItems: 'center' }}>
      <Slider
        min={0}
        max={16}
        step={1}
        style={{ flex: 1 }}
        ariaLabelForHandle={label + '并发上限滑块'}
        value={value ?? 0}
        onChange={onChange}
      />
      <InputNumber
        id={id}
        style={{ width: 70 }}
        min={0}
        max={16}
        precision={0}
        value={value}
        onChange={onChange}
      />
    </div>
  );
}

function Throttling({
  api,
  revision,
  readOnly,
}: {
  api: Catalog['api'];
  revision: number;
  readOnly: boolean;
}) {
  const { data, feedback, retry } = useSnapshot(api.throttling, revision);
  const [draft, setDraft] = useState<WorkspaceDispatchThrottlingDto>();
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState('');
  const { message } = App.useApp();
  if (!data) return feedback;
  const base = draft ?? data;
  const stale = base.revision !== data.revision;
  const submit = async (values: ThrottleInput) => {
    if (saving || stale || readOnly) return;
    setSaving(true);
    setError('');
    try {
      await api.saveThrottling({
        ...values,
        maxConcurrentPerCliAgent: 1,
        priorityStrategy: 'priority_then_fifo',
        expectedRevision: base.revision,
      });
      setDraft(undefined);
      retry();
      message.success('调度设置已保存');
    } catch (e) {
      setError(stageError(e));
      retry();
    } finally {
      setSaving(false);
    }
  };
  return (
    <>
      {feedback}
      <Space wrap style={{ marginBottom: 16 }}>
        <Typography.Text type="secondary">
          任务按优先级排队，同级先到先处理。每个命令行智能体同时只能处理 1
          项任务。
        </Typography.Text>
        <Button size="small" onClick={retry}>
          刷新并发数
        </Button>
      </Space>
      <Form<ThrottleInput>
        key={base.revision}
        layout="vertical"
        disabled={readOnly || saving}
        initialValues={base}
        onValuesChange={() => setDraft(base)}
        onFinish={submit}
      >
        <div
          style={{
            ...grid,
            gridTemplateColumns:
              'repeat(auto-fit, minmax(min(100%, 280px), 1fr))',
          }}
        >
          <Form.Item
            name="enabled"
            label="工作区自动推进"
            valuePropName="checked"
          >
            <Switch />
          </Form.Item>
          <Form.Item
            name="autoResearchBacklogEnabled"
            label="自动调研积压任务"
            valuePropName="checked"
          >
            <Switch />
          </Form.Item>
          {limits.map(([key, field]) => (
            <Card
              size="small"
              style={{ marginBottom: 14 }}
              key={key}
              title={stageNames[key]}
              extra={
                <Tag
                  aria-live="polite"
                  color={
                    (data.activeCounts?.[key] ?? 0) >= data[field]
                      ? 'orange'
                      : 'blue'
                  }
                >
                  {TASK_STATUS_LABELS.InProgress} {data.activeCounts?.[key] ?? '—'}
                </Tag>
              }
            >
              <Form.Item
                name={field}
                style={{ marginBottom: 0 }}
                label={stageNames[key] + '并发上限'}
                rules={[
                  {
                    type: 'integer',
                    min: 0,
                    max: 16,
                    required: true,
                    message: '请输入 0 到 16 间的整数',
                  },
                ]}
                extra="设为 0 暂停自动派单"
              >
                <ConcurrencyLimit label={stageNames[key]} />
              </Form.Item>
            </Card>
          ))}
        </div>
        {(error || stale) && (
          <Alert
            type="warning"
            message={stale ? '设置已被他人修改，请重新加载后再编辑。' : error}
            action={
              <Button
                onClick={() => {
                  setError('');
                  setDraft(undefined);
                  retry();
                }}
              >
                重新加载
              </Button>
            }
          />
        )}
        <Button
          type="primary"
          htmlType="submit"
          disabled={readOnly || stale}
          loading={saving}
        >
          保存调度设置
        </Button>
      </Form>
    </>
  );
}

export function DispatchSettings({
  workspace,
  agents,
  readOnly,
  revision,
  onClose,
}: {
  workspace: string;
  agents: WorkspaceAgentDto[];
  readOnly: boolean;
  revision: number;
  onClose: () => void;
}) {
  const catalog = usePolicies(workspace);
  const { templates, packs, api } = catalog;
  const [draft, edit] = useState<Editing>();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const { message } = App.useApp();
  const run = async (action: () => Promise<unknown>, refresh: () => void) => {
    if (readOnly || busy) return;
    setBusy(true);
    setError('');
    try {
      await action();
      edit(undefined);
      refresh();
      message.success('已更新');
    } catch (e) {
      setError(stageError(e));
    } finally {
      setBusy(false);
    }
  };
  const disabled = readOnly || busy;
  const failure = error && (
    <Alert
      type="warning"
      message={error}
      action={
        <Button
          onClick={() => {
            templates.retry();
            packs.retry();
            edit(undefined);
            setError('');
          }}
        >
          重新加载
        </Button>
      }
    />
  );
  const manage = (kind: 'template' | 'pack') => {
    const policy = kind === 'template';
    const data = policy ? templates : packs;
    const noun = policy ? '模板' : '规则包';
    return (
      <Space direction="vertical" style={{ width: '100%' }} size="middle">
        <Button
          type="primary"
          disabled={disabled}
          onClick={() => edit({ kind })}
        >
          新建{noun}
        </Button>
        {data.feedback}
        {data.data?.items?.length === 0 && (
          <Typography.Text type="secondary">
            还没有{noun}，可在上方新建或{' '}
            <Button type="link" onClick={data.retry}>
              重新加载
            </Button>
          </Typography.Text>
        )}
        {data.data?.items?.map((item) => {
          const isTemplate = 'templateId' in item;
          const id = isTemplate ? item.templateId : item.packId;
          const begin = () =>
            edit(
              isTemplate ? { kind: 'template', item } : { kind: 'pack', item },
            );
          return (
            <Card key={id} size="small">
              <Space wrap>
                <strong>{item.name}</strong>
                {item.isSystem && <Tag>内置</Tag>}
                {isTemplate ? (
                  item.isDefault && <Tag color="blue">默认</Tag>
                ) : (
                  <>
                    <Tag>{item.scope === 'user' ? '仅自己' : '工作区'}</Tag>
                    <Tag color={item.isEnabled ? 'green' : 'default'}>
                      {item.isEnabled ? '已启用' : '已停用'}
                    </Tag>
                  </>
                )}
              </Space>
              {item.description && <p>{item.description}</p>}
              <div style={{ marginBlock: 8 }}>
                {isTemplate
                  ? item.steps
                      .filter((s) => s.enabled)
                      .map((s) => stageNames[s.stageKey])
                      .join(' → ')
                  : item.checklistItems.length + ' 项检查'}
              </div>
              <Space wrap>
                <Button size="small" disabled={disabled} onClick={begin}>
                  编辑
                </Button>
                {isTemplate && (
                  <Button
                    size="small"
                    disabled={disabled}
                    onClick={() =>
                      edit({ kind: 'template', item, clone: true })
                    }
                  >
                    克隆
                  </Button>
                )}
                {!item.isSystem && (
                  <Popconfirm
                    title={'删除“' + item.name + '”？'}
                    okText="删除"
                    cancelText="取消"
                    onConfirm={() =>
                      run(
                        () =>
                          isTemplate
                            ? api.templates.remove(id)
                            : api.packs.remove(id),
                        data.retry,
                      )
                    }
                  >
                    <Button size="small" danger disabled={disabled}>
                      删除
                    </Button>
                  </Popconfirm>
                )}
              </Space>
            </Card>
          );
        })}
      </Space>
    );
  };
  return (
    <Drawer open title="调度与验收" width={790} onClose={onClose}>
      {readOnly && <Alert type="info" message={readOnlyHint} />}
      {!draft && failure}
      <Tabs
        items={[
          {
            key: 'templates',
            label: '调度策略模板',
            children: manage('template'),
          },
          {
            key: 'pools',
            label: '工作区模型池',
            children: (
              <WorkspaceModelPoolsTab
                workspace={workspace}
                readOnly={readOnly}
                onChanged={() => void catalog.pools.retry()}
              />
            ),
          },
          { key: 'packs', label: '自定义验收规则包', children: manage('pack') },
          {
            key: 'throttle',
            label: '自动调度节流设置',
            children: (
              <Throttling api={api} revision={revision} readOnly={readOnly} />
            ),
          },
        ]}
      />
      {draft && (
        <Drawer
          open
          width={680}
          title={
            (draft.kind === 'template' && draft.clone
              ? '克隆'
              : draft.item
                ? '编辑'
                : '新建') +
            (draft.kind === 'template' ? '调度策略模板' : '验收规则包')
          }
          onClose={() => {
            if (!busy) {
              edit(undefined);
              setError('');
            }
          }}
          extra={
            <Button
              type="primary"
              loading={busy}
              disabled={disabled}
              form="policy-edit"
              htmlType="submit"
            >
              保存
            </Button>
          }
        >
          {failure}
          {draft.kind === 'template' ? (
            <TemplateForm
              draft={draft}
              agents={agents}
              catalog={catalog}
              save={(values) =>
                run(
                  () =>
                    draft.item && !draft.clone
                      ? api.templates.update(draft.item.templateId, {
                          ...values,
                          expectedVersion: draft.item.version,
                        })
                      : api.templates.create(values),
                  templates.retry,
                )
              }
            />
          ) : (
            <PackForm
              item={draft.item}
              save={(values) =>
                run(
                  () =>
                    draft.item
                      ? api.packs.update(draft.item.packId, {
                          ...values,
                          expectedVersion: draft.item.version,
                        })
                      : api.packs.create(values),
                  packs.retry,
                )
              }
            />
          )}
        </Drawer>
      )}
    </Drawer>
  );
}
