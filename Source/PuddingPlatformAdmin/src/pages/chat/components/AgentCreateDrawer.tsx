import { errorContent } from '@/components/RecoveryMessage';
import { ReloadOutlined } from '@ant-design/icons';
import { useAccess } from '@umijs/max';
import { Alert, Button, ConfigProvider, Drawer, Form, Input, InputNumber, Segmented, Select, Space, Spin, Tag, Typography, theme } from 'antd';
import React, { useEffect, useRef, useState } from 'react';
import { useChatModelCatalog } from '@/hooks/useChatModelCatalog';
import {
  createWorkspaceAgent, discoverCliTools, getWorkspace, listCapabilities, listCliSourceModels,
  listGlobalAgentTemplates,
  type CapabilityDto, type CliToolOption, type GlobalAgentTemplateDto, type WorkspaceAgentDto,
} from '@/services/platform/api';
import { isManagementCapability } from '@/services/platform/managementGrant';
import { saveAgentAccessLevel } from '../client/agentChatApi';
import type { PermissionMode } from '../types/chatStateTypes';
import AgentQuickPermissionsSection, { getDefaultCoreCapabilityIds } from './AgentQuickPermissionsSection';
import { agentSource } from './agentSource';
import CliModelField from './CliModelField';

interface Props {
  workspaceId: string;
  initialKind?: 'builtin' | 'cli';
  onClose: () => void;
  onCreated: (agent: WorkspaceAgentDto) => void;
}

interface AgentFields {
  name: string;
  description?: string;
  templateId?: string;
  model?: string;
  cliModel?: string;
  webChatTrustMode?: 'verified' | 'restricted';
  maxRounds?: number;
  maxToolCallsTotal?: number;
}

function available(tool: CliToolOption) {
  return tool.supported && (tool.installations.length > 0 || (tool.installed && tool.canEnable));
}

function status(tool: CliToolOption) {
  if (!tool.supported) return tool.installed ? '已安装 · 接入待办' : '未检测到 · 接入待办';
  if (tool.installations.length) return '此工作区已启用';
  if (!tool.installed) return '未检测到';
  return tool.canEnable ? '本机已安装 · 创建时启用' : '已安装 · 需管理员开通';
}

export default function AgentCreateDrawer({ workspaceId, initialKind = 'builtin', onClose, onCreated }: Props) {
  const [kind, setKind] = useState(initialKind);
  const [form] = Form.useForm<AgentFields>();
  const { token } = theme.useToken();
  const access = useAccess();
  const canAdmin = Boolean(access?.canAdmin);
  const defaultWebChatTrustMode: 'verified' | 'restricted' = canAdmin ? 'verified' : 'restricted';
  const watchedTrustMode = Form.useWatch('webChatTrustMode', form) ?? defaultWebChatTrustMode;
  const [templates, setTemplates] = useState<GlobalAgentTemplateDto[]>([]);
  const [templateError, setTemplateError] = useState(false);
  const [loadingTemplates, setLoadingTemplates] = useState(true);
  const [templateReload, setTemplateReload] = useState(0);
  const [scan, setScan] = useState(0);
  const [tools, setTools] = useState<CliToolOption[]>([]);
  const [scanState, setScanState] = useState<'loading' | 'ready' | 'error'>('loading');
  const [driver, setDriver] = useState('');
  const [installId, setInstallId] = useState<string>();
  const tool = tools.find(t => t.driver === driver);
  const enabled = tool?.installations.find(i => i.installationId === installId);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState('');
  const [capabilities, setCapabilities] = useState<CapabilityDto[]>([]);
  const [loadingCapabilities, setLoadingCapabilities] = useState(false);
  const [selectedCapabilityIds, setSelectedCapabilityIds] = useState<string[]>([]);
  const [capabilitiesEdited, setCapabilitiesEdited] = useState(false);
  const [permissionMode, setPermissionMode] = useState<PermissionMode>('auto');
  const [delegationMode, setDelegationMode] = useState<'text' | 'read' | 'native'>('native');
  const submitting = useRef(false);
  const edited = useRef({ name: false, description: false });
  const mounted = useRef(false);
  /** 只读展示：新建的智能体继承所属工作区的项目基路径（不新增必填项，加载失败则静默隐藏） */
  const [inheritedRoot, setInheritedRoot] = useState<{ path: string; custom: boolean } | null>(null);
  const { groups, loading } = useChatModelCatalog(kind === 'builtin');

  useEffect(() => {
    mounted.current = true;
    return () => { mounted.current = false; };
  }, []);
  useEffect(() => {
    let active = true;
    setInheritedRoot(null);
    Promise.resolve()
      .then(() => getWorkspace(workspaceId))
      .then(ws => {
        if (!active) return;
        const custom = ws.projectBasePath?.trim();
        const path = custom || ws.effectiveWorkspaceRoot?.trim();
        setInheritedRoot(path ? { path, custom: Boolean(custom) } : null);
      })
      .catch(() => { /* 工作目录仅为展示信息，失败不影响创建 */ });
    return () => { active = false; };
  }, [workspaceId]);
  useEffect(() => {
    if (!canAdmin && form.getFieldValue('webChatTrustMode') === 'verified') {
      form.setFieldValue('webChatTrustMode', 'restricted');
    }
  }, [canAdmin, form]);
  useEffect(() => {
    let active = true;
    setLoadingTemplates(true);
    setTemplateError(false);
    listGlobalAgentTemplates(true)
      .then(items => { if (active) setTemplates(items.filter(t => t.isEnabled)); })
      .catch(() => { if (active) setTemplateError(true); })
      .finally(() => { if (active) setLoadingTemplates(false); });
    return () => { active = false; };
  }, [templateReload]);
  useEffect(() => {
    if (kind !== 'builtin' || typeof listCapabilities !== 'function') return;
    let active = true;
    setLoadingCapabilities(true);
    listCapabilities(true)
      .then(items => {
        if (!active) return;
        const list = Array.isArray(items) ? items : [];
        setCapabilities(list);
        if (!capabilitiesEdited) {
          const currentTemplateId = form.getFieldValue('templateId');
          const tpl = templates.find(t => t.templateId === currentTemplateId);
          setSelectedCapabilityIds(
            tpl?.selectedCapabilityIds?.length
              ? tpl.selectedCapabilityIds.filter((id) => !isManagementCapability(id))
              : getDefaultCoreCapabilityIds(list),
          );
        }
      })
      .catch(() => { if (active) setCapabilities([]); })
      .finally(() => { if (active) setLoadingCapabilities(false); });
    return () => { active = false; };
  }, [kind]);
  useEffect(() => {
    if (kind !== 'cli') return;
    let active = true;
    setScanState('loading');
    setTools([]);
    discoverCliTools(workspaceId)
      .then(items => { if (active) { setTools(items); setScanState('ready'); } })
      .catch(() => { if (active) setScanState('error'); });
    return () => { active = false; };
  }, [workspaceId, kind, scan]);

  function fillDefaults(next?: CliToolOption, templateId = form.getFieldValue('templateId')) {
    if (!edited.current.name) form.setFieldValue('name', next ? next.name + ' 助手' : '');
    const tpl = templates.find(t => t.templateId === templateId);
    if (!edited.current.description) form.setFieldValue('description',
      tpl?.description ?? (next ? '通过本机 ' + next.name + ' 协助完成任务' : ''));
    if (!capabilitiesEdited && capabilities.length > 0) {
      setSelectedCapabilityIds(
        tpl?.selectedCapabilityIds?.length
          ? tpl.selectedCapabilityIds.filter((id) => !isManagementCapability(id))
          : getDefaultCoreCapabilityIds(capabilities),
      );
    }
  }
  function selectTool(next: CliToolOption) {
    setDriver(next.driver);
    setInstallId(next.installations[0]?.installationId);
    form.setFieldValue('cliModel', '');
    fillDefaults(next);
    setError('');
  }
  async function submit(values: AgentFields) {
    if (submitting.current) return;
    const template = templates.find(t => t.templateId === values.templateId);
    if (values.templateId && !template) { setError('请选择可用的角色模板'); return; }
    const cli = kind === 'cli';
    if (cli && (!tool || !available(tool) || (tool.installations.length > 0 && !enabled))) {
      setError('请重新选择要使用的工具'); return;
    }
    const group = !cli && values.model ? groups.find(g => g.models.some(m => m.routeKey === values.model)) : undefined;
    const model = group?.models.find(m => m.routeKey === values.model);
    if (!cli && values.model && !model) { setError('所选模型已不可用，请重新选择'); return; }
    submitting.current = true;
    setSaving(true);
    setError('');
    let created: WorkspaceAgentDto;
    try {
      created = await createWorkspaceAgent(workspaceId, {
        name: values.name.trim(), description: values.description?.trim(),
        sourceTemplateId: template ? 'global:' + template.templateId : undefined,
        cliInstallationId: cli ? enabled?.installationId : undefined,
        localCliDriver: cli && !enabled ? tool?.driver : undefined,
        cliModelId: cli && values.cliModel?.trim() ? values.cliModel.trim() : undefined,
        cliAllowDelegationReadOnly: cli ? delegationMode === 'read' : undefined,
        cliAllowDelegationNativeTools: cli ? delegationMode === 'native' : undefined,
        selectedCapabilityIds: !cli && (capabilitiesEdited || capabilities.length > 0) ? selectedCapabilityIds : undefined,
        preferredProviderId: group?.providerId, preferredModelId: model?.modelId,
        maxRounds: cli ? undefined : values.maxRounds, maxToolCallsTotal: cli ? undefined : values.maxToolCallsTotal,
        webChatTrustMode: canAdmin ? (values.webChatTrustMode ?? 'verified') : 'restricted',
        isEnabled: true,
      });
      if (permissionMode !== 'auto' && created?.agentId) {
        await saveAgentAccessLevel(workspaceId, created.agentId, permissionMode).catch(() => false);
      }
    } catch (err) {
      const response = (err as { response?: { data?: { message?: string } } } | null)?.response;
      if (mounted.current) setError(response?.data?.message || (err instanceof Error ? err.message : '创建失败，请重试'));
      return;
    } finally {
      submitting.current = false;
      if (mounted.current) setSaving(false);
    }
    if (mounted.current) onCreated(created);
  }

  return <ConfigProvider theme={{ components: {
    Segmented: { itemSelectedBg: 'var(--pudding-chat-accent-soft)', itemSelectedColor: 'var(--pudding-chat-text)' },
    Select: { optionSelectedBg: 'var(--pudding-chat-accent-soft)', optionSelectedColor: 'var(--pudding-chat-text)' },
  } }}>
    <Drawer title="新建智能体" open width="min(480px, 100vw)" onClose={() => { if (!submitting.current) onClose(); }}
      footer={<Space><Button onClick={onClose} disabled={saving}>取消</Button>
        <Button type="primary" loading={saving} onClick={() => form.submit()}
          disabled={kind === 'cli' && (scanState !== 'ready' || !tool || !available(tool))}>创建并开始对话</Button></Space>}>
      <Form form={form} layout="vertical" disabled={saving} initialValues={{ cliModel: '', webChatTrustMode: defaultWebChatTrustMode }} onFinish={submit}>
        <Form.Item label="选择智能体来源">
          <Segmented block aria-label="选择智能体来源" disabled={saving} value={kind}
            options={[{ value: 'builtin', label: '内置大模型' }, { value: 'cli', label: '本机 CLI 工具' }]}
            onChange={value => { setKind(value as typeof kind); setDriver(''); setInstallId(undefined); form.setFieldValue('cliModel', ''); fillDefaults(); setError(''); }} />
        </Form.Item>
        {kind === 'cli' && <section aria-label="本机工具" style={{ marginBottom: 20 }}>
          <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
            <strong>本机工具</strong><Button type="text" icon={<ReloadOutlined />} disabled={scanState === 'loading'}
              onClick={() => setScan(n => n + 1)}>重新扫描</Button>
          </div>
          {scanState === 'loading' && <Spin size="small" aria-label="正在扫描本机工具" />}
          {scanState === 'error' && <Alert type="error" showIcon message="没能扫描到本机工具，请点右上角「重新扫描」再试一次。" />}
          {scanState === 'ready' && <div style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(164px, 1fr))', gap: 8 }}>
            {tools.map(t => {
              const { Icon } = agentSource(t.driver);
              const active = driver === t.driver;
              return <Button key={t.driver} disabled={!available(t) || saving} aria-pressed={active}
                onClick={() => selectTool(t)} style={{ height: 'auto', padding: 12, justifyContent: 'flex-start',
                  textAlign: 'left', ...(active ? { background: 'var(--pudding-chat-accent-soft)', color: 'var(--pudding-chat-text)', borderColor: 'var(--pudding-chat-accent)' } : {}) }}>
                <span><Icon /> <strong>{t.name}</strong>{t.version && <small> · {t.version}</small>}
                  <br/><Tag bordered={false} style={{ marginTop: 6 }}>{status(t)}</Tag></span>
              </Button>;
            })}
          </div>}
          {scanState === 'ready' && !tools.some(available) && <Alert type="info" showIcon style={{ marginTop: 8 }}
            message="还没有可用的本机工具。安装 DSH、Codex 或反重力后，点上方「重新扫描」即可。" />}
          {tool && <div style={{ marginTop: 10, color: token.colorTextSecondary }}>使用本机 {tool.name} 原生工具，受下方运行权限档位与安全边界保护。</div>}
          {tool && tool.installations.length > 1 && <Select aria-label="选择已启用的安装" value={installId}
            onChange={nextId => { setInstallId(nextId); form.setFieldValue('cliModel', ''); }}
            options={tool.installations.map(i => ({ value: i.installationId, label: i.name }))} />}
        </section>}
        {inheritedRoot && <Form.Item label="工作目录"
          extra={inheritedRoot.custom ? '继承自工作区的项目基路径，如需修改请到工作区设置。' : '工作区未设置项目基路径，使用系统默认目录。'}>
          <Typography.Text code aria-label="继承的工作目录" style={{ wordBreak: 'break-all' }}>{inheritedRoot.path}</Typography.Text>
        </Form.Item>}
        <Form.Item label="名称" name="name" rules={[{ required: true, whitespace: true, message: '请输入名称' }]}>
          <Input maxLength={100} placeholder="智能体名称" onChange={() => { edited.current.name = true; }} />
        </Form.Item>
        <Form.Item name="templateId" label="角色模板">
          <Select allowClear loading={loadingTemplates} placeholder="使用默认角色"
            options={templates.map(t => ({ value: t.templateId, label: t.name }))}
            onChange={id => fillDefaults(tool, id ?? '')} />
        </Form.Item>
        {templateError && <Alert type="error" message="角色模板加载失败" action={<Button size="small" onClick={() => setTemplateReload(n => n + 1)}>重试</Button>} />}
        {kind === 'builtin' && <Form.Item label="对话模型" name="model">
          <Select allowClear showSearch loading={loading} optionFilterProp="label" placeholder="使用模板或系统默认模型"
            options={groups.map(g => ({ label: g.providerName, options: g.models.map(m => ({ value: m.routeKey, label: m.displayName })) }))} />
        </Form.Item>}
        {kind === 'cli' && tool && available(tool) && (
          <CliModelField
            fieldName="cliModel"
            sourceLabel={agentSource(tool.driver, enabled?.installationId).label}
            loadKey={`source:${workspaceId}:${enabled?.installationId ?? ''}:${tool.driver}`}
            extraHint="留空将跟随本机工具默认模型；Claude Sonnet 5.5 优先推荐。"
            fetchModels={(signal, opts) =>
              listCliSourceModels(
                workspaceId,
                enabled ? { installationId: enabled.installationId, driver: tool.driver } : { driver: tool.driver },
                signal,
                opts,
              )
            }
          />
        )}
        <Form.Item
          label="Chat 页面渠道信任"
          name="webChatTrustMode"
          extra={
            canAdmin ? (
              watchedTrustMode === 'verified' ? (
                <span>
                  已登录且拥有此工作区写权限的用户在 Chat 页面与该智能体对话时，可调用其已授权的开发工具（仍按原审批策略处理）。
                  <strong style={{ color: token.colorWarningText }}> 风险提示：</strong>
                  仅对可信工作区开启；飞书、钉钉等外部渠道仍默认受限。
                </span>
              ) : (
                <span>
                  受限模式下，智能体无法在对话中搜索工具、操作文件或运行命令。可前往「工作区 → 渠道管理 → 渠道信任 → Chat 页面」调整权限。飞书、钉钉等外部渠道默认受限。
                </span>
              )
            ) : (
              <span>
                仅管理员可在创建时开启 Chat 页面渠道信任；当前将以「受限」创建（Chat 页面工具调用会被拒绝），
                创建后可联系管理员在「工作区 → 渠道管理 → 渠道信任 → Chat 页面」开启。
              </span>
            )
          }
        >
          <Select
            disabled={!canAdmin || saving}
            options={[
              { value: 'verified', label: '信任已登录且可写此工作区的用户' },
              { value: 'restricted', label: '受限' },
            ]}
          />
        </Form.Item>
        <AgentQuickPermissionsSection
          kind={kind}
          permissionMode={permissionMode}
          onPermissionModeChange={setPermissionMode}
          disabled={saving}
          capabilities={capabilities}
          loadingCapabilities={loadingCapabilities}
          selectedCapabilityIds={selectedCapabilityIds}
          onSelectedCapabilityIdsChange={(ids) => {
            setCapabilitiesEdited(true);
            setSelectedCapabilityIds(ids);
          }}
          delegationMode={delegationMode}
          onDelegationModeChange={setDelegationMode}
        />
        <details><summary>更多设置</summary>
          <Form.Item label="职责描述" name="description">
            <Input.TextArea onChange={() => { edited.current.description = true; }} autoSize={{ minRows: 2, maxRows: 4 }} />
          </Form.Item>
          {kind === 'builtin' && <>
            <Form.Item label="每次执行的最大轮数" name="maxRounds" rules={[{ type: 'integer', min: 1 }]}>
              <InputNumber min={1} precision={0} placeholder="沿用默认值" />
            </Form.Item>
            <Form.Item label="每次执行的最大工具调用数" name="maxToolCallsTotal" rules={[{ type: 'integer', min: 1 }]}>
              <InputNumber min={1} precision={0} placeholder="沿用默认值" />
            </Form.Item>
          </>}
        </details>
        {error && <Alert type="error" showIcon message={errorContent(error)} />}
      </Form>
    </Drawer>
  </ConfigProvider>;
}
