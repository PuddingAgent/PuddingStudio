import { renderHook, waitFor } from '@testing-library/react';
import {
  createWorkspaceAgent,
  listWorkspaceAgents,
  listWorkspaces,
} from '@/services/platform/api';
import { useWorkspaceAgentSelection } from './useWorkspaceAgentSelection';

jest.mock('@/services/platform/api', () => ({
  listWorkspaces: jest.fn(),
  listWorkspaceAgents: jest.fn(),
  createWorkspaceAgent: jest.fn(),
}));

const makeWorkspace = (
  workspaceId: string,
  level?: 'ReadOnly' | 'Write' | 'Manage' | 'Admin',
) => ({
  id: 1,
  workspaceId,
  slug: workspaceId,
  teamId: 'team-1',
  teamName: '团队 A',
  name: workspaceId,
  teamAccessPolicy: 'Write' as const,
  companyAccessPolicy: 'None' as const,
  currentUserAccessLevel: level,
  isEnabled: true,
  isFrozen: false,
  memberCount: 2,
  createdAt: '2026-12-01T00:00:00Z',
});

describe('useWorkspaceAgentSelection', () => {
  beforeEach(() => {
    jest.clearAllMocks();
  });

  it('只读用户在无智能体的工作空间内禁止自动调用 createWorkspaceAgent', async () => {
    const guardWorkspaces = [makeWorkspace('ws-ro', 'ReadOnly')];
    (listWorkspaceAgents as jest.Mock).mockResolvedValue([]);

    const onError = jest.fn();
    const { result } = renderHook(() =>
      useWorkspaceAgentSelection({
        routeSearch: '?workspaceId=ws-ro',
        guardWorkspaces,
        onError,
      }),
    );

    await waitFor(() => {
      expect(result.current.workspaceLoading).toBe(false);
      expect(result.current.agentLoading).toBe(false);
    });

    expect(result.current.workspaceId).toBe('ws-ro');
    expect(result.current.isReadOnlyWorkspace).toBe(true);
    expect(result.current.agents).toEqual([]);
    expect(listWorkspaces).not.toHaveBeenCalled();
    expect(listWorkspaceAgents).toHaveBeenCalledWith('ws-ro');
    expect(createWorkspaceAgent).not.toHaveBeenCalled();
  });

  it.each(['Write', 'Manage', 'Admin'] as const)('%s 用户在无智能体的工作空间内正常自动创建默认助手', async (level) => {
    (listWorkspaces as jest.Mock).mockResolvedValue([
      makeWorkspace('ws-write', level),
    ]);
    (listWorkspaceAgents as jest.Mock).mockResolvedValue([]);
    (createWorkspaceAgent as jest.Mock).mockResolvedValue({
      agentId: 'agent-auto',
      name: 'Pudding 助手',
      displayName: '布丁',
      isEnabled: true,
      isFrozen: false,
    });

    const onError = jest.fn();
    const { result } = renderHook(() =>
      useWorkspaceAgentSelection({
        routeSearch: '?workspaceId=ws-write',
        onError,
      }),
    );

    await waitFor(() => {
      expect(result.current.agents).toHaveLength(1);
    });

    expect(result.current.isReadOnlyWorkspace).toBe(false);
    expect(result.current.agentId).toBe('agent-auto');
    expect(createWorkspaceAgent).toHaveBeenCalledTimes(1);
  });

  it('无权访问请求的工作空间时立即清空工作空间和智能体状态，不回落到他人或默认空间', async () => {
    (listWorkspaces as jest.Mock).mockResolvedValue([
      makeWorkspace('ws-other', 'Write'),
    ]);

    const onError = jest.fn();
    const { result } = renderHook(() =>
      useWorkspaceAgentSelection({
        routeSearch: '?workspaceId=default',
        onError,
      }),
    );

    await waitFor(() => {
      expect(result.current.workspaceLoading).toBe(false);
    });

    expect(result.current.workspaceId).toBeUndefined();
    expect(result.current.agents).toEqual([]);
    expect(listWorkspaceAgents).not.toHaveBeenCalled();
  });
});
