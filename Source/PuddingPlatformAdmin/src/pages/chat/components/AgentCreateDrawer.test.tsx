import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { history } from '@umijs/max';
import * as React from 'react';
import { createWorkspaceAgent, listCliInstallations, listGlobalAgentTemplates } from '@/services/platform/api';
import AgentCreateDrawer from './AgentCreateDrawer';

jest.mock('@umijs/max', () => ({ history: { push: jest.fn() } }));
jest.mock('@/services/platform/api', () => ({
  createWorkspaceAgent: jest.fn(),
  listCliInstallations: jest.fn(),
  listGlobalAgentTemplates: jest.fn(),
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

const created = { agentId: 'created-agent', name: '规划' };
beforeEach(() => {
  jest.clearAllMocks();
  (listCliInstallations as jest.Mock).mockResolvedValue([{ installationId: 'desk-1', name: '本机 DSH', driver: 'dsh', tools: [] }]);
  (listGlobalAgentTemplates as jest.Mock).mockResolvedValue([
    { templateId: 'planner', name: '规划师', description: '拆解需求', isEnabled: true },
    { templateId: 'reviewer', name: '审查员', description: '审查结果', isEnabled: true },
  ]);
  (createWorkspaceAgent as jest.Mock).mockResolvedValue(created);
});

test('角色模板与模型在当前工作区创建，成功后交回服务端实例', async () => {
  const onCreated = jest.fn();
  render(<AgentCreateDrawer workspaceId="ws1" canRegisterExternal={false} onClose={jest.fn()} onCreated={onCreated} />);
  await select('角色模板', '规划师');
  expect((screen.getByLabelText('职责描述') as HTMLTextAreaElement).value).toBe('拆解需求');
  fireEvent.change(screen.getByLabelText('名称'), { target: { value: '  规划  ' } });
  await select('对话模型', 'Chat 1');
  fireEvent.click(screen.getByRole('button', { name: '创建并进入对话' }));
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
  render(<AgentCreateDrawer workspaceId="ws2" canRegisterExternal={false} onClose={jest.fn()} onCreated={onCreated} />);
  fireEvent.change(screen.getByLabelText('名称'), { target: { value: '助手' } });
  fireEvent.change(screen.getByLabelText('职责描述'), { target: { value: '按周复核' } });
  const submit = screen.getByRole('button', { name: '创建并进入对话' });
  fireEvent.click(submit);
  await screen.findByText('工作区暂不可用');
  expect(onCreated).not.toHaveBeenCalled();
  fireEvent.click(submit);
  await waitFor(() => expect(onCreated).toHaveBeenCalledTimes(1));
  expect(createWorkspaceAgent).toHaveBeenLastCalledWith('ws2', expect.objectContaining({
    name: '助手', description: '按周复核', sourceTemplateId: undefined, preferredModelId: undefined,
  }));
});

test('切换模板时更新默认职责，并保留用户手工填写的职责', async () => {
  render(<AgentCreateDrawer workspaceId="ws1" canRegisterExternal={false} onClose={jest.fn()} onCreated={jest.fn()} />);
  await select('角色模板', '规划师');
  await select('角色模板', '审查员');
  const description = screen.getByLabelText('职责描述') as HTMLTextAreaElement;
  expect(description.value).toBe('审查结果');
  fireEvent.change(description, { target: { value: '只审查接口' } });
  await select('角色模板', '规划师');
  expect(description.value).toBe('只审查接口');
});

test('外部工具携带当前工作区进入凭据签发页', async () => {
  render(<AgentCreateDrawer workspaceId="ws 2" canRegisterExternal onClose={jest.fn()} onCreated={jest.fn()} />);
  await select('执行方式', '外部 Agent 工具');
  fireEvent.change(screen.getByLabelText('工具名称'), { target: { value: 'Claude Code' } });
  fireEvent.click(screen.getByRole('button', { name: '配置接入凭据' }));
  await waitFor(() => expect(history.push).toHaveBeenCalledWith('/system-config/agent-adapters?workspace=ws+2&create=1&name=Claude+Code'));
  expect(createWorkspaceAgent).not.toHaveBeenCalled();
});

test('同一角色可以切换到授权安装，提交时丢弃之前选择的内置模型', async () => {
  const onCreated = jest.fn();
  render(<AgentCreateDrawer workspaceId="ws1" canRegisterExternal={false} onClose={jest.fn()} onCreated={onCreated} />);
  await select('角色模板', '规划师');
  await select('对话模型', 'Chat 1');
  await select('执行方式', '已授权的 CLI 安装');
  await select('CLI 安装', '本机 DSH');
  fireEvent.change(screen.getByLabelText('名称'), { target: { value: 'CLI 规划' } });
  fireEvent.click(screen.getByRole('button', { name: '创建并进入对话' }));
  await waitFor(() => expect(onCreated).toHaveBeenCalledWith(created));
  expect(listCliInstallations).toHaveBeenCalledWith('ws1');
  expect(createWorkspaceAgent).toHaveBeenCalledWith('ws1', expect.objectContaining({
    cliInstallationId: 'desk-1', sourceTemplateId: 'global:planner', preferredModelId: undefined,
  }));
});
