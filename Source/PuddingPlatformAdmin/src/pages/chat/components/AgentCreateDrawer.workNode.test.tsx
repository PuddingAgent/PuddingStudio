import { useAccess } from '@umijs/max';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import {
  createWorkspaceAgent,
  discoverCliTools,
  getWorkspace,
  listCapabilities,
  listCliSourceModels,
  listGlobalAgentTemplates,
  listWorkspaceAgents,
} from '@/services/platform/api';
import { listDistributedNodes } from '@/services/platform/distributedNodesApi';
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
  listWorkspaceAgents: jest.fn(),
}));
jest.mock('@/services/platform/distributedNodesApi', () => {
  const actual = jest.requireActual('@/services/platform/distributedNodesApi');
  return {
    ...actual,
    listDistributedNodes: jest.fn(),
  };
});
jest.mock('../client/agentChatApi', () => ({
  saveAgentAccessLevel: jest.fn(),
}));
jest.mock('@/hooks/useChatModelCatalog', () => ({
  useChatModelCatalog: () => ({
    loading: false,
    groups: [],
  }),
}));

describe('AgentCreateDrawer 工作节点必选与置灰校验', () => {
  beforeEach(() => {
    jest.clearAllMocks();
    (useAccess as jest.Mock).mockReturnValue({ canAdmin: true });
    (discoverCliTools as jest.Mock).mockResolvedValue([]);
    (listCliSourceModels as jest.Mock).mockResolvedValue({});
    (listGlobalAgentTemplates as jest.Mock).mockResolvedValue([]);
    (getWorkspace as jest.Mock).mockResolvedValue({
      workspaceId: 'ws1',
      projectBasePath: null,
      effectiveWorkspaceRoot: null,
    });
    (listCapabilities as jest.Mock).mockResolvedValue([
      {
        id: 1,
        capabilityId: 'cap-read',
        name: '基础只读',
        toolName: 'read',
        requiresShellExecution: false,
        requiresFileWrite: false,
        requiresNetworkAccess: false,
        isEnabled: true,
        sortOrder: 1,
      },
    ]);
    (listWorkspaceAgents as jest.Mock).mockResolvedValue([
      { agentId: 'agent-busy', name: '代码助手', displayName: '代码助手' },
    ]);
    (saveAgentAccessLevel as jest.Mock).mockResolvedValue(true);
    (createWorkspaceAgent as jest.Mock).mockResolvedValue({
      agentId: 'new-agent',
      name: '节点测试助手',
    });
    (listDistributedNodes as jest.Mock).mockResolvedValue({
      enabled: true,
      local: 'local',
      nodes: [
        {
          nodeId: 'node-online-idle',
          name: 'Ubuntu-空闲',
          os: 'linux',
          capabilities: { os: 'linux', arch: 'x64' },
          state: 'Online',
          lastHeartbeat: '2026-12-30T00:00:00Z',
          generation: 1,
          rttMs: 14,
          agentId: null,
          selectable: true,
          draining: false,
        },
        {
          nodeId: 'node-occupied',
          name: 'Win-已占用',
          os: 'windows',
          capabilities: { os: 'windows', arch: 'x64' },
          state: 'Online',
          lastHeartbeat: '2026-12-30T00:00:00Z',
          generation: 1,
          rttMs: 10,
          agentId: 'agent-busy',
          selectable: false,
          draining: false,
        },
        {
          nodeId: 'node-offline',
          name: 'Mac-离线',
          os: 'macos',
          capabilities: { os: 'macos', arch: 'arm64' },
          state: 'Offline',
          lastHeartbeat: null,
          generation: 1,
          rttMs: null,
          agentId: null,
          selectable: false,
          draining: false,
        },
        {
          nodeId: 'node-drain',
          name: 'Linux-维护',
          os: 'linux',
          capabilities: { os: 'linux', arch: 'arm64' },
          state: 'Draining',
          lastHeartbeat: null,
          generation: 1,
          rttMs: null,
          agentId: null,
          selectable: false,
          draining: true,
        },
      ],
    });
  });

  it('默认预选推荐的在线空闲节点，并将离线/Drain/已占用节点置灰', async () => {
    const onCreated = jest.fn();
    render(<AgentCreateDrawer workspaceId="ws1" onClose={jest.fn()} onCreated={onCreated} />);

    await waitFor(() => expect(listDistributedNodes).toHaveBeenCalledWith('ws1'));

    const combo = screen.getByRole('combobox', { name: '工作节点' });
    fireEvent.mouseDown(combo);

    const occupied = await screen.findByText('Win-已占用');
    const offline = screen.getByText('Mac-离线');
    const draining = screen.getByText('Linux-维护');
    expect(occupied.closest('.ant-select-item-option')?.className).toContain(
      'ant-select-item-option-disabled',
    );
    expect(offline.closest('.ant-select-item-option')?.className).toContain(
      'ant-select-item-option-disabled',
    );
    expect(draining.closest('.ant-select-item-option')?.className).toContain(
      'ant-select-item-option-disabled',
    );

    fireEvent.change(screen.getByLabelText('名称'), { target: { value: '节点测试助手' } });
    const submitBtn = screen.getByRole('button', { name: '创建并开始对话' }) as HTMLButtonElement;
    await waitFor(() => expect(submitBtn.disabled).toBe(false));
    fireEvent.click(submitBtn);

    await waitFor(() => expect(onCreated).toHaveBeenCalledTimes(1));
    expect(createWorkspaceAgent).toHaveBeenCalledWith(
      'ws1',
      expect.objectContaining({
        name: '节点测试助手',
        nodeBinding: 'node-online-idle',
      }),
    );
  });

  it('切换到 Codex 时提示所选节点缺少工具，支持一键改用本机', async () => {
    (discoverCliTools as jest.Mock).mockResolvedValue([
      { driver: 'codex', name: 'Codex', installed: true, supported: true, canEnable: true, installations: [] },
    ]);
    render(<AgentCreateDrawer workspaceId="ws1" onClose={jest.fn()} onCreated={jest.fn()} />);
    await screen.findByText(/Ubuntu-空闲 ·/);
    expect(screen.queryByText(/该节点未检测到/)).toBeNull();
    fireEvent.click(screen.getByText('本机 CLI 工具'));
    fireEvent.click(await screen.findByRole('button', { name: /Codex/ }));
    expect(await screen.findByText(/该节点未检测到 Codex/)).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: '改用本机' }));
    expect(screen.queryByText(/该节点未检测到/)).toBeNull();
    fireEvent.mouseDown(screen.getByRole('combobox', { name: '工作节点' }));
    expect((await screen.findAllByText('缺少对应 CLI')).length).toBeGreaterThan(0);
  });

  it('清空工作节点后禁止提交并展示必填校验错误', async () => {
    render(<AgentCreateDrawer workspaceId="ws1" onClose={jest.fn()} onCreated={jest.fn()} />);

    await waitFor(() => expect(listDistributedNodes).toHaveBeenCalledWith('ws1'));
    fireEvent.change(screen.getByLabelText('名称'), { target: { value: '未选节点助手' } });

    const clearBtn = document.querySelector('.ant-select-clear');
    expect(clearBtn).not.toBeNull();
    fireEvent.mouseDown(clearBtn as Element);

    const submitBtn = screen.getByRole('button', { name: '创建并开始对话' }) as HTMLButtonElement;
    await waitFor(() => expect(submitBtn.disabled).toBe(false));
    fireEvent.click(submitBtn);

    expect(await screen.findByText('请选择工作节点')).toBeTruthy();
    expect(createWorkspaceAgent).not.toHaveBeenCalled();
  });
});
