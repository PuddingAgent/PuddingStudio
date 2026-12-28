import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import { StudioProvider, useStudio } from './StudioContext';
import {
  StudioWorkspace,
  TASKS_NARROW_SIDEBAR_PREF_KEY,
} from './StudioWorkspace';

jest.mock('@umijs/max', () => ({
  request: jest.fn(async () => ({ isComplete: true, items: [] })),
  useModel: () => ({ initialState: { currentUser: { userid: 'owner' } } }),
}));
jest.mock('@/services/platform/api', () => ({
  getWorkspace: async () => ({ name: '工作区' }),
  listWorkspaceAgents: async () => [],
  listTaskCatalog: jest.fn(async () => ({
    items: [],
    nextCursor: null,
    isComplete: true,
    counts: {
      active: 0,
      ended: 0,
      all: 0,
      board: { waiting: 0, attention: 0, running: 0, ready: 0 },
    },
  })),
}));
jest.mock('@/services/platform/pipelineApi', () => ({
  subscribePipelineRunStream: jest.fn(() => jest.fn()),
  listPipelineRuns: jest.fn(async () => []),
}));
jest.mock('@/services/platform/taskWatch', () => ({
  watchTasks: jest.fn(async () => {}),
}));
jest.mock('../../workspace-tasks', () => ({
  WorkspaceTasksPanel: () => <div data-testid="mock-tasks-panel">任务面板</div>,
}));

function NavButtons() {
  const studio = useStudio();
  return (
    <div>
      <button type="button" onClick={() => studio?.open('tasks')}>
        切到任务
      </button>
      <button type="button" onClick={() => studio?.tabs.activate({ kind: 'chat' })}>
        切回对话
      </button>
    </div>
  );
}

function Harness({
  initialSidebarOpen = true,
  passToggleProp = false,
}: {
  initialSidebarOpen?: boolean;
  passToggleProp?: boolean;
}) {
  const [sidebarOpen, setSidebarOpen] = React.useState(initialSidebarOpen);
  const toggle = React.useCallback(() => setSidebarOpen((v) => !v), []);

  return (
    <StudioProvider
      workspaceId="ws"
      sessionId="s1"
      loading={false}
      agents={[]}
      onCreateWorkspace={jest.fn()}
    >
      <NavButtons />
      <StudioWorkspace
        sidebarOpen={sidebarOpen}
        onToggleSidebar={passToggleProp ? toggle : undefined}
        sidebar={
          <div className={`ps-sidebar ${sidebarOpen ? '' : 'ps-mini'}`}>
            <div className="ps-brand">
              <button
                type="button"
                aria-label={sidebarOpen ? '收起侧栏' : '展开侧栏'}
                onClick={toggle}
              >
                {sidebarOpen ? '收起' : '展开'}
              </button>
            </div>
            <span data-testid="sidebar-state">{String(sidebarOpen)}</span>
          </div>
        }
      >
        <div data-testid="mock-chat-body">对话区</div>
      </StudioWorkspace>
    </StudioProvider>
  );
}

describe('StudioWorkspace 窄屏进入任务页自动收起通讯录（#473_02 / 问题 #4）', () => {
  const originalWidth = window.innerWidth;

  function setViewportWidth(width: number) {
    Object.defineProperty(window, 'innerWidth', {
      configurable: true,
      writable: true,
      value: width,
    });
  }

  beforeEach(() => {
    sessionStorage.clear();
    localStorage.clear();
    setViewportWidth(1280);
  });

  afterAll(() => {
    setViewportWidth(originalWidth);
  });

  it('1280px 窄屏切入任务页时自动收起左侧通讯录，切回对话页后自动恢复', async () => {
    render(<Harness />);
    expect(screen.getByTestId('sidebar-state').textContent).toBe('true');

    fireEvent.click(screen.getByText('切到任务'));
    await waitFor(() => {
      expect(screen.getByTestId('sidebar-state').textContent).toBe('false');
    });
    expect(screen.getByTestId('mock-tasks-panel')).toBeTruthy();

    // 切回对话页后恢复原侧栏展开状态，不破坏聊天页默认宽度
    fireEvent.click(screen.getByText('切回对话'));
    await waitFor(() => {
      expect(screen.getByTestId('sidebar-state').textContent).toBe('true');
    });
  });

  it('1280px 窄屏下用户在任务页手动展开通讯录后，记住本会话偏好不再重复自动收起', async () => {
    render(<Harness passToggleProp />);
    fireEvent.click(screen.getByText('切到任务'));
    await waitFor(() => {
      expect(screen.getByTestId('sidebar-state').textContent).toBe('false');
    });

    // 用户手动展开侧栏
    fireEvent.click(screen.getByRole('button', { name: '展开侧栏' }));
    await waitFor(() => {
      expect(screen.getByTestId('sidebar-state').textContent).toBe('true');
    });
    expect(sessionStorage.getItem(TASKS_NARROW_SIDEBAR_PREF_KEY)).toBe('open');

    // 切回对话再切回任务页，应尊重用户本会话手动展开偏好
    fireEvent.click(screen.getByText('切回对话'));
    fireEvent.click(screen.getByText('切到任务'));
    expect(screen.getByTestId('sidebar-state').textContent).toBe('true');
  });

  it('1440px 及以上宽屏进入任务页保持左侧通讯录展开', async () => {
    setViewportWidth(1440);
    render(<Harness passToggleProp />);
    expect(screen.getByTestId('sidebar-state').textContent).toBe('true');

    fireEvent.click(screen.getByText('切到任务'));
    await screen.findByTestId('mock-tasks-panel');
    expect(screen.getByTestId('sidebar-state').textContent).toBe('true');
  });
});
