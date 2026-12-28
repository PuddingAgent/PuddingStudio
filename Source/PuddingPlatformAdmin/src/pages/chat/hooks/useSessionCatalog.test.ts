import { act, renderHook, waitFor } from '@testing-library/react';
import {
  archiveSession,
  deleteSession,
  listSessions,
  renameSession,
} from '@/services/platform/api';
import { useSessionCatalog } from './useSessionCatalog';

jest.mock('@/services/platform/api', () => ({
  archiveSession: jest.fn(),
  deleteSession: jest.fn(),
  listSessions: jest.fn(),
  renameSession: jest.fn(),
}));

const messageApi = {
  error: jest.fn(),
  success: jest.fn(),
};

const session = {
  sessionId: 'session-1',
  title: '旧标题',
  status: 'Active',
  createdAt: 10,
  updatedAt: 20,
};

describe('useSessionCatalog', () => {
  beforeEach(() => {
    jest.clearAllMocks();
    (listSessions as jest.Mock).mockResolvedValue([session]);
    (archiveSession as jest.Mock).mockResolvedValue(undefined);
    (deleteSession as jest.Mock).mockResolvedValue(undefined);
    (renameSession as jest.Mock).mockResolvedValue(undefined);
  });

  it('手机初始隐藏，切换宽度时分离抽屉与桌面侧栏状态', () => {
    const original = window.innerWidth;
    const resize = (width: number) => {
      Object.defineProperty(window, 'innerWidth', { configurable: true, value: width });
      act(() => { window.dispatchEvent(new Event('resize')); });
    };
    try {
      resize(375);
      const { result } = renderHook(() => useSessionCatalog({
        renameSessionId: null, renameTitle: '', closeRenameModal: jest.fn(),
        messageApi: messageApi as never,
      }));
      expect(result.current.sidebarOpen).toBe(false);
      act(() => result.current.setSidebarOpen(true));
      resize(768);
      expect(result.current.sidebarOpen).toBe(true);
      act(() => result.current.setSidebarOpen(false));
      resize(767);
      expect(result.current.sidebarOpen).toBe(false);
      act(() => result.current.setSidebarOpen(true));
      resize(1024);
      expect(result.current.sidebarOpen).toBe(false);
    } finally {
      resize(original);
    }
  });

  it('loads the workspace catalog and delegates terminal cleanup', async () => {
    const onSessionNotFound = jest.fn();
    const { result } = renderHook(() =>
      useSessionCatalog({
        workspaceId: 'default',
        renameSessionId: null,
        renameTitle: '',
        closeRenameModal: jest.fn(),
        messageApi: messageApi as never,
      }),
    );
    await waitFor(() => expect(result.current.sessions).toHaveLength(1));
    act(() => result.current.bindSessionNotFoundHandler(onSessionNotFound));

    await act(async () => result.current.handleDeleteSession('session-1'));

    expect(deleteSession).toHaveBeenCalledWith('session-1');
    expect(onSessionNotFound).toHaveBeenCalledWith('session-1', 'delete');
  });

  it('renames the matching catalog item and closes the modal', async () => {
    const closeRenameModal = jest.fn();
    const { result } = renderHook(() =>
      useSessionCatalog({
        workspaceId: 'default',
        renameSessionId: 'session-1',
        renameTitle: '  新标题  ',
        closeRenameModal,
        messageApi: messageApi as never,
      }),
    );
    await waitFor(() => expect(result.current.sessions).toHaveLength(1));

    await act(async () => result.current.handleRenameSubmit());

    expect(renameSession).toHaveBeenCalledWith('session-1', '新标题');
    expect(result.current.sessions[0].title).toBe('新标题');
    expect(closeRenameModal).toHaveBeenCalled();
  });

  it('discovers channel sessions on focus while retaining agent sessions and rejects late workspace results', async () => {
    let finishOld: (value: any[]) => void = () => {};
    let oldSignal: AbortSignal | undefined;
    const channel = { ...session, sessionId: 'channel-new', principalKind: 'channel', agentInstanceId: 'whale' };
    (listSessions as jest.Mock).mockImplementation((workspace, options) => {
      if (!options?.channelOnly) return Promise.resolve([{ ...session, sessionId: workspace }]);
      if (workspace === 'second') return Promise.resolve([channel]);
      oldSignal = options.signal;
      return new Promise((resolve) => { finishOld = resolve; });
    });
    const { result, rerender } = renderHook(({ workspaceId }) => useSessionCatalog({ workspaceId, renameSessionId: null,
      renameTitle: '', closeRenameModal: jest.fn(), messageApi: messageApi as never }), { initialProps: { workspaceId: 'first' } });
    await waitFor(() => expect(result.current.sessions[0]?.sessionId).toBe('first'));
    act(() => window.dispatchEvent(new Event('focus')));
    rerender({ workspaceId: 'second' });
    await waitFor(() => expect(result.current.sessions[0]?.sessionId).toBe('second'));
    expect(oldSignal?.aborted).toBe(true);
    await act(async () => { finishOld([{ ...channel, sessionId: 'wrong-workspace' }]); });
    await act(async () => { window.dispatchEvent(new Event('focus')); });
    expect(result.current.sessions.map((row) => row.sessionId).sort()).toEqual(['channel-new', 'second']);
  });
});
