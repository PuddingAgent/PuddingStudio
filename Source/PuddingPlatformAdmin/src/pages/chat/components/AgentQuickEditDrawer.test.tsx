import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import { setWorkspaceAgentManagementGrant } from '@/services/platform/api';
import { getWorkspaceAgent, listAgentCliModels, listCapabilities, updateWorkspaceAgent } from '@/services/platform/api';
import { loadAgentAccessLevel, saveAgentAccessLevel } from '../client/agentChatApi';
import { listDistributedNodes, rebindAgentNode } from '@/services/platform/distributedNodesApi';
import AgentQuickEditDrawer from './AgentQuickEditDrawer';

jest.mock('@umijs/max', () => ({
  useModel: () => ({ initialState: { currentUser: { access: 'admin' } } }),
}));
jest.mock('@/services/platform/api', () => ({
  setWorkspaceAgentManagementGrant: jest.fn(),
  getWorkspaceAgent: jest.fn(), listAgentCliModels: jest.fn(), listCapabilities: jest.fn(), updateWorkspaceAgent: jest.fn(),
}));
jest.mock('../client/agentChatApi', () => ({
  loadAgentAccessLevel: jest.fn(), saveAgentAccessLevel: jest.fn(),
}));
jest.mock('@/services/platform/distributedNodesApi', () => {
  const actual = jest.requireActual('@/services/platform/distributedNodesApi');
  return {
    ...actual,
    listDistributedNodes: jest.fn(),
    rebindAgentNode: jest.fn(),
  };
});
jest.mock('../hooks/useChatState', () => ({ getAgentName: (a: { name: string }) => a.name }));
jest.mock('./AgentAvatarPicker', () => () => null);
jest.mock('@/hooks/useChatModelCatalog', () => ({
  useChatModelCatalog: () => ({
    loading: false,
    groups: [{ providerId: 'gateway', providerName: '服务商一', models: [
      { modelId: 'vendor/chat', routeKey: 'gateway/vendor/chat', name: 'DeepSeek V4.1 Flash' },
    ] }],
  }),
}));

const api = {
  agentId: 'agent', name: '助手', isEnabled: true, isFrozen: false, createdAt: '', updatedAt: '',
  preferredProviderId: 'old', preferredModelId: 'api-choice', plannerModel: 'old/planner',
};
const cli = { ...api, cliDriver: 'antigravity', cliInstallationId: 'desk' };
const onUpdated = jest.fn();
const onClose = jest.fn();
function show(agent: typeof api & { cliModelId?: string }) {
  (getWorkspaceAgent as jest.Mock).mockResolvedValue(agent);
  render(<AgentQuickEditDrawer agent={agent} workspaceId="ws" onUpdated={onUpdated} onClose={onClose} />);
}
async function select(option: string) {
  fireEvent.mouseDown(await screen.findByRole('combobox', { name: /对话模型/ }));
  fireEvent.click(await screen.findByText(option, { selector: '.ant-select-item-option-content' }));
}
async function save() {
  fireEvent.click(screen.getByRole('button', { name: '保存修改' }));
  await waitFor(() => expect(onUpdated).toHaveBeenCalledTimes(1));
  return (updateWorkspaceAgent as jest.Mock).mock.calls[0][2];
}
beforeEach(() => {
  jest.clearAllMocks();
  (listAgentCliModels as jest.Mock).mockResolvedValue({ 'gemini-high': 'Gemini High' });
  (updateWorkspaceAgent as jest.Mock).mockImplementation(async (_ws, _id, data) => ({
    ...api, ...data, cliModelId: data.cliModelId || undefined,
  }));
  (listCapabilities as jest.Mock).mockResolvedValue([
    { id: 1, capabilityId: 'cap-read', name: 'Read', toolName: 'file_read', requiresFileWrite: false, requiresNetworkAccess: false, requiresShellExecution: false, isEnabled: true, sortOrder: 0, createdAt: '', updatedAt: '' },
    { id: 2, capabilityId: 'cap-shell', name: 'Shell', toolName: 'shell_exec', requiresFileWrite: false, requiresNetworkAccess: false, requiresShellExecution: true, isEnabled: true, sortOrder: 1, createdAt: '', updatedAt: '' },
  ]);
  (loadAgentAccessLevel as jest.Mock).mockResolvedValue({ mode: 'auto', expiresAtUtc: null });
  (saveAgentAccessLevel as jest.Mock).mockResolvedValue(true);
  (listDistributedNodes as jest.Mock).mockResolvedValue({ enabled: false, local: 'local', nodes: [] });
  (rebindAgentNode as jest.Mock).mockResolvedValue(undefined);
});

const ptcSwitch = { name: '编程式工具调用（PTC）' };

test('未配置时默认关闭，开启混合模式无需另设目录或审批规则', async () => {
  show({ ...api, preferredProviderId: 'deepseek' });
  const toggle = await screen.findByRole('switch', ptcSwitch);
  expect(toggle.getAttribute('aria-checked')).toBe('false');
  fireEvent.click(toggle);
  expect(await screen.findByText(/每次操作都按当前权限审批/)).toBeTruthy();
  expect(screen.queryByLabelText('PTC 只读目录')).toBeNull();
  expect(screen.queryByText('搜索与并发设置')).toBeNull();
  const request = await save();
  expect(request.toolCalling).toEqual({
    mode: 'hybrid', managed: false,
    workspace: null,
  });
});

test('允许将 . 作为整个工作区只读目录，且不能与其他目录混用', async () => {
  show({ ...api, preferredProviderId: 'deepseek' });
  fireEvent.click(await screen.findByRole('switch', ptcSwitch));
  fireEvent.click(await screen.findByText('仅 PTC'));
  const input = await screen.findByLabelText('PTC 只读目录');
  fireEvent.change(input, { target: { value: '.\nsrc' } });
  expect(await screen.findByText(/不能再选其他目录/)).toBeTruthy();
  fireEvent.change(input, { target: { value: '.' } });
  const request = await save();
  expect(request.toolCalling).toEqual({
    mode: 'ptc', managed: false,
    workspace: { directories: ['.'], textSearch: true, fileSearch: true, maxParallelSubCalls: 4 },
  });
});

test('拒绝越界或重叠目录，改正后可选择仅 PTC', async () => {
  show({ ...api, preferredProviderId: 'deepseek' });
  fireEvent.click(await screen.findByRole('switch', ptcSwitch));
  fireEvent.click(await screen.findByText('仅 PTC'));
  const input = await screen.findByLabelText('PTC 只读目录');
  fireEvent.change(input, { target: { value: '../other' } });
  expect(await screen.findByText(/不能填写绝对路径/)).toBeTruthy();
  fireEvent.change(input, { target: { value: 'src\nsrc/sub' } });
  expect(await screen.findByText(/移除重复/)).toBeTruthy();
  fireEvent.change(input, { target: { value: 'src' } });
  expect((await save()).toolCalling.mode).toBe('ptc');
});

test('其他接口模型也能开启混合，选择仅 PTC 时提示模型要求', async () => {
  show(api);
  const toggle = await screen.findByRole('switch', ptcSwitch);
  fireEvent.click(toggle);
  expect(await screen.findByText(/无需另设目录/)).toBeTruthy();
  fireEvent.click(screen.getByText('仅 PTC'));
  expect(await screen.findByText(/仅 PTC 模式需要 DeepSeek/)).toBeTruthy();
  fireEvent.click(toggle);
  expect((await save()).toolCalling.mode).toBe('native');
});

test('反重力从本机列表选模型，保留模板的 API 和子代理模型', async () => {
  show(cli);
  await select('Gemini High');
  expect(screen.queryByRole('switch', ptcSwitch)).toBeNull();
  const request = await save();
  expect(request.cliModelId).toBe('gemini-high');
  expect(request.preferredProviderId).toBeUndefined();
  expect(request.preferredModelId).toBeUndefined();
  expect(request.plannerModel).toBe('old/planner');
  expect(onUpdated).toHaveBeenCalledWith(expect.objectContaining({
    cliDriver: 'antigravity', cliInstallationId: 'desk', cliModelId: 'gemini-high',
  }));
});

test('显式恢复工具默认值时清除资料卡上的旧型号', async () => {
  show({ ...cli, cliModelId: 'gemini-high' });
  await select('跟随反重力默认模型');
  expect((await save()).cliModelId).toBe('');
  expect(onUpdated.mock.calls[0][0]).toHaveProperty('cliModelId', undefined);
});

test('模型列表不可用时可以输入工具支持的名称，保存失败也能重试', async () => {
  (listAgentCliModels as jest.Mock).mockRejectedValueOnce(new Error());
  (updateWorkspaceAgent as jest.Mock).mockRejectedValueOnce(new Error());
  show(cli);
  await screen.findByText(/没能读取模型列表/);
  fireEvent.change(screen.getByRole('combobox', { name: /对话模型/ }), { target: { value: 'new-model' } });
  fireEvent.click(await screen.findByText('使用「new-model」'));
  fireEvent.click(screen.getByRole('button', { name: '保存修改' }));
  await screen.findByText('保存失败，请重试');
  expect(onClose).not.toHaveBeenCalled();
  expect((await save()).cliModelId).toBe('new-model');
});

test('API 切换同时保存服务商和含斜线的完整模型名', async () => {
  show(api);
  await select('DeepSeek V4.1 Flash · 服务商一');
  const request = await save();
  expect(request).toMatchObject({ preferredProviderId: 'gateway', preferredModelId: 'vendor/chat' });
  expect(request.cliModelId).toBeUndefined();
  expect(listAgentCliModels).not.toHaveBeenCalled();
});

test('编辑抽屉支持同步修改运行权限档位与能力分组，并保留未修改的精细配置', async () => {
  const onPermissionModeChanged = jest.fn();
  (getWorkspaceAgent as jest.Mock).mockResolvedValue({ ...api, selectedCapabilityIds: ['cap-read'] });
  render(
    <AgentQuickEditDrawer
      agent={api}
      workspaceId="ws"
      onUpdated={onUpdated}
      onClose={onClose}
      onPermissionModeChanged={onPermissionModeChanged}
    />,
  );
  await screen.findByText('基础只读');
  fireEvent.click(screen.getByText('完全访问'));
  fireEvent.click(screen.getByLabelText(/命令执行/));
  const request = await save();
  expect(request.selectedCapabilityIds).toEqual(['cap-read', 'cap-shell']);
  expect(saveAgentAccessLevel).toHaveBeenCalledWith('ws', 'agent', 'full');
  expect(onPermissionModeChanged).toHaveBeenCalledWith('full');
});

test('已有只读助手须主动选择原生工具才扩展委派权限', async () => {
  show({ ...cli, cliAllowDelegationReadOnly: true } as typeof api & { cliAllowDelegationReadOnly?: boolean });
  await screen.findByText('仅允许核对文件和目录，不能修改内容。');
  fireEvent.click(screen.getByText('原生工具'));
  const request = await save();
  expect(request.cliAllowDelegationReadOnly).toBe(false);
  expect(request.cliAllowDelegationNativeTools).toBe(true);
});

test('只修改资料时不重置本机模型，读取失败需先重新加载', async () => {
  (getWorkspaceAgent as jest.Mock).mockRejectedValueOnce(new Error());
  show({ ...cli, cliModelId: 'previous' });
  fireEvent.click(await screen.findByText(/重\s*试/));
  await screen.findByRole('combobox', { name: /对话模型/ });
  expect((await save()).cliModelId).toBeUndefined();
});

test('编辑抽屉反重力列出 19 个模型，Sonnet 5.5 推荐排前且 Opus 5.5 保留在后', async () => {
  const models: Record<string, string> = {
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
  (listAgentCliModels as jest.Mock).mockResolvedValue(models);
  show(cli);
  const combo = await screen.findByRole('combobox', { name: '对话模型 · 反重力' });
  await waitFor(() => expect(listAgentCliModels).toHaveBeenCalled());
  fireEvent.mouseDown(combo);
  await screen.findByText('Claude Sonnet 5.5 (High) · 推荐', { selector: '.ant-select-item-option-content' });
  const visibleOptions = Array.from(document.querySelectorAll('.ant-select-item-option-content')).map(el => el.textContent);
  expect(visibleOptions[0]).toBe('跟随反重力默认模型');
  expect(visibleOptions[1]).toBe('Claude Sonnet 5.5 (High) · 推荐');
  expect(visibleOptions[2]).toBe('Claude Sonnet 5.5 (Medium) · 推荐');
  expect(visibleOptions[3]).toBe('Claude Sonnet 5.5 (Low) · 推荐');

  // 搜索 Opus 5.5 仍可选
  fireEvent.change(combo, { target: { value: 'opus' } });
  await screen.findByText('Claude Opus 5.5 (High)', { selector: '.ant-select-item-option-content' });

  // 清空搜索并选中推荐的 Sonnet 5.5 High
  fireEvent.change(combo, { target: { value: '' } });
  fireEvent.click(await screen.findByText('Claude Sonnet 5.5 (High) · 推荐', { selector: '.ant-select-item-option-content' }));
  expect((await save()).cliModelId).toBe('claude-sonnet-5-5-high');
});

test('编辑抽屉模型列表接口报 403 时显式展示原因并支持重试刷新', async () => {
  (listAgentCliModels as jest.Mock)
    .mockRejectedValueOnce({ response: { status: 403, data: { message: '当前账号无权读取此智能体的 CLI 模型列表。' } } })
    .mockResolvedValueOnce({ 'claude-sonnet-5-5-medium': 'Claude Sonnet 5.5 (Medium)' });
  show(cli);
  await screen.findByText(/当前账号无权读取此智能体的 CLI 模型列表/);
  fireEvent.click(screen.getByRole('button', { name: /重\s*试/ }));
  await waitFor(() => expect(listAgentCliModels).toHaveBeenLastCalledWith(
    'ws',
    'agent',
    expect.any(AbortSignal),
    { refresh: true },
  ));
  await select('Claude Sonnet 5.5 (Medium) · 推荐');
  expect((await save()).cliModelId).toBe('claude-sonnet-5-5-medium');
});

test.each([api, cli])('管理权限独立保存，保留未提交的表单输入 $cliDriver', async (agent) => {
  const updated = { ...agent, selectedCapabilityIds: ['cap-manage-tasks', 'cap-manage-agents'] };
  (setWorkspaceAgentManagementGrant as jest.Mock).mockResolvedValueOnce(updated);
  show(agent);
  const name = await screen.findByDisplayValue('助手');
  fireEvent.change(name, { target: { value: '草稿' } });
  const toggle = await screen.findByRole('switch', { name: '管理权限' });
  fireEvent.click(toggle);
  await waitFor(() => expect(onUpdated).toHaveBeenCalledWith(updated));
  expect(setWorkspaceAgentManagementGrant).toHaveBeenCalledWith('ws', 'agent', true);
  expect(updateWorkspaceAgent).not.toHaveBeenCalled();
  expect(saveAgentAccessLevel).not.toHaveBeenCalled();
  expect(toggle.getAttribute('aria-checked')).toBe('true');
  expect(screen.getByDisplayValue('草稿')).toBeTruthy();
  expect(onClose).not.toHaveBeenCalled();
});

test('管理员切换工作节点时调用改绑接口，Git 冲突报错时不关闭抽屉', async () => {
  (listDistributedNodes as jest.Mock).mockResolvedValue({
    enabled: true,
    local: 'local',
    nodes: [
      {
        nodeId: 'node-remote-1',
        name: 'Ubuntu-Remote',
        os: 'linux',
        capabilities: { os: 'linux', arch: 'x64' },
        state: 'Online',
        lastHeartbeat: '2026-12-30T00:00:00Z',
        generation: 1,
        rttMs: 12,
        agentId: null,
        selectable: true,
        draining: false,
      },
    ],
  });
  (rebindAgentNode as jest.Mock).mockRejectedValueOnce({
    response: { status: 409, data: { message: '无法确认原工作区干净，请检查 Git 状态并提交或暂存改动。' } },
  });
  show(api);

  const nodeCombo = await screen.findByRole('combobox', { name: '工作节点' });
  await waitFor(() => expect(listDistributedNodes).toHaveBeenCalledWith('ws'));
  fireEvent.mouseDown(nodeCombo);
  fireEvent.click(await screen.findByText('Ubuntu-Remote'));

  fireEvent.click(screen.getByRole('button', { name: '保存修改' }));
  await screen.findByText(/无法确认原工作区干净/);
  expect(onClose).not.toHaveBeenCalled();

  fireEvent.click(screen.getByRole('button', { name: '保存修改' }));
  await waitFor(() => expect(rebindAgentNode).toHaveBeenCalledWith('ws', 'agent', 'node-remote-1'));
  await waitFor(() => expect(onClose).toHaveBeenCalledTimes(1));
});
