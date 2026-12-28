import { useAccess } from '@umijs/max';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import {
  DEFAULT_MCP_PERMISSION_GROUPS,
  MCP_PERMISSION_GROUPS,
  createMcpBinding,
  deleteMcpBinding,
  getMcpBinding,
  getMcpBindingConnection,
  updateMcpBinding,
} from '@/services/platform/mcpBindingsApi';
import { getWorkspace, listCapabilities, listGlobalAgentTemplates } from '@/services/platform/api';
import AgentCreateDrawer from '@/pages/chat/components/AgentCreateDrawer';
import ChatPage from '@/pages/chat';
import { useChatState } from '@/pages/chat/hooks/useChatState';
import SessionSidebar from '@/pages/chat/components/SessionSidebar';

jest.mock('@umijs/max', () => ({
  useAccess: jest.fn(),
  useLocation: () => ({ search: '' }),
  useModel: () => ({ initialState: { currentUser: { access: 'admin' } } }),
}));
jest.mock('@/pages/chat/hooks/useChatState', () => ({ useChatState: jest.fn() }));
jest.mock('@/pages/chat/client/featureFlag', () => ({ isAgentClientArchitectureEnabled: () => false }));
jest.mock('@/pages/chat/hooks/useAgentChatClient', () => ({
  useAgentChatClient: () => ({ snapshot: { statuses: [] } }),
}));
jest.mock('@/pages/chat/hooks/useTurnSurfaceStore', () => ({ useTurnSurfaceStore: () => ({}) }));
jest.mock('@/pages/chat/hooks/useTtsPlayer', () => ({ useTtsPlayer: () => ({}) }));
jest.mock('@/pages/chat/components/ChatLayout', () => ({
  __esModule: true,
  default: ({ onEditAgent }: { onEditAgent: (agent: { agentId: string; name: string }) => void }) => (
    <button onClick={() => onEditAgent({ agentId: 'mcp.edit1', name: 'Claude Desktop' })}>
      编辑接入
    </button>
  ),
}));
jest.mock('@/services/platform/api', () => ({
  createWorkspaceAgent: jest.fn(),
  discoverCliTools: jest.fn(),
  getWorkspace: jest.fn(),
  listWorkspaces: async () => [{ workspaceId: 'ws-1', name: '测试工作区', currentUserAccessLevel: 'Write' }],
  getWorkspaceAgent: jest.fn(),
  listAgentCliModels: jest.fn(),
  listAgentFolders: jest.fn().mockResolvedValue([]),
  listCapabilities: jest.fn(),
  listCliSourceModels: jest.fn(),
  listGlobalAgentTemplates: jest.fn(),
  setWorkspaceAgentManagementGrant: jest.fn(),
  updateWorkspaceAgent: jest.fn(),
}));
jest.mock('@/services/platform/mcpBindingsApi', () => {
  const actual = jest.requireActual('@/services/platform/mcpBindingsApi');
  return {
    ...actual,
    createMcpBinding: jest.fn(),
    deleteMcpBinding: jest.fn(),
    getMcpBinding: jest.fn(),
    getMcpBindingConnection: jest.fn(),
    updateMcpBinding: jest.fn(),
    resetMcpBinding: jest.fn(),
    revokeMcpBinding: jest.fn(),
  };
});
jest.mock('@/hooks/useChatModelCatalog', () => ({
  useChatModelCatalog: () => ({ loading: false, groups: [] }),
}));
jest.mock('@/pages/chat/studio/StudioContext', () => ({
  useStudio: () => null,
}));
jest.mock('@/pages/chat/styles', () => ({
  useChatStyles: () => ({
    cx: (...items: Array<string | false | undefined>) =>
      items.filter(Boolean).join(' '),
    styles: new Proxy({}, { get: (_t, p) => String(p) }),
  }),
}));

beforeEach(() => {
  jest.clearAllMocks();
  (useAccess as jest.Mock).mockReturnValue({ canAdmin: true });
  (getWorkspace as jest.Mock).mockResolvedValue({
    workspaceId: 'ws-1',
    projectBasePath: null,
    effectiveWorkspaceRoot: null,
  });
  (listGlobalAgentTemplates as jest.Mock).mockResolvedValue([]);
  (listCapabilities as jest.Mock).mockResolvedValue([]);
});

describe('MCP sharing entry & drawer reuse', () => {
  it('opens MCP sharing from SessionSidebar header', () => {
    const onOpenMcpShare = jest.fn();
    render(
      <SessionSidebar
        workspaceId="ws-1"
        sidebarOpen
        onToggleSidebar={jest.fn()}
        sessionsLoading={false}
        groups={[]}
        selectedSessionId={null}
        creatingSession={false}
        onNewSession={jest.fn()}
        onCreateAgent={jest.fn()}
        onOpenMcpShare={onOpenMcpShare}
        onSelectSession={jest.fn()}
        onRenameStart={jest.fn()}
        onArchiveSession={jest.fn()}
        onDeleteSession={jest.fn()}
        agents={[]}
        agentId={undefined}
        agentLoading={false}
        onAgentChange={jest.fn()}
      />,
    );

    fireEvent.click(screen.getByRole('button', { name: 'MCP 共享' }));
    expect(onOpenMcpShare).toHaveBeenCalledTimes(1);
  });

  it('reuses MCP config panel inside AgentCreateDrawer when selecting MCP / 外部接入', async () => {
    const binding = {
      agentId: 'mcp.drawer1',
      workspaceId: 'ws-1',
      actorId: 'admin',
      displayName: 'Cursor 助手',
      enabled: true,
      allowedHubPermissions: [...DEFAULT_MCP_PERMISSION_GROUPS],
      allowedToolPacks: [],
      budgetPolicy: { messageBudget: 16, hopBudget: 2 },
      tokenActive: true,
      createdAt: '2026-12-24T00:00:00Z',
    };
    const connection = {
      agentId: 'mcp.drawer1',
      workspaceId: 'ws-1',
      displayName: 'Cursor 助手',
      allowedHubPermissions: [...DEFAULT_MCP_PERMISSION_GROUPS],
      enabled: true,
      tokenActive: true,
      listening: true,
      url: 'http://127.0.0.1:49000/mcp',
      httpToolsUrl: 'http://127.0.0.1:49000/api/local-hub/v1/tools/',
      mcpServers: {
        pudding: {
          type: 'http',
          url: 'http://127.0.0.1:49000/mcp',
          headers: { Authorization: 'Bearer {tokenOnce}' },
        },
      },
      instructions: '',
    };
    (createMcpBinding as jest.Mock).mockResolvedValue({
      binding,
      tokenOnce: 'pdm_drawer_once',
      connection,
    });

    render(
      <AgentCreateDrawer
        workspaceId="ws-1"
        onClose={jest.fn()}
        onCreated={jest.fn()}
      />,
    );

    fireEvent.click(screen.getByText('MCP / 外部接入'));
    fireEvent.change(screen.getByLabelText('名称'), {
      target: { value: 'Cursor 助手' },
    });
    fireEvent.click(
      screen.getByRole('button', { name: '创建外部接入并生成密钥' }),
    );

    await waitFor(() =>
      expect(createMcpBinding).toHaveBeenCalledWith(
        'ws-1',
        expect.objectContaining({ displayName: 'Cursor 助手', enabled: true }),
      ),
    );
    expect(await screen.findByText('已创建「Cursor 助手」')).toBeTruthy();
    expect(
      (
        screen.getByRole('button', {
          name: /复制接入提示词（含密钥）/,
        }) as HTMLButtonElement
      ).disabled,
    ).toBe(false);
  });

  it('edits an MCP agent from ChatPage and removes it from the list after deletion', async () => {
    const binding = {
      agentId: 'mcp.edit1',
      workspaceId: 'ws-1',
      actorId: 'admin',
      displayName: 'Claude Desktop',
      enabled: true,
      allowedHubPermissions: [...DEFAULT_MCP_PERMISSION_GROUPS],
      allowedToolPacks: [],
      budgetPolicy: { messageBudget: 16, hopBudget: 2 },
      tokenActive: true,
      createdAt: '2026-12-24T00:00:00Z',
    };
    (getMcpBinding as jest.Mock).mockResolvedValue(binding);
    (getMcpBindingConnection as jest.Mock).mockResolvedValue({
      agentId: 'mcp.edit1',
      workspaceId: 'ws-1',
      displayName: 'Claude Desktop',
      allowedHubPermissions: [...DEFAULT_MCP_PERMISSION_GROUPS],
      enabled: true,
      tokenActive: true,
      listening: true,
      url: 'http://127.0.0.1:49001/mcp',
      httpToolsUrl: 'http://127.0.0.1:49001/api/local-hub/v1/tools/',
      mcpServers: {
        pudding: {
          type: 'http',
          url: 'http://127.0.0.1:49001/mcp',
          headers: { Authorization: 'Bearer {tokenOnce}' },
        },
      },
      instructions: '',
    });
    (updateMcpBinding as jest.Mock).mockResolvedValue({
      ...binding,
      allowedHubPermissions: [
        ...DEFAULT_MCP_PERMISSION_GROUPS,
        MCP_PERMISSION_GROUPS.TASK_MANAGE,
      ],
    });

    const updateAgentInList = jest.fn();
    const removeAgentFromList = jest.fn();
    (useChatState as jest.Mock).mockReturnValue({
      workspaceId: 'ws-1',
      turns: [],
      pendingSkills: [],
      startWorkspaceNotificationStream: jest.fn(),
      stopWorkspaceNotificationStream: jest.fn(),
      updateAgentInList,
      removeAgentFromList,
    });
    render(<ChatPage />);
    fireEvent.click(await screen.findByRole('button', { name: '编辑接入' }));

    const taskManageBox = await screen.findByRole('checkbox', {
      name: '任务管理与派发',
    });
    fireEvent.click(taskManageBox);

    await waitFor(() =>
      expect(updateMcpBinding).toHaveBeenCalledWith('ws-1', 'mcp.edit1', {
        allowedHubPermissions: [
          ...DEFAULT_MCP_PERMISSION_GROUPS,
          MCP_PERMISSION_GROUPS.TASK_MANAGE,
        ],
      }),
    );
    expect(updateAgentInList).toHaveBeenCalled();
    expect(removeAgentFromList).not.toHaveBeenCalled();

    (deleteMcpBinding as jest.Mock).mockResolvedValue(undefined);
    fireEvent.click(screen.getByRole('button', { name: /删除接入/ }));
    fireEvent.click(await screen.findByRole('button', { name: '确认删除' }));
    await waitFor(() => expect(removeAgentFromList).toHaveBeenCalledWith('mcp.edit1'));
    expect(removeAgentFromList).toHaveBeenCalledTimes(1);
    expect(screen.queryByRole('button', { name: /删除接入/ })).toBeNull();
    expect(deleteMcpBinding).toHaveBeenCalledWith('ws-1', 'mcp.edit1');
  });
});
