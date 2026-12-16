import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import { createWorkspaceAgent, discoverCliTools, listGlobalAgentTemplates } from '@/services/platform/api';
import AgentCreateDrawer from './AgentCreateDrawer';

jest.mock('@/services/platform/api', () => ({
  createWorkspaceAgent: jest.fn(),
  discoverCliTools: jest.fn(),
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
  (discoverCliTools as jest.Mock).mockResolvedValue([{ driver: 'dsh', name: 'DSH', installed: true, supported: true, canEnable: true, installations: [{ installationId: 'desk-1', name: '本机 DSH', driver: 'dsh', tools: [] }] }]);
  (listGlobalAgentTemplates as jest.Mock).mockResolvedValue([
    { templateId: 'planner', name: '规划师', description: '拆解需求', isEnabled: true },
    { templateId: 'reviewer', name: '审查员', description: '审查结果', isEnabled: true },
  ]);
  (createWorkspaceAgent as jest.Mock).mockResolvedValue(created);
});

test('角色模板与模型在当前工作区创建，成功后交回服务端实例', async () => {
  const onCreated = jest.fn();
  render(<AgentCreateDrawer workspaceId="ws1" onClose={jest.fn()} onCreated={onCreated} />);
  await select('角色模板', '规划师');
  expect((screen.getByLabelText('职责描述') as HTMLTextAreaElement).value).toBe('拆解需求');
  fireEvent.change(screen.getByLabelText('名称'), { target: { value: '  规划  ' } });
  await select('对话模型', 'Chat 1');
  fireEvent.click(screen.getByRole('button', { name: '创建并开始对话' }));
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
  fireEvent.change(screen.getByLabelText('名称'), { target: { value: '助手' } });
  fireEvent.change(screen.getByLabelText('职责描述'), { target: { value: '按周复核' } });
  const submit = screen.getByRole('button', { name: '创建并开始对话' });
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
  render(<AgentCreateDrawer workspaceId="ws1" onClose={jest.fn()} onCreated={jest.fn()} />);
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
  await select('角色模板', '规划师');
  await select('对话模型', 'Chat 1');
  fireEvent.click(screen.getByText('本机 CLI 工具'));
  fireEvent.click(await screen.findByRole('button', { name: /DSH/ }));
  fireEvent.change(screen.getByLabelText('名称'), { target: { value: 'CLI 规划' } });
  fireEvent.click(screen.getByRole('button', { name: '创建并开始对话' }));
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
  fireEvent.click(screen.getByRole('button', { name: '创建并开始对话' }));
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

