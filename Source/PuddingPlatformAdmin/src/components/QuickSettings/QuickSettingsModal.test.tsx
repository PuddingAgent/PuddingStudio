import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import {
  DEFAULT_MCP_PERMISSION_GROUPS,
  MCP_PERMISSION_GROUPS,
  createMcpBinding,
  getMcpBindingConnection,
  listMcpBindings,
  resetMcpBinding,
  revokeMcpBinding,
  deleteMcpBinding,
  updateMcpBinding,
} from '@/services/platform/mcpBindingsApi';
import { QuickSettingsModal } from './QuickSettingsModal';

jest.mock('@/services/platform/mcpBindingsApi', () => {
  const actual = jest.requireActual('@/services/platform/mcpBindingsApi');
  return {
    ...actual,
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

const writeText = jest.fn();

beforeEach(() => {
  jest.clearAllMocks();
  writeText.mockResolvedValue(undefined);
  Object.defineProperty(navigator, 'clipboard', {
    configurable: true,
    value: { writeText },
  });
});

describe('QuickSettingsModal & McpSharePanel', () => {
  it('supports reserved section navigation and creating a binding with one-time copyable secret', async () => {
    const createdBinding = makeBinding({
      displayName: 'Qwen 助手',
      allowedHubPermissions: [
        ...DEFAULT_MCP_PERMISSION_GROUPS,
        MCP_PERMISSION_GROUPS.TASK_MANAGE,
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

    // Empty state + reserved navigation
    expect(await screen.findByText('当前工作区还没有外部接入智能体')).toBeTruthy();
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
    const memoryBox = screen.getByRole('checkbox', {
      name: '工作区记忆只读检索',
    }) as HTMLInputElement;

    expect(identityBox.checked).toBe(true);
    expect(identityBox.disabled).toBe(true);
    expect(peerBox.checked).toBe(true);
    expect(taskManageBox.checked).toBe(false);
    expect(memoryBox.checked).toBe(false);

    // Fill name & enable task management
    fireEvent.change(screen.getByLabelText('名称'), {
      target: { value: 'Qwen 助手' },
    });
    fireEvent.click(taskManageBox);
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
        ],
        budgetPolicy: { messageBudget: 16, hopBudget: 2 },
      }),
    );

    // One-time secret should now be available for copying
    const copyPromptBtn = (await screen.findByRole('button', {
      name: /复制接入提示词（含密钥）/,
    })) as HTMLButtonElement;
    expect(copyPromptBtn.disabled).toBe(false);

    fireEvent.click(copyPromptBtn);
    await waitFor(() => expect(writeText).toHaveBeenCalledTimes(1));
    const copiedPrompt = writeText.mock.calls[0][0] as string;
    expect(copiedPrompt).toContain('pdm_initial_secret_token');
    expect(copiedPrompt).toContain('http://127.0.0.1:48080/mcp');
    expect(copiedPrompt).toContain('hub_task_create');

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
      expect(screen.queryByRole('button', { name: /已吊销外部接入/ })).toBeNull(),
    );
  });
});
