import { history } from '@umijs/max';
import { Alert, Button, Drawer, Form, Input, InputNumber, Select, Space } from 'antd';
import * as React from 'react';
import { useEffect, useRef, useState } from 'react';
import { useChatModelCatalog } from '@/hooks/useChatModelCatalog';
import {
  createWorkspaceAgent, listGlobalAgentTemplates,
  type GlobalAgentTemplateDto, type WorkspaceAgentDto,
} from '@/services/platform/api';

interface Props {
  workspaceId: string;
  canRegisterExternal: boolean;
  onClose: () => void;
  onCreated: (agent: WorkspaceAgentDto) => void;
}

type AgentKind = 'builtin' | 'template' | 'external';
interface AgentFields {
  name: string;
  description?: string;
  templateId?: string;
  model?: string;
  maxRounds?: number;
  maxToolCallsTotal?: number;
}

export default function AgentCreateDrawer({ workspaceId, canRegisterExternal, onClose, onCreated }: Props) {
  const [kind, setKind] = useState<AgentKind>('builtin');
  const [form] = Form.useForm<AgentFields>();
  const [templates, setTemplates] = useState<GlobalAgentTemplateDto[]>([]);
  const [loadingTemplates, setLoadingTemplates] = useState(false);
  const [templateError, setTemplateError] = useState(false);
  const [reload, setReload] = useState(0);
  const { groups, loading } = useChatModelCatalog(kind !== 'external');
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState('');
  const submitting = useRef(false);
  const descriptionEdited = useRef(false);
  const mounted = useRef(false);

  useEffect(() => {
    mounted.current = true;
    return () => { mounted.current = false; };
  }, []);

  useEffect(() => {
    if (kind !== 'template') return;
    let active = true;
    setLoadingTemplates(true);
    setTemplateError(false);
    listGlobalAgentTemplates(true)
      .then(items => { if (active) setTemplates(items.filter(item => item.isEnabled)); })
      .catch(() => { if (active) { setTemplates([]); setTemplateError(true); } })
      .finally(() => { if (active) setLoadingTemplates(false); });
    return () => { active = false; };
  }, [kind, reload]);

  async function submit(values: AgentFields) {
    if (submitting.current) return;
    if (kind === 'external') {
      if (!canRegisterExternal) return;
      const params = new URLSearchParams({ workspace: workspaceId, create: '1', name: values.name.trim() });
      history.push('/system-config/agent-adapters?' + params.toString());
      return;
    }
    const template = kind === 'template' ? templates.find(item => item.templateId === values.templateId) : undefined;
    if (kind === 'template' && !template) {
      setError('请选择可用的角色模板');
      return;
    }
    // Keep the provider and model as two identifiers. Model IDs may themselves contain slashes.
    const group = groups.find(item => item.models.some(model => model.routeKey === values.model));
    const model = group?.models.find(item => item.routeKey === values.model);
    if (values.model && !model) {
      setError('所选模型已不可用，请重新选择');
      return;
    }
    submitting.current = true;
    setSaving(true);
    setError('');
    let created: WorkspaceAgentDto;
    try {
      created = await createWorkspaceAgent(workspaceId, {
        name: values.name.trim(), description: values.description?.trim(),
        sourceTemplateId: template ? 'global:' + template.templateId : undefined,
        preferredProviderId: group?.providerId, preferredModelId: model?.modelId,
        maxRounds: values.maxRounds ?? undefined, maxToolCallsTotal: values.maxToolCallsTotal ?? undefined,
        isEnabled: true,
      });
    } catch (err) {
      if (mounted.current) {
        const response = (err as { response?: { data?: { message?: string } } } | null)?.response;
        setError(response?.data?.message || (err instanceof Error ? err.message : '创建失败，请重试'));
      }
      return;
    } finally {
      submitting.current = false;
      if (mounted.current) setSaving(false);
    }
    if (mounted.current) onCreated(created);
  }

  return <Drawer title="新建智能体" open width="min(440px, 100vw)" onClose={() => { if (!submitting.current) onClose(); }}
    footer={<Space><Button onClick={onClose} disabled={saving}>取消</Button>
      <Button type="primary" loading={saving} onClick={() => form.submit()}
        disabled={kind === 'template' && (loadingTemplates || !templates.length)}>
        {kind === 'external' ? '配置接入凭据' : '创建并进入对话'}
      </Button></Space>}>
    <Form form={form} layout="vertical" disabled={saving} onFinish={submit}>
      <Form.Item label="类型">
        <Select aria-label="智能体类型" value={kind} onChange={value => { setKind(value); setError(''); }}
          options={[
            { value: 'builtin', label: '内置智能体' },
            { value: 'template', label: '从角色模板创建' },
            ...(canRegisterExternal ? [{ value: 'external', label: '外部 Agent 工具' }] : []),
          ]} />
      </Form.Item>
      {kind === 'template' && <>
        <Form.Item name="templateId" label="角色模板" rules={[{ required: true, message: '请选择角色模板' }]}>
          <Select loading={loadingTemplates} placeholder="选择已启用的模板"
            options={templates.map(t => ({ value: t.templateId, label: t.name }))}
            onChange={id => {
              const template = templates.find(t => t.templateId === id);
              if (!descriptionEdited.current) form.setFieldValue('description', template?.description);
            }} />
        </Form.Item>
        {templateError && <Alert type="error" message="角色模板加载失败"
          action={<Button size="small" onClick={() => setReload(n => n + 1)}>重试</Button>} />}
        {!loadingTemplates && !templateError && templates.length === 0 && <p>当前没有已启用的角色模板。</p>}
      </>}
      <Form.Item name="name" label={kind === 'external' ? '工具名称' : '名称'}
        rules={[{ required: true, whitespace: true, message: '请输入名称' }]}>
        <Input autoFocus maxLength={100} placeholder={kind === 'external' ? '例如 Codex、Claude Code 或 DSH' : '智能体名称'} />
      </Form.Item>
      {kind === 'external' ? <p>下一步为当前工作区签发接入凭据。工具注册并开始发送心跳后，接入页会显示在线状态。</p> : <>
        <Form.Item label="职责描述" name="description" rules={[{ required: true, whitespace: true, message: '请填写职责描述' }]}>
          <Input.TextArea onChange={() => { descriptionEdited.current = true; }}
            autoSize={{ minRows: 2, maxRows: 4 }} placeholder="用一句话说明它负责什么" />
        </Form.Item>
        <Form.Item label="对话模型" name="model">
          <Select allowClear showSearch loading={loading} optionFilterProp="label" placeholder="使用模板或系统默认模型"
            options={groups.map(g => ({ label: g.providerName, options: g.models.map(m => ({ value: m.routeKey, label: m.displayName })) }))} />
        </Form.Item>
        <details><summary>高级设置</summary>
          <Form.Item label="每次执行的最大轮数" name="maxRounds" rules={[{ type: 'integer', min: 1 }]}>
            <InputNumber min={1} precision={0} placeholder="沿用默认值" />
          </Form.Item>
          <Form.Item label="每次执行的最大工具调用数" name="maxToolCallsTotal" rules={[{ type: 'integer', min: 1 }]}>
            <InputNumber min={1} precision={0} placeholder="沿用默认值" />
          </Form.Item>
        </details>
      </>}
      {error && <Alert type="error" showIcon message={error} />}
    </Form>
  </Drawer>;
}
