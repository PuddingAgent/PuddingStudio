import * as React from 'react';
import { App } from 'antd';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { renderTaskView as render } from '../../../tests/renderTaskView';
import { request } from '@umijs/max';
import { createTask, getTask, listTaskCatalog, listTasks } from '@/services/platform/api';
import { listPipelineRuns } from '@/services/platform/pipelineApi';
import { TaskEditorTabs } from '../chat/studio/StudioWorkspace';
import { StudioProvider, TaskDetailContent, useStudio } from '../chat/studio/StudioContext';
import { WorkspaceTasksPanel } from './index';
type TaskDto = import('./types').TaskDto;

jest.mock('@/services/platform/taskResourcesApi', () => ({
  getTaskConflicts: jest.fn().mockResolvedValue([]),
  getAgentActivity: jest.fn().mockResolvedValue([{
    agentId: 'agent-a', activeTaskId: 'task-new', activeTaskTitle: '在办事项', startedAtUtc: '2026-12-28T00:00:00Z',
  }]),
}));
jest.mock('@umijs/max', () => ({
  request: jest.fn(),
  useModel: () => ({ initialState: { currentUser: { userid: 'owner' } } }),
}));
jest.mock('@/services/platform/api', () => ({
  getWorkspace: async () => ({ name: '测试工作区' }),
  listWorkspaceAgents: async () => [{ agentId: 'agent-a', displayName: '甲' }],
  listTaskCatalog: jest.fn(),
  listTasks: jest.fn(),
  getTask: jest.fn(),
  createTask: jest.fn(),
}));
jest.mock('@/services/platform/pipelineApi', () => ({
  listPipelineRuns: jest.fn(),
  subscribePipelineRunStream: jest.fn(() => jest.fn()),
}));
jest.mock('@/services/platform/taskWatch', () => ({ watchTasks: jest.fn(async () => {}) }));
jest.mock('./TaskDagView', () => ({ __esModule: true, default: () => null }));
jest.mock('./TaskPipelineView', () => ({ TaskPipelineView: () => null }));
jest.mock('./SchedulerDrawer', () => ({ SchedulerDrawer: () => null }));
jest.mock('./WorkflowLaunchDrawer', () => ({ WorkflowLaunchDrawer: () => null }));
jest.mock('./WorkflowEventsHubView', () => ({ WorkflowEventsHubView: () => null }));
jest.mock('@/components/pipeline/WorkflowStudioView', () => ({ WorkflowStudioView: () => null }));
jest.mock('@tanstack/react-virtual', () => ({
  useVirtualizer: ({ count }: { count: number }) => ({
    getTotalSize: () => count * 136,
    getVirtualItems: () =>
      Array.from({ length: count }, (_, index) => ({ index, key: index, start: index * 136 })),
  }),
}));

jest.mock('./QuickBugModal', () => ({
  QuickBugModal: ({ open, onCreated }: { open: boolean; onCreated: (task: Partial<TaskDto>) => void }) =>
    open && <button type="button" onClick={() => onCreated({
      taskId: 'cbeb8c3d015649148e9f8032e395d093', title: '快捷缺陷', workspaceId: 'ws',
      status: 'Backlog', displayKey: '#472', version: 1,
    })}>提交缺陷</button>,
}));

jest.mock('./TaskDetailsDrawer', () => ({
  TaskDetailsDrawer: ({ open, task, onEdit, onClose }: any) =>
    open && task ? (
      <div data-testid="details-modal">
        <span>详情:{task.title}:v{task.version}</span>
        <button type="button" onClick={() => onEdit(task)}>
          编辑详情
        </button>
        <button type="button" onClick={onClose}>
          关闭详情
        </button>
      </div>
    ) : null,
}));

jest.mock('./TaskEditorDrawer', () => ({
  TaskEditorDrawer: ({ open, task, onClose, onSaved }: any) =>
    open ? (
      <div data-testid="editor-drawer">
        <span>{task ? `编辑:${task.title}:v${task.version}` : '新建任务表单'}</span>
        <button
          type="button"
          onClick={() => {
            onSaved(
              task
                ? { ...task, title: '已更新标题', version: task.version + 1 }
                : {
                    taskId: 'task-new',
                    displayKey: '#473_07',
                    workspaceId: 'ws',
                    title: '刚新建的任务',
                    status: 'Ready',
                    boardColumn: 'Todo',
                    allowedTransitions: [],
                    priority: 'p3',
                    executionWindow: 'inherit',
                    taskType: 'general',
                    workItemKind: 'task',
                    requiredCapabilityIds: [],
                    allowAgentFallback: true,
                    autoDispatchEnabled: false,
                    sortOrder: 0,
                    version: 1,
                    createdAtUtc: '2026-12-28T00:00:00Z',
                    updatedAtUtc: '2026-12-28T00:00:00Z',
                  },
            );
            onClose();
          }}
        >
          提交保存
        </button>
        <button type="button" onClick={onClose}>
          取消编辑
        </button>
      </div>
    ) : null,
}));

const initialTask: TaskDto = {
  taskId: 'task-new',
  displayKey: '#473_07',
  workspaceId: 'ws',
  title: '刚新建的任务',
  status: 'Ready',
  boardColumn: 'Todo',
  allowedTransitions: [],
  priority: 'p3',
  executionWindow: 'inherit',
  taskType: 'general',
  workItemKind: 'task',
  requiredCapabilityIds: [],
  allowAgentFallback: true,
  autoDispatchEnabled: false,
  sortOrder: 0,
  version: 1,
  createdAtUtc: '2026-12-28T00:00:00Z',
  updatedAtUtc: '2026-12-28T00:00:00Z',
};

function StudioPanel() {
  const studio = useStudio();
  if (!studio) throw new Error('Missing studio');
  if (studio.tabs.current.page.kind === 'task-editor') return <TaskEditorTabs />;
  if (studio.tabs.current.page.kind === 'detail') return <TaskDetailContent />;
  if (studio.tabs.current.page.kind === 'tasks') return <WorkspaceTasksPanel workspaceId="ws" studio={studio} embedded />;
  return <button type="button" onClick={() => studio.open('tasks')}>任务中心</button>;
}

describe('WorkspaceTasksPanel 编辑抽屉与详情弹窗互斥回归 (#473_01 #1)', () => {
  beforeEach(() => {
    (request as jest.Mock).mockReset().mockResolvedValue({ items: [] });
    (listPipelineRuns as jest.Mock).mockReset().mockResolvedValue([]);
    (getTask as jest.Mock).mockReset().mockResolvedValue(initialTask);
    (listTasks as jest.Mock).mockReset().mockResolvedValue([initialTask]);
    (listTaskCatalog as jest.Mock).mockReset().mockResolvedValue({
      items: [initialTask],
      total: 1,
      counts: { all: 1, active: 1, ended: 0, attention: 0, running: 0, ready: 1 },
      hasMore: false,
      snapshotComplete: true,
    });
  });

  it.each(['新建', '快速提 Bug', '列表', '看板', '智能体侧栏'])('Studio 从%s打开同一个任务详情，不弹出旧窗口', async entry => {
    localStorage.clear();
    (listTaskCatalog as jest.Mock).mockResolvedValue({
      items: [{ ...initialTask, executionView: { isComplete: true, boardBucket: 'Ready', activeExecutions: [] } }],
      isComplete: true, counts: { all: 1, active: 1, ended: 0,
        board: { ready: 1, running: 0, waiting: 0, attention: 0 } },
    });
    render(<App><StudioProvider workspaceId="ws" agents={[]} sessionId={null} loading={false}
      onCreateWorkspace={jest.fn()}><StudioPanel /></StudioProvider></App>);
    fireEvent.click(screen.getByText('任务中心'));
    if (entry === '新建') {
      fireEvent.click(await screen.findByRole('button', { name: /新\s*建\s*▾/ }));
      fireEvent.click(await screen.findByText('新建任务'));
      (createTask as jest.Mock).mockResolvedValueOnce(initialTask);
      expect(screen.queryByTestId('editor-drawer')).toBeNull();
      fireEvent.change(await screen.findByLabelText('标题'), { target: { value: initialTask.title } });
      fireEvent.click(screen.getByRole('button', { name: '保存待办' }));
    } else if (entry === '快速提 Bug') {
      fireEvent.click(await screen.findByTestId('quick-bug-trigger'));
      fireEvent.click(await screen.findByText('提交缺陷'));
    } else if (entry === '智能体侧栏') {
      fireEvent.click(await screen.findByText('智能体任务'));
      fireEvent.click(await screen.findByText(/在办事项/));
    } else if (entry === '列表') {
      fireEvent.click(await screen.findByText('层级列表 1'));
      fireEvent.click(await screen.findByLabelText('在标签页打开 刚新建的任务'));
    } else {
      fireEvent.click(await screen.findByText('状态看板 1'));
      fireEvent.click(await screen.findByTitle('刚新建的任务'));
    }
    expect(await screen.findByRole('button', { name: '概述', pressed: true })).toBeTruthy();
    expect(screen.getByTitle(entry === '快速提 Bug' ? '点击复制 #472' : '点击复制 #473_07')).toBeTruthy();
    expect(screen.getByRole('button', { name: '编辑任务' })).toBeTruthy();
    expect(screen.queryByTestId('details-modal')).toBeNull();
    expect(document.body.textContent).not.toContain('cbeb8c3d');
  }, 15000);

  it('待我确认从目录补齐编号，提交时仍使用原请求的任务版本', async () => {
    const taskId = 'cbeb8c3d015649148e9f8032e395d093';
    (listTaskCatalog as jest.Mock).mockResolvedValue({
      items: [{ ...initialTask, taskId, version: 12 }], isComplete: true,
      counts: { all: 1, active: 1, ended: 0, board: { ready: 1, running: 0, waiting: 0, attention: 0 } },
    });
    (request as jest.Mock).mockImplementation(async (url: string) =>
      url.endsWith('/inbox') ? { isComplete: true, items: [{
        taskId, version: 7, title: '审批请求', priority: 'p2', requests: [{
          kind: 'start', reason: '收到申请', sinceUtc: initialTask.createdAtUtc, runId: 'run', nodeId: 'node', attempt: 1,
        }],
      }] } : { items: [] });
    render(<App><WorkspaceTasksPanel workspaceId="ws" initialEntry="board" /></App>);
    fireEvent.click(await screen.findByText('待我确认 1'));
    const card = await screen.findByRole('article', { name: '待我确认' });
    await waitFor(() => expect(card.textContent).toContain('#473_07'));
    expect(card.textContent).not.toContain('cbeb8c3d');
    fireEvent.click(screen.getByRole('button', { name: /同意开始.*推荐/ }));
    await waitFor(() => expect(request).toHaveBeenCalledWith(
      '/api/workspaces/ws/tasks/' + taskId + '/confirm/run/node',
      expect.objectContaining({ data: expect.objectContaining({ taskId, expectedVersion: 7 }) }),
    ));
  });

  it('新建打开详情 → 点击编辑时关闭详情不叠遮罩，取消或保存后回到最新详情', async () => {
    render(
      <App>
        <WorkspaceTasksPanel workspaceId="ws" initialEntry="board" />
      </App>,
    );

    // Wait for initial panel render and open New Task editor.
    const newBtn = await screen.findByRole('button', { name: /新\s*建\s*▾/ });
    fireEvent.click(newBtn);
    fireEvent.click(await screen.findByText('新建任务'));

    expect(await screen.findByTestId('editor-drawer')).toBeTruthy();
    expect(screen.getByText('新建任务表单')).toBeTruthy();

    // Save new task -> detail modal opens, editor closes.
    fireEvent.click(screen.getByRole('button', { name: '提交保存' }));
    expect(await screen.findByTestId('details-modal')).toBeTruthy();
    expect(screen.getByText('详情:刚新建的任务:v1')).toBeTruthy();
    expect(screen.queryByTestId('editor-drawer')).toBeNull();

    // Click Edit inside detail modal -> detail modal closes immediately, editor opens alone.
    fireEvent.click(screen.getByRole('button', { name: '编辑详情' }));
    expect(await screen.findByTestId('editor-drawer')).toBeTruthy();
    expect(screen.queryByTestId('details-modal')).toBeNull();
    expect(screen.getByText('编辑:刚新建的任务:v1')).toBeTruthy();

    // Cancel editing -> returns to the detail modal.
    fireEvent.click(screen.getByRole('button', { name: '取消编辑' }));
    expect(await screen.findByTestId('details-modal')).toBeTruthy();
    expect(screen.getByText('详情:刚新建的任务:v1')).toBeTruthy();
    expect(screen.queryByTestId('editor-drawer')).toBeNull();

    // Edit again and save -> detail modal reopens with updated v2 task.
    fireEvent.click(screen.getByRole('button', { name: '编辑详情' }));
    expect(screen.queryByTestId('details-modal')).toBeNull();
    fireEvent.click(await screen.findByRole('button', { name: '提交保存' }));
    await waitFor(() => {
      expect(screen.getByTestId('details-modal')).toBeTruthy();
      expect(screen.getByText('详情:已更新标题:v2')).toBeTruthy();
      expect(screen.queryByTestId('editor-drawer')).toBeNull();
    });
  });
});
