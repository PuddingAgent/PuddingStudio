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
      joinCommand: "echo 'TOKEN_123' | pudding-noded --transport tls --endpoint https://10.0.0.2:8211 --token-stdin",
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
    expect(buttonsWithText(/^吊\s*销$/).every((button) => button.disabled)).toBe(true);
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

  it('三种入网方式共用一次签发，安装脚本与配对码分开复制，直连可重新生成', async () => {
    const writeText = jest.fn().mockResolvedValue(undefined);
    Object.defineProperty(navigator, 'clipboard', {
      configurable: true,
      value: { writeText },
    });

    renderPage();
    await screen.findByText('Ubuntu-Build');

    fireEvent.click(buttonsWithText('生成加入命令')[0]);

    const cmdBlock = await screen.findByTestId('pair-join-command');
    expect(screen.getByText('已启用加密传输（TLS）')).toBeTruthy();
    expect(screen.queryByText(/明文传输/)).toBeNull();
    expect(screen.getByText('https://10.0.0.2:8211')).toBeTruthy();
    expect(cmdBlock.textContent).toContain('/raid10/pudding-node/node-a/systemd.sh --user install node-a');
    expect(cmdBlock.textContent).not.toContain('TOKEN_123');
    fireEvent.click(buttonsWithText('复制配对码')[0]);
    await waitFor(() => expect(writeText).toHaveBeenCalledWith('TOKEN_123'));
    fireEvent.click(screen.getByText('Windows · 计划任务'));
    const windows = screen.getByTestId('pair-join-command').textContent;
    expect(windows).toContain('install.ps1 -Package');
    expect(windows).toContain('-AsSecureString');
    expect(windows).not.toContain('TOKEN_123');
    fireEvent.click(buttonsWithText('复制命令')[0]);
    await waitFor(() => expect(writeText).toHaveBeenLastCalledWith(windows));
    fireEvent.click(screen.getByText('开发直连'));
    expect(createDistributedNodePair).toHaveBeenCalledTimes(1);
    expect(screen.getByTestId('pair-join-command').textContent).toContain('pudding-noded --transport tls --endpoint https://10.0.0.2:8211 --token-stdin');
    expect(screen.getByTestId('pair-countdown').textContent).toMatch(/分/);

    fireEvent.click(buttonsWithText('复制命令')[0]);
    await waitFor(() =>
      expect(writeText).toHaveBeenCalledWith(
        "echo 'TOKEN_123' | pudding-noded --transport tls --endpoint https://10.0.0.2:8211 --token-stdin",
      ),
    );
    expect((await screen.findByText('已复制')).closest('button')).toBeTruthy();

    (createDistributedNodePair as jest.Mock).mockResolvedValueOnce({
      joinCommand: "echo 'TOKEN_456' | pudding-noded --transport tls --endpoint https://10.0.0.2:8211 --token-stdin",
      expiresAt: new Date(Date.now() + 15 * 60 * 1000).toISOString(),
    });
    fireEvent.click(buttonsWithText('重新生成')[0]);
    await waitFor(() =>
      expect(screen.getByTestId('pair-join-command').textContent).toContain('TOKEN_456'),
    );
    expect(screen.queryByText(/TOKEN_123/)).toBeNull();
    fireEvent.click(buttonsWithText(/^完\s*成$/)[0]);
    await waitFor(() => expect(screen.queryByText(/TOKEN_456/)).toBeNull());
  });

  it.each([
    ['mtls', 'https', '已启用双向证书认证（mTLS）'],
    ['plain', 'http', '当前使用明文传输，仅限可信局域网'],
  ])('按加入命令显示 %s 的实际地址和传输提示', async (mode, scheme, label) => {
    const endpoint = `${scheme}://10.0.0.2:8555`;
    const joinCommand = `echo 'YWFh+/0=' | pudding-noded --transport ${mode} --endpoint ${endpoint} --token-stdin`;
    (createDistributedNodePair as jest.Mock).mockResolvedValueOnce({
      joinCommand,
      expiresAt: new Date(Date.now() + 60_000).toISOString(),
    });
    renderPage();
    await screen.findByText('Ubuntu-Build');
    fireEvent.click(buttonsWithText('生成加入命令')[0]);
    expect(await screen.findByText(label)).toBeTruthy();
    expect(screen.getByText(endpoint)).toBeTruthy();
    fireEvent.click(screen.getByText('开发直连'));
    expect(screen.getByTestId('pair-join-command').textContent).toContain(joinCommand);
  });

  it.each(['tls --endpoint http', 'mtls --endpoint http', 'plain --endpoint https'])(
    '不展示传输方式与地址不一致的命令或配对码（%s）',
    async (args) => {
      (createDistributedNodePair as jest.Mock).mockResolvedValueOnce({
        joinCommand: `echo 'INVALID_CODE' | pudding-noded --transport ${args}://10.0.0.2:8211 --token-stdin`,
        expiresAt: new Date(Date.now() + 60_000).toISOString(),
      });
      renderPage();
      await screen.findByText('Ubuntu-Build');
      fireEvent.click(buttonsWithText('生成加入命令')[0]);
      expect(await screen.findByText(/无法核对加入地址/)).toBeTruthy();
      expect(screen.queryByTestId('pair-join-command')).toBeNull();
      expect(screen.queryByText(/INVALID_CODE/)).toBeNull();
      expect(screen.queryByText('复制配对码')).toBeNull();
    },
  );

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
    fireEvent.click(buttonsWithText('暂停派单')[0]);
    await waitFor(() =>
      expect(setDistributedNodeDrain).toHaveBeenCalledWith(
        'default',
        '11111111-1111-1111-1111-111111111111',
        true,
      ),
    );

    // 吊销（二次确认）
    fireEvent.click(buttonsWithText(/^吊\s*销$/)[0]);
    await screen.findByText('确认吊销');
    const [confirmBtn] = buttonsWithText('确认吊销');
    expect(screen.getByText(/受影响的智能体.*1 个（后端助手）/)).toBeTruthy();
    expect(screen.getByText(/正在执行的操作.*数量未知/)).toBeTruthy();
    expect(confirmBtn.disabled).toBe(true);
    const confirmation = screen.getByLabelText('输入节点名称确认吊销');
    fireEvent.change(confirmation, { target: { value: 'ubuntu-build' } });
    expect(confirmBtn.disabled).toBe(true);
    expect(revokeDistributedNode).not.toHaveBeenCalled();
    fireEvent.change(confirmation, { target: { value: 'Ubuntu-Build' } });
    expect(confirmBtn.disabled).toBe(false);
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

  it('签发失败可以重试，不显示过期或无法识别的命令', async () => {
    (createDistributedNodePair as jest.Mock)
      .mockRejectedValueOnce(new Error('failed'))
      .mockResolvedValueOnce({
        joinCommand: 'expired-secret',
        expiresAt: new Date(Date.now() - 1000).toISOString(),
      })
      .mockResolvedValueOnce({
        joinCommand: 'unknown-secret',
        expiresAt: new Date(Date.now() + 60_000).toISOString(),
      });
    renderPage();
    await screen.findByText('Ubuntu-Build');
    fireEvent.click(buttonsWithText('生成加入命令')[0]);
    fireEvent.click(await screen.findByText(/^重\s*试$/));
    expect(await screen.findByText(/配对码已过期/)).toBeTruthy();
    expect(screen.queryByText(/expired-secret/)).toBeNull();
    fireEvent.click(buttonsWithText('重新生成')[0]);
    expect(await screen.findByText(/无法核对加入地址/)).toBeTruthy();
    expect(screen.queryByText(/unknown-secret/)).toBeNull();
    expect(screen.queryByTestId('pair-join-command')).toBeNull();
  });

  it.each([
    [0, 'systemctl --user stop', 'bash ./systemd.sh --user uninstall'],
    [1, '任务计划程序', 'install.ps1 -Uninstall -DataDir'],
  ] as const)('按系统显示升级和下线步骤，复制命令不使用显示名（行 %i）', async (index, upgrade, uninstall) => {
    const writeText = jest.fn().mockResolvedValue(undefined);
    Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText } });
    renderPage();
    await screen.findByText('Ubuntu-Build');
    fireEvent.click(buttonsWithText('升级/卸载指引')[index]);
    expect(await screen.findByText(new RegExp(upgrade))).toBeTruthy();
    expect(screen.getByText(/不重新配对/)).toBeTruthy();
    fireEvent.click(screen.getByText('卸载与重新入网'));
    expect(screen.getByText(/暂停派单，等待/)).toBeTruthy();
    expect(screen.getByText(/改绑到其他节点/)).toBeTruthy();
    expect(screen.getByText(/原身份将永久失效/)).toBeTruthy();
    fireEvent.click(buttonsWithText('复制卸载命令')[0]);
    await waitFor(() => expect(writeText).toHaveBeenCalledWith(expect.stringContaining(uninstall)));
    expect(writeText.mock.calls[0][0]).not.toContain(sampleNodes[index].name);
    expect(revokeDistributedNode).not.toHaveBeenCalled();
    expect(setDistributedNodeDrain).not.toHaveBeenCalled();
  });

  it('在途操作数大于零时未绑定的节点也须输入名称', async () => {
    (listDistributedNodes as jest.Mock).mockResolvedValue({
      enabled: true, local: 'local', nodes: [{ ...sampleNodes[1], selectable: false, activeRuns: 3 }],
    });
    renderPage();
    await screen.findByText('Win-Idle');
    fireEvent.click(buttonsWithText(/^吊\s*销$/)[0]);
    expect(await screen.findByText(/正在执行的操作.*3 项/)).toBeTruthy();
    expect(buttonsWithText('确认吊销')[0].disabled).toBe(true);
    fireEvent.change(screen.getByLabelText('输入节点名称确认吊销'), { target: { value: 'Win-Idle' } });
    fireEvent.click(buttonsWithText('确认吊销')[0]);
    await waitFor(() => expect(revokeDistributedNode).toHaveBeenCalledWith('default', sampleNodes[1].nodeId));
  });

  it('空闲节点在确认前被绑定，阻止吊销并提供刷新入口', async () => {
    renderPage();
    await screen.findByText('Win-Idle');
    fireEvent.click(buttonsWithText(/^吊\s*销$/)[1]);
    expect(await screen.findByText(/正在执行的操作.*0 项/)).toBeTruthy();
    expect(screen.queryByLabelText('输入节点名称确认吊销')).toBeNull();
    (listDistributedNodes as jest.Mock).mockResolvedValue({
      enabled: true, local: 'local', nodes: [{ ...sampleNodes[1], agentId: 'agent-1', selectable: false }],
    });
    fireEvent.click(buttonsWithText('确认吊销')[0]);
    expect(await screen.findByText(/节点或绑定情况已变化/)).toBeTruthy();
    expect(revokeDistributedNode).not.toHaveBeenCalled();
    fireEvent.click(screen.getByText('刷新列表'));
    expect(await screen.findByLabelText('解绑智能体 · Win-Idle')).toBeTruthy();
  });

  it('按状态与名称组合筛选，空结果一键清除，已吊销优先于暂停', async () => {
    (listDistributedNodes as jest.Mock).mockResolvedValue({
      enabled: true, local: 'local', nodes: [
        ...sampleNodes,
        { ...sampleNodes[1], nodeId: 'offline', name: 'Win-Lost', state: 'Offline' },
        { ...sampleNodes[1], nodeId: 'fenced', name: 'Win-Fenced', state: 'Fenced' },
        { ...sampleNodes[2], nodeId: 'revoked', name: 'Mac-Old', state: 'Revoked' },
      ],
    });
    renderPage();
    await screen.findByText('Win-Idle');
    fireEvent.click(screen.getByLabelText('离线'));
    expect(screen.getByText('Win-Lost')).toBeTruthy();
    expect(screen.queryByText('Win-Fenced')).toBeNull();
    fireEvent.click(screen.getByLabelText('异常'));
    expect(screen.getByText('Win-Fenced')).toBeTruthy();
    expect(screen.queryByText('Win-Idle')).toBeNull();
    fireEvent.click(screen.getByLabelText('暂停派单'));
    expect(screen.getByText('Mac-Drain')).toBeTruthy();
    expect(screen.queryByText('Mac-Old')).toBeNull();
    fireEvent.click(screen.getByLabelText('已吊销'));
    expect(screen.getByText('Mac-Old')).toBeTruthy();
    expect(buttonsWithText(/^吊\s*销$/)[0].disabled).toBe(true);
    fireEvent.change(screen.getByLabelText('搜索节点名称'), { target: { value: '  wIN ' } });
    fireEvent.click(screen.getByText('清除筛选'));
    expect(screen.getByText('Ubuntu-Build')).toBeTruthy();
    fireEvent.click(screen.getByLabelText('在线'));
    fireEvent.change(screen.getByLabelText('搜索节点名称'), { target: { value: ' wIN ' } });
    expect(screen.getByText('Win-Idle')).toBeTruthy();
    expect(screen.queryByText('Win-Lost')).toBeNull();
    expect(screen.queryByText('Ubuntu-Build')).toBeNull();
    expect(listDistributedNodes).toHaveBeenCalledTimes(1);
  });
});
