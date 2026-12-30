import { fireEvent, render, screen } from '@testing-library/react';
import React from 'react';
import { TaskCard } from './TaskCard';
import { progress } from '@/components/tasks/taskProgress';
import type { TaskActions } from './TaskCard';
import type { TaskDto } from './types';

function makeTask(overrides: Partial<TaskDto> = {}): TaskDto {
  return {
    taskId: 'task-1',
    workspaceId: 'default',
    title: '示例任务',
    status: 'Backlog',
    boardColumn: 'Backlog',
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
    createdAtUtc: '2026-08-16T00:00:00Z',
    updatedAtUtc: '2026-08-16T00:00:00Z',
    ...overrides,
  };
}

const actions: TaskActions = {
  onOpen: jest.fn(),
  onEdit: jest.fn(),
  onAssign: jest.fn(),
  onRunNow: jest.fn(),
  onToggleAutoDispatch: jest.fn(),
  onCommand: jest.fn(),
};

describe('TaskCard（Quiet UI + 动作显隐）', () => {
  it('渲染标题、优先级、状态徽标（结论优先）', () => {
    render(<TaskCard task={makeTask({ title: '修 Bug', priority: 'p0' })} actions={actions} />);
    expect(screen.getByText('修 Bug')).toBeTruthy();
    expect(screen.getByText('P0')).toBeTruthy();
    expect(screen.getByText('待办')).toBeTruthy();
  });

  it('同一看板分组内区分待办和已派发，执行和阻塞以实际状态为准', () => {
    const view = { boardBucket: 'Ready', isComplete: true, activeExecutions: [] } as const;
    const pending = makeTask({ status: 'Assigned', executionView: { ...view, activeExecutions: [] } });
    expect(progress(pending).label).toBe('已派发·待接手');
    expect(progress({ ...pending, status: 'Backlog' }).label).toBe('待办');
    expect(progress({ ...pending, executionView: { ...view, boardBucket: 'Running',
      activeExecutions: [{ startedAtUtc: '2026-12-28T12:00:00Z' }] } }).label).toBe('执行中');
    expect(progress({ ...pending, status: 'Blocked', blockerKind: 'execution_stopped' }).label).toBe('已暂停');
    expect(progress({ ...pending, failureCode: 'denied_agent_frozen' }).label).toBe('冻结');
    expect(progress({ ...pending, ownerProfile: { isReclaimed: true } as TaskDto['ownerProfile'] }).label).toBe('已回收');
    expect(progress({ ...pending, executionView: { ...view, isComplete: false, activeExecutions: [] } }).label).toBe('待核实');
  });

  it('Failed 卡显示失败原因（原因可见）', () => {
    render(
      <TaskCard
        task={makeTask({
          status: 'Failed',
          boardColumn: 'Failed',
          failureCode: 'agent.unavailable',
          failureReason: 'Agent 离线',
        })}
        actions={actions}
      />,
    );
    expect(screen.getByText(/Agent 离线/)).toBeTruthy();
    expect(screen.getByText('已失败')).toBeTruthy();
  });

  it('Blocked 卡显示阻塞原因', () => {
    render(
      <TaskCard
        task={makeTask({
          status: 'Blocked',
          boardColumn: 'InProgress',
          blockerKind: 'approval_required',
          blockerReason: '等待审批',
        })}
        actions={actions}
      />,
    );
    expect(screen.getByText(/等待审批/)).toBeTruthy();
    expect(screen.getByText('已阻塞')).toBeTruthy();
  });

  it('动作菜单按状态显隐：Backlog 仅显示编辑/详情，不显示执行/指派', async () => {
    render(<TaskCard task={makeTask({ status: 'Backlog' })} actions={actions} />);
    fireEvent.click(screen.getByLabelText('任务操作'));

    expect(await screen.findByText('查看详情')).toBeTruthy();
    expect(await screen.findByText('编辑')).toBeTruthy();
    expect(screen.queryByText('执行')).toBeNull();
    expect(screen.queryByText('指派')).toBeNull();
  });

  it.each([
    { workItemKind: 'issue', triageState: 'accepted' },
    { workItemKind: 'defect', triageState: 'pending_triage' },
    { workItemKind: 'defect', triageState: 'need_info' },
  ] as const)('待分诊和问题单没有指派或执行入口 %j', async input => {
    render(<TaskCard task={makeTask({ ...input, status: 'Ready' })} actions={actions} />);
    fireEvent.click(screen.getByLabelText('任务操作'));
    await screen.findByText('查看详情');
    expect(screen.queryByText(/^(执行|指派|纳入自动调度)$/)).toBeNull();
  });

  it('Failed 卡动作菜单显示「重新打开」', async () => {
    render(
      <TaskCard
        task={makeTask({ status: 'Failed', boardColumn: 'Failed' })}
        actions={actions}
      />,
    );
    fireEvent.click(screen.getByLabelText('任务操作'));

    expect(await screen.findByText('重新打开')).toBeTruthy();
    expect(await screen.findByText('归档')).toBeTruthy();
  });

  it('卡片描述清洗 Markdown 标记，并优先展示 Agent 友好名称', () => {
    render(
      <TaskCard
        task={makeTask({
          description: '## 2026-09-21 审计\n**核心结论** `code`',
          preferredAgentId: 'preferred',
          executionView: {
            boardBucket: 'Running',
            isComplete: true,
            activeExecutions: [{ agentId: 'default.global_general-assistant.6a8', startedAtUtc: '2026-12-20T12:34:56Z' }],
          },
        })}
        actions={actions}
        agentNameMap={{
          'default.global_general-assistant.6a8': '通用助手',
        }}
      />,
    );

    expect(screen.getByText('2026-09-21 审计 核心结论 code')).toBeTruthy();
    expect(screen.getByText('通用助手')).toBeTruthy();
  });

  it('展示人类可读编号，缺陷卡片渲染红色 BUG 与严重度徽标', () => {
    render(
      <TaskCard
        task={makeTask({
          taskId: 'defect-1',
          displayKey: '#256',
          workItemKind: 'defect',
          defectSeverity: 'critical',
          title: '详情抽屉闪烁',
        })}
        actions={actions}
      />,
    );
    expect(screen.getByText('#256')).toBeTruthy();
    expect(screen.getByText('BUG')).toBeTruthy();
    expect(screen.getByText('严重 S1')).toBeTruthy();
  });
});
