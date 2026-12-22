import { useAccess } from '@umijs/max';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import { createWorkspaceAgent, discoverCliTools, getWorkspace, listCapabilities, listCliSourceModels, listGlobalAgentTemplates } from '@/services/platform/api';
import { saveAgentAccessLevel } from '../client/agentChatApi';
import AgentCreateDrawer from './AgentCreateDrawer';

jest.mock('@umijs/max', () => ({
  useAccess: jest.fn(),
}));
jest.mock('@/services/platform/api', () => ({
  createWorkspaceAgent: jest.fn(),
  discoverCliTools: jest.fn(),
  getWorkspace: jest.fn(),
  listCliSourceModels: jest.fn(),
  listCapabilities: jest.fn(),
  listGlobalAgentTemplates: jest.fn(),
}));
jest.mock('../client/agentChatApi', () => ({
  saveAgentAccessLevel: jest.fn(),
}));
jest.mock('@/hooks/useChatModelCatalog', () => ({
  useChatModelCatalog: () => ({
    loading: false,
    groups: [{ providerId: 'gateway', providerName: 'Gateway',
      models: [{ modelId: 'vendor/chat', routeKey: 'gateway/vendor/chat', displayName: 'Chat 1' }] }],
  }),
}));

async function select(label: string, option: string) {
  fireEvent.mouseDown(screen.getByRole('combobox', { name: label }));
  fireEvent.click(await screen.findByText(option, { selector: '.ant-select-item-option-content' }));
}

function openAdvanced() {
  fireEvent.click(screen.getByText('高级设置'));
}

async function clickCreate(restricted = false) {
  const button = screen.getByRole('button', {
    name: restricted ? '创建受限助手并开始对话' : '创建并开始对话',
  }) as HTMLButtonElement;
  await waitFor(() => expect(button.disabled).toBe(false));
  fireEvent.click(button);
}

const created = { agentId: 'created-agent', name: '规划' };
beforeEach(() => {
  jest.clearAllMocks();
  (useAccess as jest.Mock).mockReturnValue({ canAdmin: true });
  (discoverCliTools as jest.Mock).mockResolvedValue([{ driver: 'dsh', name: 'DSH', installed: true, supported: true, canEnable: true, installations: [{ installationId: 'desk-1', name: '本机 DSH', driver: 'dsh', tools: [] }] }]);
  (listCliSourceModels as jest.Mock).mockResolvedValue({ 'deepseek-flash': 'DeepSeek V4.1 Flash', 'deepseek-v4-pro': 'DeepSeek V4 Pro' });
  (listGlobalAgentTemplates as jest.Mock).mockResolvedValue([
    { templateId: 'planner', name: '规划师', description: '拆解需求', isEnabled: true },
    { templateId: 'reviewer', name: '审查员', description: '审查结果', isEnabled: true },
  ]);
  (createWorkspaceAgent as jest.Mock).mockResolvedValue(created);
  (getWorkspace as jest.Mock).mockResolvedValue({ workspaceId: 'ws1', projectBasePath: null, effectiveWorkspaceRoot: null });
  (saveAgentAccessLevel as jest.Mock).mockResolvedValue(true);
  (listCapabilities as jest.Mock).mockResolvedValue([
    { id: 1, capabilityId: 'cap-read', name: '基础只读', toolName: 'read', requiresShellExecution: false, requiresFileWrite: false, requiresNetworkAccess: false, isEnabled: true, sortOrder: 1 },
    { id: 2, capabilityId: 'cap-write', name: '文件写入', toolName: 'write', requiresShellExecution: false, requiresFileWrite: true, requiresNetworkAccess: false, isEnabled: true, sortOrder: 2 },
    { capabilityId: 'cap-shell', requiresShellExecution: true, isEnabled: true },
    { capabilityId: 'cap-off', isEnabled: false },
    { capabilityId: 'CAP-MANAGE-AGENTS', isEnabled: true },
    { capabilityId: 'cap-manage-tasks', isEnabled: true },
    { id: 3, capabilityId: 'cap-net', name: '网络访问', toolName: 'net', requiresShellExecution: false, requiresFileWrite: false, requiresNetworkAccess: true, isEnabled: true, sortOrder: 3 },
  ]);
});

test('角色模板与模型在当前工作区创建，成功后交回服务端实例', async () => {
  const onCreated = jest.fn();
  render(<AgentCreateDrawer workspaceId="ws1" onClose={jest.fn()} onCreated={onCreated} />);
  openAdvanced();
  await select('角色模板', '规划师');
  expect((screen.getByLabelText('职责描述') as HTMLTextAreaElement).value).toBe('拆解需求');
  fireEvent.change(screen.getByLabelText('名称'), { target: { value: '  规划  ' } });
  await select('对话模型', 'Chat 1');
  await clickCreate();
  await waitFor(() => expect(onCreated).toHaveBeenCalledWith(created));
  expect(createWorkspaceAgent).toHaveBeenCalledTimes(1);
  expect(createWorkspaceAgent).toHaveBeenCalledWith('ws1', expect.objectContaining({
    name: '规划', description: '拆解需求', sourceTemplateId: 'global:planner',
    preferredProviderId: 'gateway', preferredModelId: 'vendor/chat',
  }));
});

test('内置创建保留失败的输入，可以沿用默认模型重试', async () => {
  (createWorkspaceAgent as jest.Mock).mockRejectedValueOnce(new Error('工作区暂不可用'));
  const onCreated = jest.fn();
  render(<AgentCreateDrawer workspaceId="ws2" onClose={jest.fn()} onCreated={onCreated} />);
  openAdvanced();
  fireEvent.change(screen.getByLabelText('名称'), { target: { value: '助手' } });
  fireEvent.change(screen.getByLabelText('职责描述'), { target: { value: '按周复核' } });
  await clickCreate();
  await screen.findByText('工作区暂不可用');
  expect(onCreated).not.toHaveBeenCalled();
  await clickCreate();
  await waitFor(() => expect(onCreated).toHaveBeenCalledTimes(1));
  expect(createWorkspaceAgent).toHaveBeenLastCalledWith('ws2', expect.objectContaining({
    name: '助手', description: '按周复核', sourceTemplateId: undefined, preferredModelId: undefined,
  }));
});

test('切换模板时更新默认职责，并保留用户手工填写的职责', async () => {
  render(<AgentCreateDrawer workspaceId="ws1" onClose={jest.fn()} onCreated={jest.fn()} />);
  openAdvanced();
  await select('角色模板', '规划师');
  await select('角色模板', '审查员');
  const description = screen.getByLabelText('职责描述') as HTMLTextAreaElement;
  expect(description.value).toBe('审查结果');
  fireEvent.change(description, { target: { value: '只审查接口' } });
  await select('角色模板', '规划师');
  expect(description.value).toBe('只审查接口');
});

test('同一角色可以切换到授权安装，提交时丢弃之前选择的内置模型', async () => {
  const onCreated = jest.fn();
  render(<AgentCreateDrawer workspaceId="ws1" onClose={jest.fn()} onCreated={onCreated} />);
  openAdvanced();
  await select('角色模板', '规划师');
  await select('对话模型', 'Chat 1');
  fireEvent.click(screen.getByText('本机 CLI 工具'));
  fireEvent.click(await screen.findByRole('button', { name: /DSH/ }));
  fireEvent.change(screen.getByLabelText('名称'), { target: { value: 'CLI 规划' } });
  await clickCreate();
  await waitFor(() => expect(onCreated).toHaveBeenCalledWith(created));
  expect(discoverCliTools).toHaveBeenCalledWith('ws1');
  expect(createWorkspaceAgent).toHaveBeenCalledWith('ws1', expect.objectContaining({
    cliInstallationId: 'desk-1', sourceTemplateId: 'global:planner', preferredModelId: undefined,
  }));
});

test('未登记的本机工具预填名称和职责并随创建启用', async () => {
  (discoverCliTools as jest.Mock).mockResolvedValue([{ driver: 'dsh', name: 'DSH', installed: true,
    version: '1.2', supported: true, canEnable: true, installations: [] }]);
  render(<AgentCreateDrawer workspaceId="new" onClose={jest.fn()} onCreated={jest.fn()} />);
  fireEvent.click(screen.getByText('本机 CLI 工具'));
  fireEvent.click(await screen.findByRole('button', { name: /DSH/ }));
  expect((screen.getByLabelText('名称') as HTMLInputElement).value).toBe('DSH 助手');
  await clickCreate();
  await waitFor(() => expect(createWorkspaceAgent).toHaveBeenCalledWith('new', expect.objectContaining({
    localCliDriver: 'dsh', name: 'DSH 助手', description: '通过本机 DSH 协助完成任务',
  })));
});

test('无启用权限的成员可扫描并看到安装状态', async () => {
  (discoverCliTools as jest.Mock).mockResolvedValue([{ driver: 'dsh', name: 'DSH', installed: true,
    supported: true, canEnable: false, installations: [] }]);
  render(<AgentCreateDrawer workspaceId="w" onClose={jest.fn()} onCreated={jest.fn()} />);
  fireEvent.click(screen.getByText('本机 CLI 工具'));
  expect((await screen.findByRole('button', { name: /DSH.*管理员/ }) as HTMLButtonElement).disabled).toBe(true);
  expect((screen.getByRole('button', { name: '创建并开始对话' }) as HTMLButtonElement).disabled).toBe(true);
});

const antigravity19Models: Record<string, string> = {
  'gemini-4-neon-high': 'Gemini 4 Neon (High)',
  'gemini-4-neon-xhigh': 'Gemini 4 Neon (XHigh)',
  'gemini-4-neon-medium': 'Gemini 4 Neon (Medium)',
  'gemini-4-neon-low': 'Gemini 4 Neon (Low)',
  'gemini-4-carbon-medium': 'Gemini 4 Carbon (Medium)',
  'gemini-4-carbon-high': 'Gemini 4 Carbon (High)',
  'gemini-4-carbon-low': 'Gemini 4 Carbon (Low)',
  'gemini-4-hydrogen-high': 'Gemini 4 Hydrogen (High)',
  'gemini-4-hydrogen-xhigh': 'Gemini 4 Hydrogen (XHigh)',
  'gemini-4-hydrogen-medium': 'Gemini 4 Hydrogen (Medium)',
  'gemini-4-hydrogen-low': 'Gemini 4 Hydrogen (Low)',
  'gemini-pro-orchestrator-neon': 'Orchestrator (Neon)',
  'gemini-pro-orchestrator': 'Orchestrator (Carbon)',
  'claude-opus-5-5-low': 'Claude Opus 5.5 (Low)',
  'claude-opus-5-5-medium': 'Claude Opus 5.5 (Medium)',
  'claude-opus-5-5-high': 'Claude Opus 5.5 (High)',
  'claude-sonnet-5-5-low': 'Claude Sonnet 5.5 (Low)',
  'claude-sonnet-5-5-medium': 'Claude Sonnet 5.5 (Medium)',
  'claude-sonnet-5-5-high': 'Claude Sonnet 5.5 (High)',
};

test('新建向导选反重力 CLI 展示模型下拉，Claude Sonnet 5.5 推荐排前且提交携带 cliModelId', async () => {
  (discoverCliTools as jest.Mock).mockResolvedValue([{
    driver: 'antigravity', name: '反重力', installed: true, supported: true, canEnable: true,
    installations: [{ installationId: 'agy-1', name: '反重力', driver: 'antigravity', tools: [] }],
  }]);
  (listCliSourceModels as jest.Mock).mockResolvedValue(antigravity19Models);
  const onCreated = jest.fn();
  render(<AgentCreateDrawer workspaceId="ws1" initialKind="cli" onClose={jest.fn()} onCreated={onCreated} />);
  openAdvanced();
  fireEvent.click(await screen.findByRole('button', { name: /反重力/ }));

  const combo = await screen.findByRole('combobox', { name: '对话模型 · 反重力' });
  await waitFor(() => expect(listCliSourceModels).toHaveBeenCalledWith(
    'ws1',
    { installationId: 'agy-1', driver: 'antigravity' },
    expect.any(AbortSignal),
    { refresh: false },
  ));
  fireEvent.mouseDown(combo);
  await screen.findByText('Claude Sonnet 5.5 (High) · 推荐', { selector: '.ant-select-item-option-content' });
  const renderedLabels = Array.from(document.querySelectorAll('.ant-select-item-option-content')).map(el => el.textContent);
  expect(renderedLabels[0]).toBe('跟随反重力默认模型');
  expect(renderedLabels[1]).toBe('Claude Sonnet 5.5 (High) · 推荐');
  expect(renderedLabels[2]).toBe('Claude Sonnet 5.5 (Medium) · 推荐');
  expect(renderedLabels[3]).toBe('Claude Sonnet 5.5 (Low) · 推荐');

  fireEvent.click(await screen.findByText('Claude Sonnet 5.5 (High) · 推荐', { selector: '.ant-select-item-option-content' }));
  await clickCreate();
  await waitFor(() => expect(onCreated).toHaveBeenCalledWith(created));
  expect(createWorkspaceAgent).toHaveBeenCalledWith('ws1', expect.objectContaining({
    cliInstallationId: 'agy-1',
    cliModelId: 'claude-sonnet-5-5-high',
  }));
});

test('新建向导拉取 CLI 模型失败时展示可见错误并支持重试刷新', async () => {
  (discoverCliTools as jest.Mock).mockResolvedValue([{
    driver: 'antigravity', name: '反重力', installed: true, supported: true, canEnable: true, installations: [],
  }]);
  (listCliSourceModels as jest.Mock)
    .mockRejectedValueOnce({ response: { status: 504, data: { message: '读取本机 CLI 模型列表超时，请点击重试。' } } })
    .mockResolvedValueOnce({ 'claude-sonnet-5-5-high': 'Claude Sonnet 5.5 (High)' });
  render(<AgentCreateDrawer workspaceId="ws1" initialKind="cli" onClose={jest.fn()} onCreated={jest.fn()} />);
  openAdvanced();
  fireEvent.click(await screen.findByRole('button', { name: /反重力/ }));
  await screen.findByText(/读取本机 CLI 模型列表超时/);
  fireEvent.click(screen.getByRole('button', { name: /重\s*试/ }));
  await waitFor(() => expect(listCliSourceModels).toHaveBeenLastCalledWith(
    'ws1',
    { driver: 'antigravity' },
    expect.any(AbortSignal),
    { refresh: true },
  ));
  await select('对话模型 · 反重力', 'Claude Sonnet 5.5 (High) · 推荐');
  await clickCreate();
  await waitFor(() => expect(createWorkspaceAgent).toHaveBeenCalledWith('ws1', expect.objectContaining({
    localCliDriver: 'antigravity',
    cliModelId: 'claude-sonnet-5-5-high',
  })));
});

test('管理员新建默认选中 Chat 页面可信模式并附风险说明，提交携带 webChatTrustMode=verified', async () => {
  const onCreated = jest.fn();
  render(<AgentCreateDrawer workspaceId="ws1" onClose={jest.fn()} onCreated={onCreated} />);
  expect(screen.getByText(/风险提示/)).toBeTruthy();
  expect(screen.getByText(/外部渠道仍默认受限/)).toBeTruthy();
  fireEvent.change(screen.getByLabelText('名称'), { target: { value: '开发助手' } });
  await clickCreate();
  await waitFor(() => expect(onCreated).toHaveBeenCalledWith(created));
  expect(createWorkspaceAgent).toHaveBeenCalledWith('ws1', expect.objectContaining({
    name: '开发助手',
    webChatTrustMode: 'verified',
  }));
});

test('管理员可切换为受限模式，展示工具拒绝说明与修复路径并提交 webChatTrustMode=restricted', async () => {
  const onCreated = jest.fn();
  render(<AgentCreateDrawer workspaceId="ws1" onClose={jest.fn()} onCreated={onCreated} />);
  openAdvanced();
  await select('Chat 页面渠道信任', '受限');
  expect(await screen.findByText(/无法搜索工具、读写文件或运行命令/)).toBeTruthy();
  expect(screen.getByText(/工作区 → 渠道管理 → 渠道信任 → Chat 页面/)).toBeTruthy();
  fireEvent.change(screen.getByLabelText('名称'), { target: { value: '只读助手' } });
  await clickCreate(true);
  await waitFor(() => expect(onCreated).toHaveBeenCalledWith(created));
  expect(createWorkspaceAgent).toHaveBeenCalledWith('ws1', expect.objectContaining({
    name: '只读助手',
    webChatTrustMode: 'restricted',
  }));
});

test('非管理员新建默认受限且禁用开启信任，提交携带 webChatTrustMode=restricted', async () => {
  (useAccess as jest.Mock).mockReturnValue({ canAdmin: false });
  const onCreated = jest.fn();
  render(<AgentCreateDrawer workspaceId="ws1" onClose={jest.fn()} onCreated={onCreated} />);
  expect(screen.getByText('将创建受限助手').closest('details')).toBeNull();
  expect(screen.getByText(/无法搜索工具、读写文件或运行命令/)).toBeTruthy();
  expect(screen.getByText(/请联系管理员/)).toBeTruthy();
  expect(createWorkspaceAgent).not.toHaveBeenCalled();
  expect(screen.getByText(/工作区 → 渠道管理 → 渠道信任 → Chat 页面/)).toBeTruthy();
  openAdvanced();
  const combo = screen.getByRole('combobox', { name: 'Chat 页面渠道信任' }) as HTMLInputElement;
  expect(combo.disabled).toBe(true);
  fireEvent.change(screen.getByLabelText('名称'), { target: { value: '成员助手' } });
  await clickCreate(true);
  await waitFor(() => expect(onCreated).toHaveBeenCalledWith(created));
  expect(createWorkspaceAgent).toHaveBeenCalledWith('ws1', expect.objectContaining({
    name: '成员助手',
    webChatTrustMode: 'restricted',
  }));
});

test('阶段一只读展示继承的工作区项目基路径，且不新增必填项', async () => {
  (getWorkspace as jest.Mock).mockResolvedValue({
    workspaceId: 'ws1', projectBasePath: 'D:\\Projects\\demo', effectiveWorkspaceRoot: 'D:\\Projects\\demo',
  });
  const onCreated = jest.fn();
  render(<AgentCreateDrawer workspaceId="ws1" onClose={jest.fn()} onCreated={onCreated} />);
  openAdvanced();
  expect((await screen.findByLabelText('继承的工作目录')).textContent).toBe('D:\\Projects\\demo');
  expect(getWorkspace).toHaveBeenCalledWith('ws1');
  expect(screen.getByText(/继承自工作区的项目基路径/)).toBeTruthy();
  expect(screen.queryByLabelText('项目基路径')).toBeNull();
  fireEvent.change(screen.getByLabelText('名称'), { target: { value: '助手' } });
  await clickCreate();
  await waitFor(() => expect(onCreated).toHaveBeenCalledTimes(1));
  expect(createWorkspaceAgent).toHaveBeenCalledWith('ws1', expect.not.objectContaining({ projectBasePath: expect.anything() }));
});

test('工作区未设置基路径时展示系统默认目录；加载失败时静默隐藏且不影响创建', async () => {
  (getWorkspace as jest.Mock).mockResolvedValueOnce({
    workspaceId: 'ws1', projectBasePath: null, effectiveWorkspaceRoot: 'D:\\Data\\workspaces\\ws1',
  });
  const first = render(<AgentCreateDrawer workspaceId="ws1" onClose={jest.fn()} onCreated={jest.fn()} />);
  openAdvanced();
  expect((await screen.findByLabelText('继承的工作目录')).textContent).toBe('D:\\Data\\workspaces\\ws1');
  expect(screen.getByText(/未设置项目基路径，使用系统默认目录/)).toBeTruthy();
  first.unmount();

  (getWorkspace as jest.Mock).mockRejectedValueOnce(new Error('403'));
  const onCreated = jest.fn();
  render(<AgentCreateDrawer workspaceId="ws1" onClose={jest.fn()} onCreated={onCreated} />);
  await waitFor(() => expect(getWorkspace).toHaveBeenCalledTimes(2));
  expect(screen.queryByLabelText('继承的工作目录')).toBeNull();
  fireEvent.change(screen.getByLabelText('名称'), { target: { value: '助手' } });
  await clickCreate();
  await waitFor(() => expect(onCreated).toHaveBeenCalledTimes(1));
});

test('角色模板只能缩小常规场景的工具范围，不能额外授予命令执行或管理能力', async () => {
  (listGlobalAgentTemplates as jest.Mock).mockResolvedValueOnce([{
    templateId: 'planner', name: '规划师', isEnabled: true,
    selectedCapabilityIds: ['cap-read', 'cap-shell', 'cap-off', 'CAP-MANAGE-AGENTS', 'cap-manage-tasks'],
  }]);
  const onCreated = jest.fn();
  render(<AgentCreateDrawer workspaceId="ws1" onClose={jest.fn()} onCreated={onCreated} />);
  openAdvanced();
  await screen.findByText('基础只读');
  await select('角色模板', '规划师');
  fireEvent.change(screen.getByLabelText('名称'), { target: { value: '小助手' } });
  await clickCreate();
  await waitFor(() => expect(onCreated).toHaveBeenCalledWith(created));
  expect(createWorkspaceAgent).toHaveBeenCalledWith('ws1', expect.objectContaining({
    selectedCapabilityIds: ['cap-read'],
  }));
});

test('新建内置智能体默认启用核心工具集并可初始化完全访问权限', async () => {
  const onCreated = jest.fn();
  render(<AgentCreateDrawer workspaceId="ws1" onClose={jest.fn()} onCreated={onCreated} />);
  openAdvanced();
  await screen.findByText('基础只读');
  fireEvent.change(screen.getByLabelText('名称'), { target: { value: '全能助手' } });
  fireEvent.click(screen.getByText('完全访问'));
  await clickCreate();
  await waitFor(() => expect(onCreated).toHaveBeenCalledWith(created));
  expect(createWorkspaceAgent).toHaveBeenCalledWith('ws1', expect.objectContaining({
    name: '全能助手',
    selectedCapabilityIds: ['cap-read', 'cap-write', 'cap-net'],
  }));
  expect(saveAgentAccessLevel).toHaveBeenCalledWith('ws1', 'created-agent', 'full');
});

test('高级设置可以手动开启和关闭本机原生工具委派', async () => {
  const onCreated = jest.fn();
  render(<AgentCreateDrawer workspaceId="ws1" initialKind="cli" onClose={jest.fn()} onCreated={onCreated} />);
  openAdvanced();
  fireEvent.click(await screen.findByRole('button', { name: /DSH/ }));
  fireEvent.click(screen.getByText('原生工具'));
  expect(screen.getByText(/请仅对可信同伴开放/)).toBeTruthy();
  fireEvent.click(screen.getByText('仅文字'));
  await clickCreate();
  await waitFor(() => expect(onCreated).toHaveBeenCalledWith(created));
  expect(createWorkspaceAgent).toHaveBeenCalledWith('ws1', expect.objectContaining({
    cliInstallationId: 'desk-1',
    cliAllowDelegationReadOnly: false,
    cliAllowDelegationNativeTools: false,
  }));
});


test.each([
  ['只聊不动手', 'restricted', [], 'auto'],
  ['常规协助 · 高风险问我', 'verified', ['cap-read', 'cap-write', 'cap-net'], 'auto'],
  ['深度开发 · 仅红线拦截', 'verified', ['cap-read', 'cap-write', 'cap-net', 'cap-shell'], 'full'],
] as const)('内置预设 %s 在折叠状态下提交确定的工具与权限', async (title, trust, ids, mode) => {
  const onCreated = jest.fn();
  render(<AgentCreateDrawer workspaceId="ws1" onClose={jest.fn()} onCreated={onCreated} />);
  const advanced = screen.getByText('高级设置').closest('details')!;
  expect(advanced.open).toBe(false);
  for (const label of ['Chat 页面渠道信任', '运行权限档位', '核心工具能力', '角色模板', '对话模型']) {
    expect(advanced.contains(screen.getByText(label))).toBe(true);
  }
  expect(screen.getAllByRole('radio', { name: /只聊不动手|常规协助|深度开发/ })).toHaveLength(3);
  fireEvent.change(screen.getByLabelText('名称'), { target: { value: '助手' } });
  if (title !== '常规协助 · 高风险问我') fireEvent.click(screen.getByText(title));
  await clickCreate();
  await waitFor(() => expect(onCreated).toHaveBeenCalledWith(created));
  expect(createWorkspaceAgent).toHaveBeenCalledWith('ws1', expect.objectContaining({
    name: '助手', webChatTrustMode: trust, selectedCapabilityIds: ids,
    cliAllowDelegationNativeTools: undefined, cliAllowDelegationReadOnly: undefined,
  }));
  if (mode === 'auto') expect(saveAgentAccessLevel).not.toHaveBeenCalled();
  else expect(saveAgentAccessLevel).toHaveBeenCalledWith('ws1', created.agentId, mode);
});

test.each([
  ['只聊不动手', 'restricted', false, false],
  ['常规协助 · 高风险问我', 'verified', true, false],
  ['深度开发 · 仅红线拦截', 'verified', false, true],
] as const)('本机预设 %s 联动同伴委派，主对话保留高危拦截', async (title, trust, read, native) => {
  const onCreated = jest.fn();
  render(<AgentCreateDrawer workspaceId="ws1" initialKind="cli" onClose={jest.fn()} onCreated={onCreated} />);
  fireEvent.click(await screen.findByRole('button', { name: /DSH/ }));
  fireEvent.click(screen.getByText(title));
  expect(screen.getByText('收到同伴委派时').closest('details')?.open).toBe(false);
  await clickCreate();
  await waitFor(() => expect(onCreated).toHaveBeenCalledWith(created));
  expect(createWorkspaceAgent).toHaveBeenCalledWith('ws1', expect.objectContaining({
    webChatTrustMode: trust, selectedCapabilityIds: undefined,
    cliAllowDelegationReadOnly: read, cliAllowDelegationNativeTools: native,
  }));
  expect(saveAgentAccessLevel).not.toHaveBeenCalled();
});

test('成员选择深度开发会先看到权限差异，提交时不能打开信任或完全访问', async () => {
  (useAccess as jest.Mock).mockReturnValue({ canAdmin: false });
  const onCreated = jest.fn();
  render(<AgentCreateDrawer workspaceId="ws1" onClose={jest.fn()} onCreated={onCreated} />);
  fireEvent.click(screen.getByText('深度开发 · 仅红线拦截'));
  expect(screen.getByText(/完全访问也需要管理员/).closest('details')).toBeNull();
  fireEvent.change(screen.getByLabelText('名称'), { target: { value: '开发助手' } });
  await clickCreate(true);
  await waitFor(() => expect(onCreated).toHaveBeenCalledWith(created));
  expect(createWorkspaceAgent).toHaveBeenCalledWith('ws1', expect.objectContaining({
    webChatTrustMode: 'restricted', selectedCapabilityIds: ['cap-read', 'cap-write', 'cap-net', 'cap-shell'],
  }));
  expect(saveAgentAccessLevel).not.toHaveBeenCalled();
});

test('成员可在警告处改用只聊，迟到的能力列表与模板都不能重新授权', async () => {
  (useAccess as jest.Mock).mockReturnValue({ canAdmin: false });
  let resolve!: (items: unknown[]) => void;
  (listCapabilities as jest.Mock).mockReturnValueOnce(new Promise(done => { resolve = done; }));
  (listGlobalAgentTemplates as jest.Mock).mockResolvedValueOnce([{
    templateId: 'planner', name: '规划师', isEnabled: true, selectedCapabilityIds: ['cap-shell'],
  }]);
  render(<AgentCreateDrawer workspaceId="ws1" onClose={jest.fn()} onCreated={jest.fn()} />);
  fireEvent.click(screen.getByRole('button', { name: '改为只聊不动手' }));
  expect(screen.queryByText('将创建受限助手')).toBeNull();
  openAdvanced();
  await select('角色模板', '规划师');
  resolve([{ capabilityId: 'cap-shell', requiresShellExecution: true }]);
  await screen.findByText('命令执行');
  fireEvent.change(screen.getByLabelText('名称'), { target: { value: '顾问' } });
  await clickCreate();
  await waitFor(() => expect(createWorkspaceAgent).toHaveBeenCalledWith('ws1', expect.objectContaining({
    webChatTrustMode: 'restricted', selectedCapabilityIds: [],
  })));
});

test('重新选择场景会清除高级设置的手动授权', async () => {
  const onCreated = jest.fn();
  render(<AgentCreateDrawer workspaceId="ws1" onClose={jest.fn()} onCreated={onCreated} />);
  openAdvanced();
  fireEvent.click(await screen.findByText('命令执行'));
  fireEvent.click(screen.getByText('完全访问'));
  expect(screen.getByText(/已手动调整权限/)).toBeTruthy();
  fireEvent.click(screen.getByText('常规协助 · 高风险问我'));
  expect(screen.queryByText(/已手动调整权限/)).toBeNull();
  fireEvent.change(screen.getByLabelText('名称'), { target: { value: '日常' } });
  await clickCreate();
  await waitFor(() => expect(onCreated).toHaveBeenCalledWith(created));
  expect(createWorkspaceAgent).toHaveBeenCalledWith('ws1', expect.objectContaining({
    selectedCapabilityIds: ['cap-read', 'cap-write', 'cap-net'],
  }));
  expect(saveAgentAccessLevel).not.toHaveBeenCalled();
});

test('读取工具失败时禁止隐式回退，可重新加载后创建', async () => {
  (listCapabilities as jest.Mock).mockRejectedValueOnce(new Error('offline'));
  render(<AgentCreateDrawer workspaceId="ws1" onClose={jest.fn()} onCreated={jest.fn()} />);
  await screen.findByText('没有读到可用工具');
  expect((screen.getByRole('button', { name: '创建并开始对话' }) as HTMLButtonElement).disabled).toBe(true);
  fireEvent.click(screen.getByRole('button', { name: '重新加载' }));
  fireEvent.change(screen.getByLabelText('名称'), { target: { value: '助理' } });
  await clickCreate();
  await waitFor(() => expect(createWorkspaceAgent).toHaveBeenCalledWith('ws1', expect.objectContaining({
    selectedCapabilityIds: ['cap-read', 'cap-write', 'cap-net'],
  })));
});

test('完全访问保存失败后仅重试权限，不重复创建智能体', async () => {
  (saveAgentAccessLevel as jest.Mock).mockResolvedValueOnce(false);
  const onCreated = jest.fn();
  render(<AgentCreateDrawer workspaceId="ws1" onClose={jest.fn()} onCreated={onCreated} />);
  fireEvent.click(screen.getByText('深度开发 · 仅红线拦截'));
  fireEvent.change(screen.getByLabelText('名称'), { target: { value: '开发' } });
  await clickCreate();
  await screen.findByText('未能确认完全访问权限');
  expect(onCreated).not.toHaveBeenCalled();
  fireEvent.click(screen.getByRole('button', { name: '重试保存权限' }));
  await waitFor(() => expect(onCreated).toHaveBeenCalledWith(created));
  expect(createWorkspaceAgent).toHaveBeenCalledTimes(1);
  expect(saveAgentAccessLevel).toHaveBeenCalledTimes(2);
  expect(saveAgentAccessLevel).toHaveBeenLastCalledWith('ws1', created.agentId, 'full');
});

test('成员从本机工具切换到内置只聊时不带入本机安装和工具权限', async () => {
  (useAccess as jest.Mock).mockReturnValue({ canAdmin: false });
  render(<AgentCreateDrawer workspaceId="ws1" initialKind="cli" onClose={jest.fn()} onCreated={jest.fn()} />);
  fireEvent.click(await screen.findByRole('button', { name: /DSH/ }));
  expect(screen.getByText(/原生操作与同伴委派/).closest('details')).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: '改为只聊不动手' }));
  fireEvent.click(screen.getByRole('button', { name: '改用内置大模型，关闭开发工具' }));
  fireEvent.change(screen.getByLabelText('名称'), { target: { value: '问答' } });
  await clickCreate();
  await waitFor(() => expect(createWorkspaceAgent).toHaveBeenCalledWith('ws1', expect.objectContaining({
    webChatTrustMode: 'restricted', selectedCapabilityIds: [],
    cliInstallationId: undefined, cliAllowDelegationNativeTools: undefined, localCliDriver: undefined,
  })));
  expect(saveAgentAccessLevel).not.toHaveBeenCalled();
});

test('失去管理员权限后，手动设置的信任和完全访问均不再提交', async () => {
  const onCreated = jest.fn();
  const drawer = () => <AgentCreateDrawer workspaceId="ws1" onClose={jest.fn()} onCreated={onCreated} />;
  const { rerender } = render(drawer());
  openAdvanced();
  await select('Chat 页面渠道信任', '受限');
  await select('Chat 页面渠道信任', '信任已登录且可写此工作区的用户');
  fireEvent.click(screen.getByText('完全访问'));
  (useAccess as jest.Mock).mockReturnValue({ canAdmin: false });
  rerender(drawer());
  expect(screen.getByText('将创建受限助手')).toBeTruthy();
  fireEvent.change(screen.getByLabelText('名称'), { target: { value: '问答' } });
  await clickCreate(true);
  await waitFor(() => expect(onCreated).toHaveBeenCalledWith(created));
  expect(createWorkspaceAgent).toHaveBeenCalledWith('ws1', expect.objectContaining({ webChatTrustMode: 'restricted' }));
  expect(saveAgentAccessLevel).not.toHaveBeenCalled();
});
