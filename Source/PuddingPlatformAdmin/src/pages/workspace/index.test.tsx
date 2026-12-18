import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import WorkspacePage from './index';

const mockHistoryPush = jest.fn();
const mockListWorkspaces = jest.fn();
const mockListWorkspaceAgents = jest.fn();

jest.mock('@umijs/max', () => ({
  history: {
    push: (...args: unknown[]) => mockHistoryPush(...args),
  },
}));

jest.mock('@/services/platform/api', () => ({
  createWorkspace: jest.fn(),
  deleteWorkspace: jest.fn(),
  listTeams: jest.fn(),
  listWorkspaceAgents: (...args: unknown[]) => mockListWorkspaceAgents(...args),
  listWorkspaces: (...args: unknown[]) => mockListWorkspaces(...args),
}));

jest.mock('@/components', () => {
  const actual = jest.requireActual('@/components');
  return {
    ...actual,
    WorkspaceNavigationHeader: () => {
      throw new Error('WorkspacePage must not render WorkspaceNavigationHeader inside AdminLayout');
    },
  };
});

describe('WorkspacePage inside AdminLayout', () => {
  beforeEach(() => {
    mockHistoryPush.mockReset();
    mockListWorkspaces.mockReset();
    mockListWorkspaceAgents.mockReset();

    Object.defineProperty(window, 'matchMedia', {
      writable: true,
      value: jest.fn().mockImplementation((query: string) => ({
        matches: false,
        media: query,
        onchange: null,
        addListener: jest.fn(),
        removeListener: jest.fn(),
        addEventListener: jest.fn(),
        removeEventListener: jest.fn(),
        dispatchEvent: jest.fn(),
      })),
    });

    mockListWorkspaces.mockResolvedValue([
      {
        workspaceId: 'default',
        teamId: 'default-team',
        slug: 'default',
        name: '默认工作区',
        description: '内置工作区',
        isEnabled: true,
        isFrozen: false,
        teamAccessPolicy: 'Write',
        companyAccessPolicy: 'None',
        memberCount: 1,
        createdAt: '2026-12-18T00:00:00Z',
      },
    ]);
    mockListWorkspaceAgents.mockResolvedValue([{ agentId: 'a1' }]);
  });

  it('inherits AdminFrame without standalone WorkspaceNavigationHeader or 100vh shell and uses unified workspace terminology', async () => {
    const { container } = render(<WorkspacePage />);

    await waitFor(() => {
      expect(screen.getByText('默认工作区')).toBeTruthy();
    });

    expect(screen.queryByRole('banner')).toBeNull();
    const root = container.querySelector('.pa-workspaces') as HTMLElement | null;
    expect(root).not.toBeNull();
    expect(root?.style.minHeight).not.toBe('100vh');

    expect(screen.getByRole('heading', { name: '工作区' })).toBeTruthy();
    expect(screen.getByRole('button', { name: /新建工作区/ })).toBeTruthy();
    expect(container.textContent).not.toContain('场景');

    fireEvent.click(screen.getByRole('button', { name: '设置 默认工作区' }));
    expect(mockHistoryPush).toHaveBeenCalledWith('/workspace/default');

    fireEvent.click(screen.getByRole('button', { name: '进入 默认工作区 对话' }));
    expect(mockHistoryPush).toHaveBeenCalledWith('/chat?workspaceId=default');
  });
});
