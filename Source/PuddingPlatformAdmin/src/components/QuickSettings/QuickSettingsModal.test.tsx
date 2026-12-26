import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import {
  DEFAULT_MCP_PERMISSION_GROUPS,
  MCP_PERMISSION_GROUPS,
  createMcpBinding,
  deleteMcpBinding,
  getMcpBindingConnection,
  getMcpServerSettings,
  listMcpBindings,
  resetMcpBinding,
  revokeMcpBinding,
  updateMcpBinding,
  updateMcpServerSettings,
} from '@/services/platform/mcpBindingsApi';
import { QuickSettingsModal } from './QuickSettingsModal';

jest.mock('@/services/platform/mcpBindingsApi', () => {
  const actual = jest.requireActual('@/services/platform/mcpBindingsApi');
  return {
    ...actual,
    getMcpServerSettings: jest.fn(),
    updateMcpServerSettings: jest.fn(),
    listMcpBindings: jest.fn(),
    getMcpBinding: jest.fn(),
    createMcpBinding: jest.fn(),
    updateMcpBinding: jest.fn(),
    resetMcpBinding: jest.fn(),
    revokeMcpBinding: jest.fn(),
    deleteMcpBinding: jest.fn(),
    getMcpBindingConnection: jest.fn(),
  };
});

const makeBinding = (overrides: Record<string, any> = {}) => ({
  agentId: 'mcp.11112222333344445555666677778888',
  workspaceId: 'ws-1',
  actorId: 'admin',
  displayName: 'WorkBuddy 助手',
  enabled: true,
  allowedHubPermissions: [...DEFAULT_MCP_PERMISSION_GROUPS],
  allowedToolPacks: [],
  budgetPolicy: { messageBudget: 16, hopBudget: 2 },
  tokenActive: true,
  createdAt: '2026-12-24T00:00:00Z',
  tokenIssuedAt: '2026-12-24T00:00:00Z',
  tokenRevokedAt: null,
  ...overrides,
});

const makeConnection = (overrides: Record<string, any> = {}) => ({
  agentId: 'mcp.11112222333344445555666677778888',
  workspaceId: 'ws-1',
  displayName: 'WorkBuddy 助手',
  allowedHubPermissions: [...DEFAULT_MCP_PERMISSION_GROUPS],
  enabled: true,
  tokenActive: true,
  listening: true,
  url: 'http://127.0.0.1:48080/mcp',
  httpToolsUrl: 'http://127.0.0.1:48080/api/local-hub/v1/tools/',
  mcpServers: {
    pudding: {
      type: 'http',
      url: 'http://127.0.0.1:48080/mcp',
      headers: { Authorization: 'Bearer {tokenOnce}' },
    },
  },
  instructions: '先调用 hub_whoami 核对身份',
  ...overrides,
});

const makeServerSettings = (overrides: Record<string, any> = {}) => ({
  port: 10596,
  defaultPort: 10596,
  bindAddress: '127.0.0.1',
  activeBindAddress: '127.0.0.1',
  activePort: 10596,
  listening: true,
  url: 'http://127.0.0.1:10596/mcp',
  portFromConfigFile: false,
  ...overrides,
});

const writeText = jest.fn();

beforeEach(() => {
  jest.resetAllMocks();
  writeText.mockResolvedValue(undefined);
  Object.defineProperty(navigator, 'clipboard', {
    configurable: true,
    value: { writeText },
  });
  (getMcpServerSettings as jest.Mock).mockResolvedValue(makeServerSettings());
});

describe('QuickSettingsModal & McpSharePanel', () => {
  it('supports reserved section navigation and creating a binding with one-time copyable secret', async () => {
    const createdBinding = makeBinding({
      displayName: 'Qwen 助手',
      allowedHubPermissions: [
        ...DEFAULT_MCP_PERMISSION_GROUPS,
        MCP_PERMISSION_GROUPS.TASK_MANAGE,
        MCP_PERMISSION_GROUPS.AGENT_MANAGE,
      ],
    });
    const createdConnection = makeConnection({
      displayName: 'Qwen 助手',
      allowedHubPermissions: createdBinding.allowedHubPermissions,
    });

    (listMcpBindings as jest.Mock).mockResolvedValue([]);
    (createMcpBinding as jest.Mock).mockResolvedValue({
      binding: createdBinding,
      tokenOnce: 'pdm_initial_secret_token',
      connection: createdConnection,
    });
    (getMcpBindingConnection as jest.Mock).mockResolvedValue(createdConnection);

    const { rerender } = render(
      <QuickSettingsModal
        open
        onClose={jest.fn()}
        workspaceId="ws-1"
        workspaceName="默认工作区"
      />,
    );

    // Empty state + service status visible even with zero bindings + reserved navigation
    expect(await screen.findByText('当前工作区还没有外部接入智能体')).toBeTruthy();
    expect(screen.getByTestId('mcp-service-status').textContent).toContain(
      '127.0.0.1:10596',
    );
    fireEvent.click(screen.getByRole('button', { name: /工作区常规/ }));
    expect(screen.getByText('工作区高频设置（预留分栏）')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: /MCP 共享/ }));

    // Open create form
    fireEvent.click(await screen.findByRole('button', { name: /创建第一个外部接入/ }));

    // Verify default permission checkboxes: identity locked, task manage & memory off
    const identityBox = screen.getByRole('checkbox', {
      name: '基础身份与目录',
    }) as HTMLInputElement;
    const peerBox = screen.getByRole('checkbox', {
      name: '同伴通信与委派',
    }) as HTMLInputElement;
    const taskManageBox = screen.getByRole('checkbox', {
      name: '任务管理与派发',
    }) as HTMLInputElement;
    const agentManageBox = screen.getByRole('checkbox', {
      name: '智能体管理',
    }) as HTMLInputElement;
    const memoryBox = screen.getByRole('checkbox', {
      name: '工作区记忆只读检索',
    }) as HTMLInputElement;

    expect(identityBox.checked).toBe(true);
    expect(identityBox.disabled).toBe(true);
    expect(peerBox.checked).toBe(true);
    expect(taskManageBox.checked).toBe(false);
    expect(agentManageBox.checked).toBe(false);
    expect(memoryBox.checked).toBe(false);

    expect(screen.queryByLabelText('协作跳数上限')).toBeNull();
    expect(screen.getByLabelText('允许直接发信').getAttribute('aria-checked')).toBe('true');

    // Fill name & enable task management
    fireEvent.change(screen.getByLabelText('名称'), {
      target: { value: 'Qwen 助手' },
    });
    fireEvent.click(taskManageBox);
    expect(agentManageBox.checked).toBe(false);
    fireEvent.click(agentManageBox);
    fireEvent.click(
      screen.getByRole('button', { name: '创建外部接入并生成密钥' }),
    );

    await waitFor(() =>
      expect(createMcpBinding).toHaveBeenCalledWith('ws-1', {
        displayName: 'Qwen 助手',
        enabled: true,
        allowedHubPermissions: [
          ...DEFAULT_MCP_PERMISSION_GROUPS,
          MCP_PERMISSION_GROUPS.TASK_MANAGE,
          MCP_PERMISSION_GROUPS.AGENT_MANAGE,
        ],
        budgetPolicy: { messageBudget: 16, hopBudget: 2 },
      }),
    );

    // Creating already returns connection; should NOT redundantly refetch connection
    expect(getMcpBindingConnection).not.toHaveBeenCalled();

    // One-time secret should now be available for copying with inline copied feedback
    const copyPromptBtn = (await screen.findByRole('button', {
      name: /复制接入提示词（含密钥）/,
    })) as HTMLButtonElement;
    expect(copyPromptBtn.disabled).toBe(false);

    fireEvent.click(copyPromptBtn);
    await waitFor(() => expect(writeText).toHaveBeenCalledTimes(1));
    expect(await screen.findByText('已复制接入提示词')).toBeTruthy();
    const copiedPrompt = writeText.mock.calls[0][0] as string;
    expect(copiedPrompt).toContain('pdm_initial_secret_token');
    expect(copiedPrompt).toContain('http://127.0.0.1:48080/mcp');
    expect(copiedPrompt).toContain('hub_task_create');
    expect(copiedPrompt).toContain('hub_agent_create');

    // Copy MCP JSON config
    fireEvent.click(screen.getByRole('button', { name: /复制 MCP JSON 配置/ }));
    await waitFor(() => expect(writeText).toHaveBeenCalledTimes(2));
    const copiedJson = JSON.parse(writeText.mock.calls[1][0] as string);
    expect(copiedJson.mcpServers.pudding.headers.Authorization).toBe(
      'Bearer pdm_initial_secret_token',
    );

    // Closing and reopening clears plaintext token from memory
    (listMcpBindings as jest.Mock).mockResolvedValue([createdBinding]);
    rerender(
      <QuickSettingsModal
        open={false}
        onClose={jest.fn()}
        workspaceId="ws-1"
        workspaceName="默认工作区"
      />,
    );
    rerender(
      <QuickSettingsModal
        open
        onClose={jest.fn()}
        workspaceId="ws-1"
        workspaceName="默认工作区"
      />,
    );

    const reopenedCopyBtn = (await screen.findByRole('button', {
      name: /复制接入提示词（含密钥）/,
    })) as HTMLButtonElement;
    expect(reopenedCopyBtn.disabled).toBe(true);
    expect(screen.getByText('明文密钥仅在新建或重置当次可复制')).toBeTruthy();
  });

  it('toggles enabled, updates permissions live, resets and revokes token, and shows unlistening state', async () => {
    const initial = makeBinding();
    const unlisteningConn = makeConnection({ listening: false, url: null });

    (getMcpServerSettings as jest.Mock).mockResolvedValue(
      makeServerSettings({ listening: false, activePort: null, url: null }),
    );
    (listMcpBindings as jest.Mock).mockResolvedValue([initial]);
    (getMcpBindingConnection as jest.Mock).mockResolvedValue(unlisteningConn);
    (updateMcpBinding as jest.Mock).mockImplementation(async (_ws, _id, patch) => ({
      ...initial,
      ...patch,
    }));
    (resetMcpBinding as jest.Mock).mockResolvedValue({
      binding: makeBinding({ tokenActive: true }),
      tokenOnce: 'pdm_reset_token_999',
      connection: makeConnection(),
    });
    (revokeMcpBinding as jest.Mock).mockResolvedValue(
      makeBinding({ tokenActive: false }),
    );

    render(
      <QuickSettingsModal open onClose={jest.fn()} workspaceId="ws-1" />,
    );

    // Endpoint unlistening notice
    expect(await screen.findByText('本机 MCP 监听未启动')).toBeTruthy();
    expect(screen.getByText('本机 MCP 服务当前未监听')).toBeTruthy();

    // Toggle enabled switch
    const enableSwitch = screen.getByRole('switch', { name: '外部接入开关' });
    fireEvent.click(enableSwitch);
    await waitFor(() =>
      expect(updateMcpBinding).toHaveBeenCalledWith('ws-1', initial.agentId, {
        enabled: false,
      }),
    );

    // Toggle memory search permission
    const memoryBox = screen.getByRole('checkbox', {
      name: '工作区记忆只读检索',
    });
    fireEvent.click(memoryBox);
    await waitFor(() =>
      expect(updateMcpBinding).toHaveBeenCalledWith('ws-1', initial.agentId, {
        allowedHubPermissions: [
          ...DEFAULT_MCP_PERMISSION_GROUPS,
          MCP_PERMISSION_GROUPS.MEMORY_SEARCH,
        ],
      }),
    );

    // Reset token -> becomes copyable with new secret
    const resetButtons = screen.getAllByRole('button', { name: /重置密钥/ });
    fireEvent.click(resetButtons[0]);
    fireEvent.click(await screen.findByRole('button', { name: '确认重置' }));
    await waitFor(() =>
      expect(resetMcpBinding).toHaveBeenCalledWith('ws-1', initial.agentId),
    );

    const copyBtnAfterReset = (await screen.findByRole('button', {
      name: /复制接入提示词（含密钥）/,
    })) as HTMLButtonElement;
    expect(copyBtnAfterReset.disabled).toBe(false);
    fireEvent.click(copyBtnAfterReset);
    await waitFor(() => expect(writeText).toHaveBeenCalledTimes(1));
    expect(writeText.mock.calls[0][0]).toContain('pdm_reset_token_999');

    // Revoke token -> clears secret and disables copy
    fireEvent.click(screen.getByRole('button', { name: /吊销密钥/ }));
    fireEvent.click(await screen.findByRole('button', { name: '确认吊销' }));
    await waitFor(() =>
      expect(revokeMcpBinding).toHaveBeenCalledWith('ws-1', initial.agentId),
    );
    expect(await screen.findByText('当前访问密钥已吊销')).toBeTruthy();
    expect(
      (
        screen.getByRole('button', {
          name: /复制接入提示词（含密钥）/,
        }) as HTMLButtonElement
      ).disabled,
    ).toBe(true);
  });

  it('deletes an external binding after confirmation and drops it from the list', async () => {
    const doomed = makeBinding({
      displayName: '已吊销外部接入',
      tokenActive: false,
    });
    (listMcpBindings as jest.Mock).mockResolvedValue([doomed]);
    (getMcpBindingConnection as jest.Mock).mockResolvedValue(
      makeConnection({ tokenActive: false }),
    );
    (deleteMcpBinding as jest.Mock).mockResolvedValue(undefined);

    render(
      <QuickSettingsModal open onClose={jest.fn()} workspaceId="ws-1" />,
    );

    fireEvent.click(await screen.findByRole('button', { name: /删除接入/ }));
    fireEvent.click(await screen.findByRole('button', { name: '确认删除' }));

    await waitFor(() =>
      expect(deleteMcpBinding).toHaveBeenCalledWith('ws-1', doomed.agentId),
    );
    await waitFor(() =>
      expect(screen.queryByRole('tab', { name: /已吊销外部接入/ })).toBeNull(),
    );
  });

  it('shows one actionable message when local management is denied and retries both reads', async () => {
    (listMcpBindings as jest.Mock).mockRejectedValueOnce({ status: 403 }).mockResolvedValue([]);
    (getMcpServerSettings as jest.Mock).mockRejectedValueOnce({ response: { status: 403 } });
    render(<QuickSettingsModal open onClose={jest.fn()} workspaceId="ws-1" />);
    expect(await screen.findByText('请在运行 Pudding 的电脑上管理 MCP 共享')).toBeTruthy();
    expect(screen.queryByText('读取外部接入列表失败')).toBeNull();
    expect(screen.queryByText('新建外部接入')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: '重新检查' }));
    expect(await screen.findByLabelText('MCP 监听端口')).toBeTruthy();
    expect(listMcpBindings).toHaveBeenCalledTimes(2);
    expect(getMcpServerSettings).toHaveBeenCalledTimes(2);
  });

  it('changes only the listening IP, warns before opening and switches back to local', async () => {
    (listMcpBindings as jest.Mock).mockResolvedValue([]);
    (updateMcpServerSettings as jest.Mock)
      .mockResolvedValueOnce(makeServerSettings({ bindAddress: '0.0.0.0', activeBindAddress: '0.0.0.0' }))
      .mockResolvedValueOnce(makeServerSettings());
    render(<QuickSettingsModal open onClose={jest.fn()} workspaceId="ws-1" />);
    const chooseAddress = async (label: string) => {
      const address = await screen.findByRole('combobox', { name: 'MCP 监听 IP' });
      fireEvent.mouseDown(address);
      fireEvent.click(await screen.findByText(label));
    };
    await chooseAddress('0.0.0.0 · 所有网卡');
    expect(await screen.findByText(/HTTP 不加密/)).toBeTruthy();
    fireEvent.keyDown(screen.getByLabelText('MCP 监听端口'), { key: 'Enter', keyCode: 13 });
    expect(updateMcpServerSettings).not.toHaveBeenCalled();
    expect(screen.getByTestId('mcp-service-status').textContent).toContain('127.0.0.1:10596');
    fireEvent.click(screen.getByRole('button', { name: '保存并开放所有网卡' }));
    expect(updateMcpServerSettings).toHaveBeenCalledWith('ws-1', 10596, '0.0.0.0');
    await waitFor(() => expect(screen.getByTestId('mcp-service-status').textContent).toContain('0.0.0.0:10596'));
    expect(screen.getByText(/局域网 IP/)).toBeTruthy();
    await chooseAddress('127.0.0.1 · 仅本机');
    fireEvent.click(screen.getByRole('button', { name: '保存监听设置' }));
    await waitFor(() => expect(screen.getByTestId('mcp-service-status').textContent).toContain('127.0.0.1:10596'));
    expect(updateMcpServerSettings).toHaveBeenLastCalledWith('ws-1', 10596, '127.0.0.1');
    expect(screen.queryByText(/HTTP 不加密/)).toBeNull();
  });

  it('rebinds the configured port after fallback without changing the draft', async () => {
    (listMcpBindings as jest.Mock).mockResolvedValue([]);
    (getMcpServerSettings as jest.Mock).mockResolvedValueOnce(
      makeServerSettings({ activePort: 54321 }),
    );
    (updateMcpServerSettings as jest.Mock).mockResolvedValue(makeServerSettings());
    render(<QuickSettingsModal open onClose={jest.fn()} workspaceId="ws-1" />);

    const save = await screen.findByRole('button', { name: '保存监听设置' }) as HTMLButtonElement;
    expect(save.disabled).toBe(false);
    fireEvent.click(save);
    expect(updateMcpServerSettings).toHaveBeenCalledWith('ws-1', 10596, '127.0.0.1');
    await waitFor(() => expect(screen.getByTestId('mcp-service-status').textContent).toContain('127.0.0.1:10596'));
    expect(save.disabled).toBe(true);
  });

  it('ignores stale list and port responses after switching workspace', async () => {
    let finishList!: (items: unknown[]) => void;
    let finishSettings!: (settings: unknown) => void;
    (listMcpBindings as jest.Mock)
      .mockReturnValueOnce(new Promise((resolve) => { finishList = resolve; }))
      .mockResolvedValueOnce([]);
    (getMcpServerSettings as jest.Mock)
      .mockReturnValueOnce(new Promise((resolve) => { finishSettings = resolve; }));
    const view = render(<QuickSettingsModal open onClose={jest.fn()} workspaceId="ws-1" />);
    view.rerender(<QuickSettingsModal open onClose={jest.fn()} workspaceId="ws-2" />);
    expect(await screen.findByText('当前工作区还没有外部接入智能体')).toBeTruthy();
    await act(async () => {
      finishList([makeBinding()]);
      finishSettings(makeServerSettings({ activePort: 54321 }));
    });
    expect(screen.queryByRole('tab', { name: /WorkBuddy/ })).toBeNull();
    expect(screen.getByTestId('mcp-service-status').textContent).toContain('127.0.0.1:10596');
    expect((listMcpBindings as jest.Mock).mock.calls[0][1].signal.aborted).toBe(true);
    expect((getMcpServerSettings as jest.Mock).mock.calls[0][1].signal.aborted).toBe(true);
  });

  it('drops a late failed save without refreshing the previous workspace', async () => {
    let rejectSave!: (error: unknown) => void;
    (listMcpBindings as jest.Mock).mockResolvedValue([]);
    (updateMcpServerSettings as jest.Mock)
      .mockReturnValueOnce(new Promise((_, reject) => { rejectSave = reject; }));
    const view = render(<QuickSettingsModal open onClose={jest.fn()} workspaceId="ws-1" />);
    fireEvent.change(await screen.findByLabelText('MCP 监听端口'), { target: { value: '10600' } });
    fireEvent.click(screen.getByRole('button', { name: '保存监听设置' }));
    expect(updateMcpServerSettings).toHaveBeenCalledTimes(1);
    view.rerender(<QuickSettingsModal open onClose={jest.fn()} workspaceId="ws-2" />);
    const input = await screen.findByLabelText('MCP 监听端口') as HTMLInputElement;
    expect(input.value).toBe('10596');
    expect(input.disabled).toBe(false);
    await act(async () => { rejectSave({ status: 409 }); });
    expect(screen.queryByText('修改监听设置失败')).toBeNull();
    expect(getMcpServerSettings).toHaveBeenCalledTimes(2);
  });

  it('blocks saving for a disabled listener and maps direct messaging to zero', async () => {
    const binding = makeBinding();
    (listMcpBindings as jest.Mock).mockResolvedValue([binding]);
    (getMcpBindingConnection as jest.Mock).mockResolvedValue(makeConnection());
    (getMcpServerSettings as jest.Mock).mockResolvedValue(
      makeServerSettings({ enabled: false, listening: false, activePort: null }),
    );
    (updateMcpBinding as jest.Mock).mockResolvedValue({
      ...binding, budgetPolicy: { messageBudget: 16, hopBudget: 0 },
    });
    render(<QuickSettingsModal open onClose={jest.fn()} workspaceId="ws-1" />);
    const save = await screen.findByRole('button', { name: '保存监听设置' }) as HTMLButtonElement;
    expect(save.disabled).toBe(true);
    fireEvent.click(screen.getByText('高级设置 · 消息与协作额度'));
    expect(screen.queryByLabelText('协作跳数上限')).toBeNull();
    fireEvent.click(screen.getByLabelText('允许直接发信'));
    fireEvent.click(screen.getByRole('button', { name: '保存额度' }));
    await waitFor(() => expect(updateMcpBinding).toHaveBeenCalledWith('ws-1', binding.agentId, {
      budgetPolicy: { messageBudget: 16, hopBudget: 0 },
    }));
  });

  it('surfaces port fallback warning, validates port range, handles 409 conflict, and invalidates connection cache on port update', async () => {
    const binding = makeBinding();
    (getMcpServerSettings as jest.Mock).mockResolvedValue(
      makeServerSettings({
        port: 10596,
        activePort: 54321,
        listening: true,
        url: 'http://127.0.0.1:54321/mcp',
        portFromConfigFile: true,
      }),
    );
    (listMcpBindings as jest.Mock).mockResolvedValue([binding]);
    (getMcpBindingConnection as jest.Mock)
      .mockResolvedValueOnce(
        makeConnection({ url: 'http://127.0.0.1:54321/mcp' }),
      )
      .mockResolvedValueOnce(
        makeConnection({ url: 'http://127.0.0.1:54322/mcp' }),
      )
      .mockResolvedValueOnce(
        makeConnection({ url: 'http://127.0.0.1:10600/mcp' }),
      );
    (updateMcpServerSettings as jest.Mock)
      .mockRejectedValueOnce({
        response: {
          status: 409,
          data: {
            title: '端口无法监听',
            detail: '端口 10599 无法监听（可能已被其他程序占用），已恢复到原端口。',
          },
        },
      })
      .mockResolvedValueOnce(
        makeServerSettings({
          port: 10600,
          activePort: 10600,
          listening: true,
          url: 'http://127.0.0.1:10600/mcp',
          portFromConfigFile: true,
        }),
      );

    render(
      <QuickSettingsModal open onClose={jest.fn()} workspaceId="ws-1" />,
    );

    // Fallback alert is clearly shown
    expect(
      await screen.findByText('固定端口 10596 被占用，已临时回落至 54321'),
    ).toBeTruthy();

    const portInput = screen.getByRole('spinbutton', { name: 'MCP 监听端口' });
    const savePortBtn = screen.getByRole('button', {
      name: '保存监听设置',
    }) as HTMLButtonElement;

    // Invalid decimal port shows validation message and disables submit
    fireEvent.change(portInput, { target: { value: '105.5' } });
    expect(
      await screen.findByText('端口号必须为整数（1–65535）。'),
    ).toBeTruthy();
    expect(savePortBtn.disabled).toBe(true);

    // Rollback can move the active listener even when the config hasn't changed.
    (getMcpServerSettings as jest.Mock).mockResolvedValueOnce(
      makeServerSettings({ activePort: 54322, url: 'http://127.0.0.1:54322/mcp' }),
    );
    fireEvent.change(portInput, { target: { value: '10599' } });
    expect(savePortBtn.disabled).toBe(false);
    fireEvent.click(savePortBtn);
    expect(
      await screen.findByText(
        '端口 10599 无法监听（可能已被其他程序占用），已恢复到原端口。',
      ),
    ).toBeTruthy();

    expect(await screen.findByText('http://127.0.0.1:54322/mcp')).toBeTruthy();
    expect(getMcpServerSettings).toHaveBeenCalledTimes(2);
    expect(screen.getByTestId('mcp-service-status').textContent).toContain('54322');
    expect((portInput as HTMLInputElement).value).toBe('10599');
    expect(screen.getByText('修改监听设置失败')).toBeTruthy();

    // Valid free port succeeds and invalidates cached connection to fetch new URL
    fireEvent.change(portInput, { target: { value: '10600' } });
    fireEvent.click(savePortBtn);
    await waitFor(() =>
      expect(updateMcpServerSettings).toHaveBeenLastCalledWith('ws-1', 10600, '127.0.0.1'),
    );
    await waitFor(() =>
      expect(getMcpBindingConnection).toHaveBeenCalledTimes(3),
    );
    expect(await screen.findByText('http://127.0.0.1:10600/mcp')).toBeTruthy();
  });

  it('caches connection across binding switches, supports keyboard tab switching, and offers retry on connection fetch error', async () => {
    const bindingA = makeBinding({
      agentId: 'mcp.aaa',
      displayName: '助手 A',
    });
    const bindingB = makeBinding({
      agentId: 'mcp.bbb',
      displayName: '助手 B',
    });

    (listMcpBindings as jest.Mock).mockResolvedValue([bindingA, bindingB]);
    (getMcpBindingConnection as jest.Mock).mockImplementation(
      async (_ws: string, agentId: string) => {
        if (agentId === 'mcp.aaa') {
          return makeConnection({ agentId: 'mcp.aaa', displayName: '助手 A' });
        }
        throw new Error('network error');
      },
    );

    render(
      <QuickSettingsModal open onClose={jest.fn()} workspaceId="ws-1" />,
    );

    // Initial load fetches binding A once
    expect(await screen.findByText('http://127.0.0.1:48080/mcp')).toBeTruthy();
    expect(getMcpBindingConnection).toHaveBeenCalledTimes(1);

    // Keyboard ArrowRight switches to binding B -> connection fetch fails and shows retry (not unlistening)
    const tabA = screen.getByRole('tab', { name: /助手 A/ });
    fireEvent.keyDown(tabA, { key: 'ArrowRight' });

    expect(await screen.findByText('读取接入端点失败')).toBeTruthy();
    expect(screen.queryByText('本机 MCP 监听未启动')).toBeNull();
    expect(getMcpBindingConnection).toHaveBeenCalledTimes(2);

    // Retry succeeds after resolving mock
    (getMcpBindingConnection as jest.Mock).mockResolvedValueOnce(
      makeConnection({
        agentId: 'mcp.bbb',
        displayName: '助手 B',
        url: 'http://127.0.0.1:48080/mcp',
      }),
    );
    fireEvent.click(screen.getByRole('button', { name: /重\s*试/ }));
    expect(await screen.findByText('http://127.0.0.1:48080/mcp')).toBeTruthy();
    expect(getMcpBindingConnection).toHaveBeenCalledTimes(3);

    // Switching back to A and then B reuses cached connections without new requests
    fireEvent.click(tabA);
    fireEvent.click(screen.getByRole('tab', { name: /助手 B/ }));
    expect(getMcpBindingConnection).toHaveBeenCalledTimes(3);
  });

  it('auto-expands preview when clipboard copy fails', async () => {
    const binding = makeBinding();
    (listMcpBindings as jest.Mock).mockResolvedValue([binding]);
    (getMcpBindingConnection as jest.Mock).mockResolvedValue(makeConnection());
    writeText.mockRejectedValue(new Error('denied'));

    render(
      <QuickSettingsModal open onClose={jest.fn()} workspaceId="ws-1" />,
    );

    const copyJsonBtn = await screen.findByRole('button', {
      name: /复制 MCP JSON 模板/,
    });
    const detailsEl = screen
      .getByText('查看接入提示词与配置预览')
      .closest('details') as HTMLDetailsElement;
    expect(detailsEl.open).toBe(false);

    fireEvent.click(copyJsonBtn);
    await waitFor(() => expect(detailsEl.open).toBe(true));
  });
});
