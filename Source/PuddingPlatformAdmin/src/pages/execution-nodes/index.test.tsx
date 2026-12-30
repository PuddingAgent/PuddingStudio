import { useAccess, useLocation } from '@umijs/max';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { App } from 'antd';
import * as React from 'react';
import { listWorkspaceAgents, listWorkspaces } from '@/services/platform/api';
import {
  createDistributedNodePair,
  listDistributedNodes,
  rebindAgentNode,
  renameDistributedNode,
  revokeDistributedNode,
  setDistributedNodeDrain,
} from '@/services/platform/distributedNodesApi';
import ExecutionNodesPage from './index';

jest.mock('@umijs/max', () => ({
  useAccess: jest.fn(),
  useLocation: jest.fn(),
}));

jest.mock('@/services/platform/api', () => ({
  listWorkspaces: jest.fn(),
  listWorkspaceAgents: jest.fn(),
}));

jest.mock('@/services/platform/distributedNodesApi', () => {
  const actual = jest.requireActual('@/services/platform/distributedNodesApi');
  return {
    ...actual,
    listDistributedNodes: jest.fn(),
    rebindAgentNode: jest.fn(),
    createDistributedNodePair: jest.fn(),
    renameDistributedNode: jest.fn(),
    setDistributedNodeDrain: jest.fn(),
    revokeDistributedNode: jest.fn(),
  };
});

const sampleNodes = [
  {
    nodeId: '11111111-1111-1111-1111-111111111111',
    name: 'Ubuntu-Build',
    os: 'linux',
    capabilities: { os: 'linux', arch: 'x64', shell: 'bash', git: 'true' },
    state: 'Online',
    lastHeartbeat: new Date(Date.now() - 15_000).toISOString(),
    generation: 2,
    rttMs: 18,
    agentId: 'agent-1',
    selectable: false,
    draining: false,
  },
  {
    nodeId: '22222222-2222-2222-2222-222222222222',
    name: 'Win-Idle',
    os: 'windows',
    capabilities: { os: 'windows', arch: 'x64', shell: 'pwsh', git: 'true' },
    state: 'Online',
    lastHeartbeat: new Date(Date.now() - 40_000).toISOString(),
    generation: 1,
    rttMs: 10,
    agentId: null,
    selectable: true,
    draining: false,
  },
  {
    nodeId: '33333333-3333-3333-3333-333333333333',
    name: 'Mac-Drain',
    os: 'macos',
    capabilities: { os: 'macos', arch: 'arm64', shell: 'sh' },
    state: 'Draining',
    lastHeartbeat: null,
    generation: 1,
    rttMs: null,
    agentId: null,
    selectable: false,
    draining: true,
  },
];

function renderPage() {
  return render(
    <App>
      <ExecutionNodesPage />
    </App>,
  );
}

// 大表格上反复计算全页可访问名称会拖慢 jsdom。按按钮文案定位，仍检查原生按钮状态。
function buttonsWithText(label: string | RegExp) {
  return screen.getAllByText(label).map((item) => item.closest('button'))
    .filter((button): button is HTMLButtonElement => !!button);
}

describe('ExecutionNodesPage 工作节点管理页', () => {
  beforeEach(() => {
    jest.clearAllMocks();
    (useAccess as jest.Mock).mockReturnValue({ canAdmin: true });
    (useLocation as jest.Mock).mockReturnValue({ search: '' });
    (listWorkspaces as jest.Mock).mockResolvedValue([
      { workspaceId: 'default', name: '默认工作区' },
    ]);
    (listWorkspaceAgents as jest.Mock).mockResolvedValue([
      { agentId: 'agent-1', name: '后端助手', displayName: '后端助手' },
    ]);
    (listDistributedNodes as jest.Mock).mockResolvedValue({
      enabled: true,
      local: 'local',
      nodes: sampleNodes,
    });
    (createDistributedNodePair as jest.Mock).mockResolvedValue({
      joinCommand: "echo 'TOKEN_123' | pudding-noded --endpoint http://10.0.0.2:8211 --token-stdin",
      expiresAt: new Date(Date.now() + 15 * 60 * 1000).toISOString(),
    });
    (renameDistributedNode as jest.Mock).mockResolvedValue(undefined);
    (rebindAgentNode as jest.Mock).mockResolvedValue(undefined);
    (setDistributedNodeDrain as jest.Mock).mockResolvedValue(undefined);
    (revokeDistributedNode as jest.Mock).mockResolvedValue(undefined);
  });

  it('渲染节点列表、能力摘要、绑定智能体及开关状态', async () => {
    renderPage();

    expect(await screen.findByText('Ubuntu-Build')).toBeTruthy();
    expect(screen.getByText('Win-Idle')).toBeTruthy();
    expect(screen.getByText('Mac-Drain')).toBeTruthy();
    expect(screen.getByText('Linux / x64')).toBeTruthy();
    expect(screen.getByText('Windows / x64')).toBeTruthy();
    expect(screen.getByText('终端: bash')).toBeTruthy();
    expect(screen.getByText('后端助手')).toBeTruthy();
    expect(screen.getByTestId('distributed-nodes-enabled-tag').textContent).toBe('已启用');
  });

  it('未启用分布式节点时展示只读关闭提示并禁用生成加入命令', async () => {
    (listDistributedNodes as jest.Mock).mockResolvedValue({
      enabled: false,
      local: 'local',
      nodes: [],
    });

    renderPage();

    expect(await screen.findByText('分布式工作节点当前未启用')).toBeTruthy();
    expect(screen.getByTestId('distributed-nodes-enabled-tag').textContent).toBe('未启用（默认关闭）');
    const [joinBtn] = buttonsWithText('生成加入命令');
    expect(joinBtn.disabled).toBe(true);
  });

  it('普通成员进入时为只读状态，禁止生成命令和写操作', async () => {
    (useAccess as jest.Mock).mockReturnValue({ canAdmin: false });

    renderPage();

    expect(await screen.findByTestId('execution-nodes-readonly-banner')).toBeTruthy();
    expect(await screen.findByText('Ubuntu-Build')).toBeTruthy();

    const [joinBtn] = buttonsWithText('生成加入命令');
    expect(joinBtn.disabled).toBe(true);
    const renameButtons = buttonsWithText('重命名');
    expect(renameButtons).toHaveLength(sampleNodes.length);
    expect(renameButtons.every((b) => b.disabled)).toBe(true);
    expect(screen.queryByLabelText(/绑定智能体|改绑智能体|解绑智能体/)).toBeNull();
  });

  it('绑定空闲节点时提示 CLI 不匹配，提交后刷新绑定列表', async () => {
    (listWorkspaceAgents as jest.Mock).mockResolvedValue([
      { agentId: 'a2', name: '代码助手', cliDriver: 'codex' },
      { agentId: 'a3', name: '冻结助手', isFrozen: true },
    ]);
    renderPage();
    fireEvent.click(await screen.findByLabelText('绑定智能体 · Win-Idle'));
    expect((screen.getByLabelText('绑定智能体 · Mac-Drain') as HTMLButtonElement).disabled).toBe(true);
    fireEvent.mouseDown(await screen.findByLabelText('选择智能体', { selector: 'input' }));
    const option = await screen.findByText('代码助手 · 本机 · 缺少 Codex', { selector: '.ant-select-item-option-content' });
    expect(screen.queryByText(/冻结助手/)).toBeNull();
    fireEvent.click(option);
    expect(await screen.findByText(/该节点未检测到 Codex/)).toBeTruthy();
    (listDistributedNodes as jest.Mock).mockResolvedValueOnce({
      enabled: true, local: 'local', nodes: [{ ...sampleNodes[1], agentId: 'a2', selectable: false }],
    });
    fireEvent.click(screen.getByText('确认绑定'));
    expect(await screen.findByLabelText('解绑智能体 · Win-Idle')).toBeTruthy();
    expect(rebindAgentNode).toHaveBeenCalledWith('default', 'a2', sampleNodes[1].nodeId);
  });

  it('改绑只发送一次目标节点更新，在线 Git 冲突不提供强制切换', async () => {
    (rebindAgentNode as jest.Mock).mockRejectedValueOnce({
      response: { status: 409, data: { message: '请检查 Git 状态并提交或暂存改动。' } },
    });
    renderPage();
    fireEvent.click(await screen.findByLabelText('改绑智能体 · Ubuntu-Build'));
    fireEvent.mouseDown(screen.getByLabelText('目标工作节点', { selector: 'input' }));
    fireEvent.click(await screen.findByText('Win-Idle', { selector: '.ant-select-item-option-content' }));
    fireEvent.click(screen.getByText('确认改绑'));
    expect(await screen.findByText(/请检查 Git 状态/)).toBeTruthy();
    expect(rebindAgentNode).toHaveBeenCalledTimes(1);
    expect(rebindAgentNode).toHaveBeenCalledWith('default', 'agent-1', sampleNodes[1].nodeId);
    expect(screen.queryByText('强制解绑')).toBeNull();
  });

  it('原节点失联 409 后须二次确认才强制解绑，服务不支持时提示恢复办法', async () => {
    (listDistributedNodes as jest.Mock)
      .mockResolvedValueOnce({ enabled: true, local: 'local', nodes: [sampleNodes[0]] })
      .mockResolvedValue({ enabled: true, local: 'local', nodes: [{ ...sampleNodes[0], state: 'Revoked' }] });
    const conflict = { response: { status: 409, data: { message: '原节点已吊销' } } };
    (rebindAgentNode as jest.Mock).mockRejectedValueOnce(conflict).mockRejectedValueOnce(conflict);
    renderPage();
    fireEvent.click(await screen.findByLabelText('解绑智能体 · Ubuntu-Build'));
    fireEvent.click(screen.getByText('确认解绑'));
    expect(rebindAgentNode).toHaveBeenCalledWith('default', 'agent-1', 'local');
    fireEvent.click(await screen.findByText('强制解绑', {}, { timeout: 10000 }));
    expect(await screen.findByText(/未提交的改动不会带回本机/)).toBeTruthy();
    expect(rebindAgentNode).toHaveBeenCalledTimes(1);
    fireEvent.click(screen.getByText('确认强制解绑'));
    expect(await screen.findByText(/强制解绑未完成/)).toBeTruthy();
    expect(rebindAgentNode).toHaveBeenLastCalledWith('default', 'agent-1', 'local', true);
    expect(screen.getByText('刷新列表')).toBeTruthy();
  });

  it('管理员可生成一行加入命令、复制命令并重新生成', async () => {
    const writeText = jest.fn().mockResolvedValue(undefined);
    Object.defineProperty(navigator, 'clipboard', {
      configurable: true,
      value: { writeText },
    });

    renderPage();
    await screen.findByText('Ubuntu-Build');

    fireEvent.click(buttonsWithText('生成加入命令')[0]);

    const cmdBlock = await screen.findByTestId('pair-join-command');
    expect(cmdBlock.textContent).toContain('pudding-noded --endpoint http://10.0.0.2:8211 --token-stdin');
    expect(screen.getByTestId('pair-countdown').textContent).toMatch(/分/);

    fireEvent.click(buttonsWithText('复制命令')[0]);
    await waitFor(() =>
      expect(writeText).toHaveBeenCalledWith(
        "echo 'TOKEN_123' | pudding-noded --endpoint http://10.0.0.2:8211 --token-stdin",
      ),
    );
    expect((await screen.findByText('已复制')).closest('button')).toBeTruthy();

    (createDistributedNodePair as jest.Mock).mockResolvedValueOnce({
      joinCommand: "echo 'TOKEN_456' | pudding-noded --endpoint http://10.0.0.2:8211 --token-stdin",
      expiresAt: new Date(Date.now() + 15 * 60 * 1000).toISOString(),
    });
    fireEvent.click(buttonsWithText('重新生成')[0]);
    await waitFor(() =>
      expect(screen.getByTestId('pair-join-command').textContent).toContain('TOKEN_456'),
    );
  });

  it('管理员可执行重命名、Drain 切换与吊销确认', async () => {
    renderPage();
    await screen.findByText('Ubuntu-Build');

    // 重命名第一个节点
    fireEvent.click(buttonsWithText('重命名')[0]);
    const input = await screen.findByLabelText('节点名称');
    fireEvent.change(input, { target: { value: 'Ubuntu-Primary' } });
    fireEvent.click(buttonsWithText(/^保\s*存$/)[0]);
    await waitFor(() =>
      expect(renameDistributedNode).toHaveBeenCalledWith(
        'default',
        '11111111-1111-1111-1111-111111111111',
        'Ubuntu-Primary',
      ),
    );

    // Drain 切换
    fireEvent.click(buttonsWithText('Drain')[0]);
    await waitFor(() =>
      expect(setDistributedNodeDrain).toHaveBeenCalledWith(
        'default',
        '11111111-1111-1111-1111-111111111111',
        true,
      ),
    );

    // 吊销（二次确认）
    fireEvent.click(buttonsWithText(/^吊\s*销$/)[0]);
    const confirmBtn = await screen.findByText('确认吊销');
    await act(async () => {
      fireEvent.click(confirmBtn);
    });
    await waitFor(() =>
      expect(revokeDistributedNode).toHaveBeenCalledWith(
        'default',
        '11111111-1111-1111-1111-111111111111',
      ),
    );
  });
});
