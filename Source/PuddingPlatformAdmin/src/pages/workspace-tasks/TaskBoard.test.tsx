import { fireEvent, render, screen, within } from '@testing-library/react';
import { App } from 'antd';
import * as React from 'react';
import { request } from '@umijs/max';
import { TaskBoard } from './TaskBoard';
type TaskActions = import('./TaskCard').TaskActions;
type TaskBoardProps = import('./TaskBoard').TaskBoardProps;
type TaskDto = import('./types').TaskDto;

jest.mock('@umijs/max', () => ({ request: jest.fn() }));
jest.mock('@tanstack/react-virtual', () => ({
  useVirtualizer: ({ count }: { count: number }) => ({
    getTotalSize: () => count * 136,
    getVirtualItems: () =>
      Array.from({ length: count }, (_, index) => ({
        index,
        key: index,
        start: index * 136,
      })),
    measureElement: () => {},
  }),
}));

function makeTask(overrides: Partial<TaskDto> = {}): TaskDto {
  return {
    taskId: 'task-1',
    workspaceId: 'ws',
    title: '示例任务',
    status: 'Ready',
    boardColumn: 'Todo',
    allowedTransitions: [],
    priority: 'p2',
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
    executionView: {
      isComplete: true,
      boardBucket: 'Ready',
      activeExecutions: [],
    },
    ...overrides,
  };
}

const makeActions = (): TaskActions => ({
  onOpen: jest.fn(),
  onEdit: jest.fn(),
  onAssign: jest.fn(),
  onRunNow: jest.fn(),
  onToggleAutoDispatch: jest.fn(),
  onCommand: jest.fn(),
});

function makeSummary(counts: Record<'waiting' | 'failed' | 'running' | 'idle', number>) {
  return {
    complete: true,
    count: () => Object.values(counts).reduce((a, b) => a + b, 0),
    boardCount: (tone: 'waiting' | 'failed' | 'running' | 'idle') => counts[tone],
  } as unknown as TaskBoardProps['summary'];
}

describe('TaskBoard 折叠子任务与列计数一致性（#473_02 / 问题 #3）', () => {
  beforeEach(() => {
    localStorage.clear();
    jest.clearAllMocks();
  });

  it('筛选仅命中子任务（父待启动、子需要关注）时，列头计数 === 实际卡片数且子任务立即可见并附带上级面包屑', async () => {
    const parent = makeTask({
      taskId: 'p-444',
      taskNumber: 444,
      displayKey: '#444',
      title: '父任务：全局工作台优化',
      status: 'Ready',
      childCount: 6,
      executionView: { isComplete: true, boardBucket: 'Ready', activeExecutions: [] },
    });
    const child = makeTask({
      taskId: 'c-444-06',
      parentTaskId: 'p-444',
      taskNumber: 444,
      subtaskNumber: 6,
      displayKey: '#444_06',
      title: '只读 Git 面板异常处理',
      status: 'Blocked',
      boardColumn: 'InProgress',
      executionView: { isComplete: true, boardBucket: 'Attention', activeExecutions: [] },
    });

    (request as jest.Mock).mockResolvedValue([parent, child]);
    const actions = makeActions();

    render(
      <App>
        <TaskBoard
          workspace="ws"
          filtered
          items={[child]}
          latest={new Map()}
          summary={makeSummary({ waiting: 0, failed: 1, running: 0, idle: 0 })}
          actions={actions}
          onShowList={jest.fn()}
        />
      </App>,
    );

    // 等待 useTaskFamilies 补回父任务上下文后，子任务仍在「需要关注」列可见，且显示上级面包屑
    const breadcrumb = await screen.findByTestId('parent-breadcrumb-c-444-06');
    expect(breadcrumb.textContent).toBe('隶属 #444 · 父任务：全局工作台优化');

    const failedShell = screen.getByTestId('column-shell-failed');
    const failedColumn = screen.getByTestId('column-failed');
    expect(within(failedShell).getByRole('heading', { level: 4 }).textContent).toBe('需要关注 1');
    expect(failedColumn.querySelectorAll('.task-card')).toHaveLength(1);
    expect(within(failedColumn).getByText('只读 Git 面板异常处理')).toBeTruthy();

    // 未命中的父任务 #444 不得作为幽灵卡片出现在「待派发或待接手」列
    const idleShell = screen.getByTestId('column-shell-idle');
    const idleColumn = screen.getByTestId('column-idle');
    expect(within(idleShell).getByRole('heading', { level: 4 }).textContent).toBe('待派发或待接手 0');
    expect(idleColumn.querySelectorAll('.task-card')).toHaveLength(0);
    expect(within(idleColumn).queryByText('父任务：全局工作台优化')).toBeNull();

    // 点击上级面包屑可直接打开父任务
    fireEvent.click(breadcrumb);
    expect(actions.onOpen).toHaveBeenCalledWith(expect.objectContaining({ taskId: 'p-444' }));
  });

  it('筛选同时命中父任务与同桶位/跨桶位子任务时，每列卡片数均严格等于列头计数', () => {
    const parent = makeTask({
      taskId: 'p-444',
      taskNumber: 444,
      displayKey: '#444',
      title: '认证链路整改',
      status: 'Ready',
      childCount: 2,
      executionView: { isComplete: true, boardBucket: 'Ready', activeExecutions: [] },
    });
    const sameToneChild = makeTask({
      taskId: 'c-1',
      parentTaskId: 'p-444',
      taskNumber: 444,
      subtaskNumber: 1,
      displayKey: '#444_01',
      title: '认证子任务-待启动',
      status: 'Ready',
      executionView: { isComplete: true, boardBucket: 'Ready', activeExecutions: [] },
    });
    const diffToneChild = makeTask({
      taskId: 'c-2',
      parentTaskId: 'p-444',
      taskNumber: 444,
      subtaskNumber: 2,
      displayKey: '#444_02',
      title: '认证子任务-阻塞',
      status: 'Blocked',
      executionView: { isComplete: true, boardBucket: 'Attention', activeExecutions: [] },
    });

    (request as jest.Mock).mockResolvedValue([parent, sameToneChild, diffToneChild]);

    render(
      <App>
        <TaskBoard
          workspace="ws"
          filtered
          items={[parent, sameToneChild, diffToneChild]}
          latest={new Map()}
          summary={makeSummary({ waiting: 0, failed: 1, running: 0, idle: 2 })}
          actions={makeActions()}
          onShowList={jest.fn()}
        />
      </App>,
    );

    const idleColumn = screen.getByTestId('column-idle');
    expect(idleColumn.querySelectorAll('.task-card')).toHaveLength(2);
    expect(within(idleColumn).getByText('认证链路整改')).toBeTruthy();
    expect(within(idleColumn).getByText('认证子任务-待启动')).toBeTruthy();

    const failedColumn = screen.getByTestId('column-failed');
    expect(failedColumn.querySelectorAll('.task-card')).toHaveLength(1);
    expect(within(failedColumn).getByText('认证子任务-阻塞')).toBeTruthy();
  });

  it('非筛选折叠态下，跨桶位活跃子任务直接呈现在真实列中，不出现「列数 > 0 但无卡」', () => {
    const parent = makeTask({
      taskId: 'p-10',
      taskNumber: 10,
      displayKey: '#10',
      title: '母卡待启动',
      status: 'Ready',
      childCount: 1,
      executionView: { isComplete: true, boardBucket: 'Ready', activeExecutions: [] },
    });
    const blockedChild = makeTask({
      taskId: 'c-10-1',
      parentTaskId: 'p-10',
      taskNumber: 10,
      subtaskNumber: 1,
      displayKey: '#10_01',
      title: '子卡需要关注',
      status: 'Blocked',
      executionView: { isComplete: true, boardBucket: 'Attention', activeExecutions: [] },
    });

    render(
      <App>
        <TaskBoard
          workspace="ws"
          items={[parent, blockedChild]}
          latest={new Map()}
          summary={makeSummary({ waiting: 0, failed: 1, running: 0, idle: 1 })}
          actions={makeActions()}
          onShowList={jest.fn()}
        />
      </App>,
    );

    const failedColumn = screen.getByTestId('column-failed');
    expect(failedColumn.querySelectorAll('.task-card')).toHaveLength(1);
    expect(within(failedColumn).getByText('子卡需要关注')).toBeTruthy();
    expect(within(failedColumn).getByTestId('parent-breadcrumb-c-10-1').textContent).toBe('隶属 #10 · 母卡待启动');

    const idleColumn = screen.getByTestId('column-idle');
    expect(idleColumn.querySelectorAll('.task-card')).toHaveLength(1);
    expect(within(idleColumn).getByText('母卡待启动')).toBeTruthy();
  });
});
