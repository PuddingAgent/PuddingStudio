import * as React from 'react';
import { App } from 'antd';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { renderTaskView as render } from '../../../tests/renderTaskView';
import { request } from '@umijs/max';
import { getTask, listTaskCatalog, listTasks } from '@/services/platform/api';
import { listPipelineRuns } from '@/services/platform/pipelineApi';
import { WorkspaceTasksPanel } from './index';
type TaskDto = import('./types').TaskDto;

jest.mock('@/services/platform/taskResourcesApi', () => ({
  getTaskConflicts: jest.fn().mockResolvedValue([]),
  getAgentActivity: jest.fn(),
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
