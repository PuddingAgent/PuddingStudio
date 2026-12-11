import { history } from '@umijs/max';
import { Alert, Button, Drawer, Form, Input, InputNumber, Select, Space } from 'antd';
import * as React from 'react';
import { useEffect, useRef, useState } from 'react';
import { useChatModelCatalog } from '@/hooks/useChatModelCatalog';
import {
  createWorkspaceAgent, listCliInstallations, listGlobalAgentTemplates,
  type CliInstallationOption, type GlobalAgentTemplateDto, type WorkspaceAgentDto,
} from '@/services/platform/api';

interface Props {
  workspaceId: string;
  canRegisterExternal: boolean;
  onClose: () => void;
  onCreated: (agent: WorkspaceAgentDto) => void;
}

type AgentKind = 'builtin' | 'cli' | 'external';
interface AgentFields {
  name: string;
  description?: string;
  templateId?: string;
  model?: string;
  installationId?: string;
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
  const { groups, loading } = useChatModelCatalog(kind === 'builtin');
  const [installs, setInstalls] = useState<CliInstallationOption[]>([]);
  const [installState, setInstallState] = useState<'loading' | 'ready' | 'error'>('loading');
  const selectedId = Form.useWatch('installationId', form);
  const selectedInstall = installs.find(i => i.installationId === selectedId);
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
    let active = true;
    setLoadingTemplates(true);
    setTemplateError(false);
    listGlobalAgentTemplates(true)
      .then(items => { if (active) setTemplates(items.filter(item => item.isEnabled)); })
      .catch(() => { if (active) { setTemplates([]); setTemplateError(true); } })
      .finally(() => { if (active) setLoadingTemplates(false); });
    return () => { active = false; };
  }, [reload]);

  useEffect(() => {
    if (kind !== 'cli') return;
    let active = true;
    setInstalls([]);
    setInstallState('loading');
    listCliInstallations(workspaceId).then(items => {
      if (active) { setInstalls(items); setInstallState('ready'); }
    }).catch(() => { if (active) setInstallState('error'); });
    return () => { active = false; };
  }, [kind, workspaceId, reload]);

  async function submit(values: AgentFields) {
    if (submitting.current) return;
    if (kind === 'external') {
      if (!canRegisterExternal) return;
      const params = new URLSearchParams({ workspace: workspaceId, create: '1', name: values.name.trim() });
      history.push('/system-config/agent-adapters?' + params.toString());
      return;
    }
    const template = templates.find(item => item.templateId === values.templateId);
    if (values.templateId && !template) {
      setError('请选择可用的角色模板');
      return;
    }
    // Keep the provider and model as two identifiers. Model IDs may themselves contain slashes.
    if (kind === 'cli' && !selectedInstall) {
      setError('请选择当前工作区已授权的 CLI 安装');
      return;
    }
    const group = kind === 'builtin' ? groups.find(item => item.models.some(model => model.routeKey === values.model)) : undefined;
    const model = group?.models.find(item => item.routeKey === values.model);
    if (kind === 'builtin' && values.model && !model) {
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
        cliInstallationId: kind === 'cli' ? selectedInstall?.installationId : undefined,
        preferredProviderId: group?.providerId, preferredModelId: model?.modelId,
        maxRounds: kind === 'builtin' ? values.maxRounds : undefined,
        maxToolCallsTotal: kind === 'builtin' ? values.maxToolCallsTotal : undefined,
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
        disabled={kind === 'cli' && (installState !== 'ready' || !selectedInstall)}>
        {kind === 'external' ? '配置接入凭据' : '创建并进入对话'}
      </Button></Space>}>
    <Form form={form} layout="vertical" disabled={saving} onFinish={submit}>
      <Form.Item label="执行方式">
        <Select aria-label="执行方式" value={kind} onChange={value => { setKind(value); setError(''); }}
          options={[
            { value: 'builtin', label: '内置智能体' },
            { value: 'cli', label: '已授权的 CLI 安装' },
            ...(canRegisterExternal ? [{ value: 'external', label: '外部 Agent 工具' }] : []),
          ]} />
      </Form.Item>
      {kind === 'cli' && <>
        <Form.Item name="installationId" label="CLI 安装" rules={[{ required: true, message: '请选择 CLI 安装' }]}>
          <Select loading={installState === 'loading'} placeholder="选择当前工作区的安装"
            options={installs.map(i => ({ value: i.installationId, label: i.name }))} />
        </Form.Item>
        {installState === 'error' && <Alert type="error" message="CLI 安装加载失败"
          action={<Button size="small" onClick={() => setReload(n => n + 1)}>重试</Button>} />}
        {installState === 'ready' && installs.length === 0 && <p>当前账号在这个工作区没有已授权的 CLI 安装。</p>}
        {selectedInstall && <p>按需启动，每条消息独立执行。{selectedInstall.tools.length > 0
          ? '可申请使用的工具：' + selectedInstall.tools.join('、') : '当前安装未授权 Studio 工具。'}</p>}
      </>}
      {kind !== 'external' && <>
        <Form.Item name="templateId" label="角色模板">
          <Select allowClear loading={loadingTemplates} placeholder="使用默认角色"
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
        {kind === 'builtin' && <Form.Item label="对话模型" name="model">
          <Select allowClear showSearch loading={loading} optionFilterProp="label" placeholder="使用模板或系统默认模型"
            options={groups.map(g => ({ label: g.providerName, options: g.models.map(m => ({ value: m.routeKey, label: m.displayName })) }))} />
        </Form.Item>}
        {kind === 'builtin' && <details><summary>高级设置</summary>
          <Form.Item label="每次执行的最大轮数" name="maxRounds" rules={[{ type: 'integer', min: 1 }]}>
            <InputNumber min={1} precision={0} placeholder="沿用默认值" />
          </Form.Item>
          <Form.Item label="每次执行的最大工具调用数" name="maxToolCallsTotal" rules={[{ type: 'integer', min: 1 }]}>
            <InputNumber min={1} precision={0} placeholder="沿用默认值" />
          </Form.Item>
        </details>}
      </>}
      {error && <Alert type="error" showIcon message={error} />}
    </Form>
  </Drawer>;
}
