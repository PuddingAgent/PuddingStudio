import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import { getWorkspaceAgent, listAgentCliModels, updateWorkspaceAgent } from '@/services/platform/api';
import AgentQuickEditDrawer from './AgentQuickEditDrawer';

jest.mock('@/services/platform/api', () => ({
  getWorkspaceAgent: jest.fn(), listAgentCliModels: jest.fn(), updateWorkspaceAgent: jest.fn(),
}));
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
  fireEvent.mouseDown(await screen.findByRole('combobox'));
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
  fireEvent.change(screen.getByRole('combobox'), { target: { value: 'new-model' } });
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

test('只修改资料时不重置本机模型，读取失败需先重新加载', async () => {
  (getWorkspaceAgent as jest.Mock).mockRejectedValueOnce(new Error());
  show({ ...cli, cliModelId: 'previous' });
  fireEvent.click(await screen.findByText(/重\s*试/));
  await screen.findByRole('combobox');
  expect((await save()).cliModelId).toBeUndefined();
});
