import { ResponsiveDrawer as Drawer } from '@/components/ResponsiveOverlay';
import { errorContent } from '@/components/RecoveryMessage';
import { McpBindingCreatePanel } from '@/components/QuickSettings/McpBindingConfigPanel';
import { WorkNodeSelect, type WorkNodeLoadedInfo } from '@/components/WorkNodeSelect';
import { LOCAL_NODE_VALUE } from '@/services/platform/distributedNodesApi';
import { ReloadOutlined } from '@ant-design/icons';
import { useAccess } from '@umijs/max';
import { Alert, Button, ConfigProvider, Form, Input, InputNumber, Radio, Segmented, Select, Space, Spin, Tag, Typography, theme } from 'antd';
import React, { useEffect, useRef, useState } from 'react';
import { useChatModelCatalog } from '@/hooks/useChatModelCatalog';
import {
  createWorkspaceAgent, discoverCliTools, getWorkspace, listCapabilities, listCliSourceModels,
  listGlobalAgentTemplates,
  type CapabilityDto, type CliToolOption, type GlobalAgentTemplateDto, type WorkspaceAgentDto,
} from '@/services/platform/api';
import { saveAgentAccessLevel } from '../client/agentChatApi';
import { CREATE_SCENES, resolveCreatePermissions, type AgentSourceKind, type CreatePermissions, type CreateScene } from './agentCreatePresets';
import AgentQuickPermissionsSection from './AgentQuickPermissionsSection';
import { agentSource } from './agentSource';
import CliModelField from './CliModelField';

export type AgentCreateSourceKind = AgentSourceKind | 'mcp';

interface Props {
  workspaceId: string;
  initialKind?: AgentCreateSourceKind;
  onClose: () => void;
  onCreated: (agent: WorkspaceAgentDto) => void;
}

interface AgentFields {
  name: string;
  nodeBinding?: string;
  description?: string;
  templateId?: string;
  model?: string;
  cliModel?: string;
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
  const [kind, setKind] = useState<AgentCreateSourceKind>(initialKind);
  const presetKind: AgentSourceKind = kind === 'cli' ? 'cli' : 'builtin';
  const [form] = Form.useForm<AgentFields>();
  const { token } = theme.useToken();
  const access = useAccess();
  const canAdmin = Boolean(access?.canAdmin);
  const templateId = Form.useWatch('templateId', form);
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
  const [capabilities, setCapabilities] = useState<CapabilityDto[] | null>(null);
  const [scene, setScene] = useState<CreateScene>('assist');
  const [overrides, setOverrides] = useState<Partial<CreatePermissions>>({});
  const [pendingAccess, setPendingAccess] = useState<WorkspaceAgentDto>();
  const templateIds = templates.find(t => t.templateId === templateId)?.selectedCapabilityIds;
  const custom = Object.keys(overrides).length > 0;
  const { webChatTrustMode, permissionMode, selectedCapabilityIds, delegationMode, taskExecutionMode } =
    resolveCreatePermissions(scene, presetKind, canAdmin, capabilities ?? [], templateIds, overrides);
  const restricted = webChatTrustMode === 'restricted';
  const wantsTools = scene !== 'chat' || !restricted ||
    (kind === 'cli' ? delegationMode !== 'text' : selectedCapabilityIds.length > 0);
  const needsCatalog = kind === 'builtin' && wantsTools && !capabilities?.length;
  const submitDisabled = needsCatalog || (kind === 'cli' && (scanState !== 'ready' || !tool || !available(tool)));
  const submitting = useRef(false);
  const edited = useRef({ name: false, description: false, nodeBinding: false });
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
    if (kind !== 'builtin' || capabilities !== null) return;
    let active = true;
    listCapabilities(true)
      .then(items => { if (active) setCapabilities(Array.isArray(items) ? items : []); })
      .catch(() => { if (active) setCapabilities([]); });
    return () => { active = false; };
  }, [kind, capabilities]);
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
  }

  function applyScene(next: CreateScene) {
    setScene(next);
    setOverrides({});
  }

  function changeSource(value: AgentCreateSourceKind) {
    setKind(value);
    setOverrides({});
    setDriver('');
    setInstallId(undefined);
    form.setFieldValue('cliModel', '');
    fillDefaults();
    setError('');
  }

  function selectTool(next: CliToolOption) {
    setDriver(next.driver);
    setInstallId(next.installations[0]?.installationId);
    form.setFieldValue('cliModel', '');
    fillDefaults(next);
    setError('');
  }
  function handleNodesLoaded(info: WorkNodeLoadedInfo) {
    if (!edited.current.nodeBinding) {
      form.setFieldValue('nodeBinding', info.recommendedNode);
    }
  }

  async function submit(values: AgentFields) {
    if (submitting.current || submitDisabled || pendingAccess) return;
    if (!values.nodeBinding) {
      setError('请选择工作节点');
      return;
    }
    const template = templates.find(t => t.templateId === values.templateId);
    if (values.templateId && !template) { setError('请在高级设置中重新选择角色模板'); return; }
    const cli = kind === 'cli';
    if (cli && (!tool || !available(tool) || (tool.installations.length > 0 && !enabled))) {
      setError('请重新选择要使用的工具'); return;
    }
    const group = !cli && values.model ? groups.find(g => g.models.some(m => m.routeKey === values.model)) : undefined;
    const model = group?.models.find(m => m.routeKey === values.model);
    if (!cli && values.model && !model) { setError('所选模型已不可用，请在高级设置中重新选择'); return; }
    submitting.current = true;
    setSaving(true);
    setError('');
    let created: WorkspaceAgentDto;
    try {
      created = await createWorkspaceAgent(workspaceId, {
        name: values.name.trim(), description: values.description?.trim(),
        nodeBinding: values.nodeBinding,
        sourceTemplateId: template ? 'global:' + template.templateId : undefined,
        cliInstallationId: cli ? enabled?.installationId : undefined,
        localCliDriver: cli && !enabled ? tool?.driver : undefined,
        cliModelId: cli && values.cliModel?.trim() ? values.cliModel.trim() : undefined,
        cliAllowDelegationReadOnly: cli ? delegationMode === 'read' : undefined,
        cliAllowDelegationNativeTools: cli ? delegationMode === 'native' : undefined,
        cliTaskExecutionMode: cli ? taskExecutionMode : undefined,
        selectedCapabilityIds: cli ? undefined : selectedCapabilityIds,
        preferredProviderId: group?.providerId, preferredModelId: model?.modelId,
        maxRounds: cli ? undefined : values.maxRounds, maxToolCallsTotal: cli ? undefined : values.maxToolCallsTotal,
        webChatTrustMode,
        isEnabled: true,
      });
      const saved = permissionMode === 'auto' ||
        await saveAgentAccessLevel(workspaceId, created.agentId, permissionMode).catch(() => false);
      if (!saved) {
        if (mounted.current) setPendingAccess(created);
        return;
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

  // 智能体已创建，重试时仅写入权限，避免重复创建。
  if (pendingAccess) {
    const finish = () => onCreated(pendingAccess);
    const retryAccess = async () => {
      if (submitting.current || !canAdmin) return;
      submitting.current = true;
      setSaving(true);
      const saved = await saveAgentAccessLevel(workspaceId, pendingAccess.agentId, permissionMode).catch(() => false);
      submitting.current = false;
      if (!mounted.current) return;
      setSaving(false);
      if (saved) finish();
      else setError('仍无法确认权限，请重试或进入对话后检查运行权限。');
    };
    return <Drawer title="智能体已创建" open width="min(480px, 100vw)" onClose={() => { if (!submitting.current) finish(); }}>
      <Alert type="warning" showIcon message="未能确认完全访问权限"
        description={error ? errorContent(error) : '无需重新创建。可以重试保存权限，或进入对话后检查运行权限。'} />
      <Space wrap style={{ marginTop: 16 }}>
        {canAdmin && <Button type="primary" loading={saving} onClick={retryAccess}>重试保存权限</Button>}
        <Button disabled={saving} onClick={finish}>进入对话</Button>
      </Space>
    </Drawer>;
  }

  return <ConfigProvider theme={{ components: {
    Segmented: { itemSelectedBg: 'var(--pudding-chat-accent-soft)', itemSelectedColor: 'var(--pudding-chat-text)' },
    Select: { optionSelectedBg: 'var(--pudding-chat-accent-soft)', optionSelectedColor: 'var(--pudding-chat-text)' },
  } }}>
    <Drawer title="新建智能体" open width={kind === 'mcp' ? 'min(560px, 100vw)' : 'min(480px, 100vw)'} onClose={() => { if (!submitting.current) onClose(); }}
      footer={kind === 'mcp' ? null : <Space wrap><Button onClick={onClose} disabled={saving}>取消</Button>
        <Button type="primary" loading={saving} onClick={() => form.submit()}
          disabled={submitDisabled}>{restricted && wantsTools ? '创建受限助手并开始对话' : '创建并开始对话'}</Button></Space>}>
      <div style={{ marginBottom: 16 }}>
        <div style={{ marginBottom: 8, fontSize: 14 }}>选择智能体来源</div>
        <Segmented block aria-label="选择智能体来源" disabled={saving} value={kind}
          options={[
            { value: 'builtin', label: '内置大模型' },
            { value: 'cli', label: '本机 CLI 工具' },
            { value: 'mcp', label: 'MCP / 外部接入' },
          ]}
          onChange={(val) => changeSource(val as AgentCreateSourceKind)} />
      </div>
      {kind === 'mcp' ? (
        <McpBindingCreatePanel
          workspaceId={workspaceId}
          onCancel={onClose}
          onDone={onClose}
        />
      ) : (
      <Form form={form} layout="vertical" disabled={saving} initialValues={{ cliModel: '', nodeBinding: LOCAL_NODE_VALUE }} onFinish={submit}>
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
          {tool && tool.installations.length > 1 && <Select aria-label="选择已启用的安装" value={installId}
            onChange={nextId => { setInstallId(nextId); form.setFieldValue('cliModel', ''); }}
            options={tool.installations.map(i => ({ value: i.installationId, label: i.name }))} />}
        </section>}
        <Form.Item label="名称" name="name" style={{ marginBottom: 16 }} rules={[{ required: true, whitespace: true, message: '请输入名称' }]}>
          <Input maxLength={100} placeholder="智能体名称" onChange={() => { edited.current.name = true; }} />
        </Form.Item>
        <Form.Item
          label="工作节点"
          name="nodeBinding"
          style={{ marginBottom: 16 }}
          rules={[{ required: true, message: '请选择工作节点' }]}
        >
          <WorkNodeSelect
            workspaceId={workspaceId}
            canAdmin={canAdmin}
            mode="create"
            cliDriver={kind === 'cli' ? tool?.driver : undefined}
            disabled={saving}
            onChange={() => {
              edited.current.nodeBinding = true;
            }}
            onLoaded={handleNodesLoaded}
          />
        </Form.Item>
        <Form.Item label="使用场景" style={{ marginBottom: 12 }}>
          <Radio.Group aria-label="使用场景" value={custom ? null : scene}
            onChange={e => applyScene(e.target.value)}>
            <Space direction="vertical" size={12}>
              {Object.entries(CREATE_SCENES).map(([id, item]) => (
                <Radio key={id} value={id} style={{ marginInlineEnd: 0 }}>
                  <strong>{item.title}</strong>
                  <div style={{ color: token.colorTextSecondary, fontSize: 13 }}>{item[presetKind]}</div>
                </Radio>
              ))}
            </Space>
          </Radio.Group>
        </Form.Item>
        {kind === 'cli' && scene === 'chat' && !custom && (
          <Button type="link" style={{ padding: 0, marginBottom: 8 }} onClick={() => changeSource('builtin')}>
            改用内置大模型，关闭开发工具
          </Button>
        )}
        {custom && <p role="status">已手动调整权限。重新选择场景可恢复预设。</p>}
        {kind === 'builtin' && !!templateIds?.length && !overrides.selectedCapabilityIds && (
          <p role="status">仅启用角色模板和场景都允许的工具。可在高级设置中调整。</p>
        )}
        {needsCatalog && (capabilities === null ? <p role="status">正在读取可用工具…</p> :
          <Alert type="error" showIcon message="没有读到可用工具"
            description="请重新加载，或选择「只聊不动手」继续创建。"
            action={<Button size="small" onClick={() => setCapabilities(null)}>重新加载</Button>} />)}
        {restricted && wantsTools ? (
          <Alert type="warning" showIcon message="将创建受限助手" style={{ padding: 12 }}
            description={<>
              <div>在 Chat 页面只能聊天，无法搜索工具、读写文件或运行命令。</div>
              {kind === 'cli' && <div>本机工具的原生操作与同伴委派仍按各自设置执行。</div>}
              <div>{canAdmin ? '可在高级设置中开启信任，或创建后' : '创建后请联系管理员'}
                到「工作区 → 渠道管理 → 渠道信任 → Chat 页面」选择该智能体并开启信任。</div>
              {!canAdmin && kind === 'builtin' && scene === 'develop' &&
                <div>当前只能使用自动审批。完全访问也需要管理员单独开启。</div>}
              <Button size="small" style={{ marginTop: 8 }} onClick={() => applyScene('chat')}>
                改为只聊不动手
              </Button>
            </>}
          />
        ) : !restricted && (
          <Typography.Paragraph style={{ fontSize: 13, color: token.colorTextSecondary }}>
            <strong>风险提示</strong>
            {' · '}已登录且能写入工作区的用户可在 Chat 页面调用授权工具。外部渠道仍默认受限。
          </Typography.Paragraph>
        )}
        {kind === 'builtin' && !needsCatalog && wantsTools && !selectedCapabilityIds.length && (
          <Alert type="warning" showIcon message="当前未选中任何开发工具"
            description="请在高级设置中勾选工具，或改选「只聊不动手」。" />
        )}
        <details style={{ marginTop: 16 }}>
          <summary style={{ cursor: 'pointer', marginBottom: 12 }}>高级设置</summary>
          <Form.Item label="Chat 页面渠道信任" extra={!canAdmin && '仅管理员可开启信任或授予完全访问。'}>
            <Select
              aria-label="Chat 页面渠道信任"
              disabled={!canAdmin || saving}
              value={webChatTrustMode}
              onChange={value => setOverrides({ ...overrides, webChatTrustMode: value })}
              options={[
                { value: 'verified', label: '信任已登录且可写此工作区的用户' },
                { value: 'restricted', label: '受限' },
              ]}
            />
          </Form.Item>
          <AgentQuickPermissionsSection
            kind={presetKind}
            permissionMode={permissionMode}
            permissionModeDisabled={!canAdmin}
            onPermissionModeChange={value => setOverrides({ ...overrides, permissionMode: value })}
            disabled={saving}
            capabilities={capabilities ?? []}
            loadingCapabilities={capabilities === null}
            emptyCapabilitiesHint="没有读到可用工具。选择需要工具的场景后可重新加载。"
            selectedCapabilityIds={selectedCapabilityIds}
            onSelectedCapabilityIdsChange={ids => setOverrides({ ...overrides, selectedCapabilityIds: ids })}
            delegationMode={delegationMode}
            onDelegationModeChange={value => setOverrides({ ...overrides, delegationMode: value })}
            taskExecutionMode={taskExecutionMode}
            onTaskExecutionModeChange={value => setOverrides({ ...overrides, taskExecutionMode: value })}
          />
          {inheritedRoot && <Form.Item label="工作目录"
            extra={inheritedRoot.custom ? '继承自工作区的项目基路径，如需修改请到工作区设置。' : '工作区未设置项目基路径，使用系统默认目录。'}>
            <Typography.Text code aria-label="继承的工作目录" style={{ wordBreak: 'break-all' }}>{inheritedRoot.path}</Typography.Text>
          </Form.Item>}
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
      )}
    </Drawer>
  </ConfigProvider>;
}
