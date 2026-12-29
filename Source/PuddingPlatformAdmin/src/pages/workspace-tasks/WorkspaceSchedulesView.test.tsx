import {
  act,
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from '@testing-library/react';
import { App } from 'antd';
import * as React from 'react';
import { WorkspaceSchedulesView } from './WorkspaceSchedulesView';

const mockListSchedules = jest.fn();
const mockCreateSchedule = jest.fn();
const mockUpdateSchedule = jest.fn();
const mockToggleSchedule = jest.fn();
const mockTriggerNow = jest.fn();
const mockDeleteSchedule = jest.fn();
const mockListRuns = jest.fn();
const mockPreview = jest.fn();
const mockListDefinitions = jest.fn();

jest.mock('@/services/platform/schedulesApi', () => {
  const actual = jest.requireActual('@/services/platform/schedulesApi');
  return {
    ...actual,
    listWorkspaceSchedules: (...args: unknown[]) => mockListSchedules(...args),
    createWorkspaceSchedule: (...args: unknown[]) => mockCreateSchedule(...args),
    updateWorkspaceSchedule: (...args: unknown[]) => mockUpdateSchedule(...args),
    toggleWorkspaceSchedule: (...args: unknown[]) => mockToggleSchedule(...args),
    triggerWorkspaceScheduleNow: (...args: unknown[]) => mockTriggerNow(...args),
    deleteWorkspaceSchedule: (...args: unknown[]) => mockDeleteSchedule(...args),
    listWorkspaceScheduleRuns: (...args: unknown[]) => mockListRuns(...args),
    previewWorkspaceSchedule: (...args: unknown[]) => mockPreview(...args),
  };
});

jest.mock('@/services/platform/pipelineApi', () => ({
  listPipelineDefinitions: (...args: unknown[]) => mockListDefinitions(...args),
}));

const originalRaf = window.requestAnimationFrame;
const originalCancelRaf = window.cancelAnimationFrame;
beforeAll(() => {
  window.requestAnimationFrame = ((cb: FrameRequestCallback) =>
    window.setTimeout(() => cb(Date.now()), 0)) as typeof window.requestAnimationFrame;
  window.cancelAnimationFrame = ((id: number) =>
    window.clearTimeout(id)) as typeof window.cancelAnimationFrame;
});
afterAll(() => {
  window.requestAnimationFrame = originalRaf;
  window.cancelAnimationFrame = originalCancelRaf;
});

const sampleAgents: any[] = [
  {
    agentId: 'default.dev.1',
    name: 'dev-agent',
    displayName: '研发助手',
    isEnabled: true,
  },
];

const sampleDefinitions: any[] = [
  {
    graphId: 'wf-daily-report',
    workspaceId: 'default',
    title: '每日研发周报流水线',
    currentRevision: 2,
  },
];

const taskSchedule: any = {
  scheduleId: 'sch-task-1',
  workspaceId: 'default',
  name: '每周一研发周报',
  description: '汇总上周已完成任务',
  cronExpression: '0 9 * * 1',
  timeZoneId: 'Asia/Shanghai',
  handler: 'workspace_task',
  payload: {
    title: '生成本周研发周报',
    description: '整理交付与阻塞项',
    priority: 'p2',
    taskType: 'general',
    preferredAgentId: 'default.dev.1',
    executionWindow: 'anytime',
    autoDispatchEnabled: true,
    allowAgentFallback: false,
  },
  catchUpPolicy: 'skip',
  concurrencyPolicy: 'forbid',
  isEnabled: true,
  nextRunAtUtc: '2026-12-28T01:00:00Z',
  lastRunAtUtc: '2026-12-21T01:00:05Z',
  lastRunStatus: 'dispatched',
  lastTaskId: 'task-abc-123',
  revision: 4,
};

const workflowSchedule: any = {
  scheduleId: 'sch-wf-2',
  workspaceId: 'default',
  name: '每日夜间巡检流水线',
  cronExpression: '30 2 * * *',
  timeZoneId: 'Asia/Shanghai',
  handler: 'workspace_workflow',
  payload: {
    graphId: 'wf-daily-report',
    inputJson: '{"scope":"yesterday"}',
    titleTemplate: '夜间巡检',
  },
  catchUpPolicy: 'run_once',
  concurrencyPolicy: 'forbid',
  isEnabled: false,
  lastRunAtUtc: '2026-12-24T18:30:02Z',
  lastRunStatus: 'dispatched',
  lastWorkflowRunId: 'run-wf-789',
  revision: 2,
};

const systemSchedule: any = {
  scheduleId: 'sch-sys-3',
  workspaceId: 'default',
  name: '系统每日房屋巡检',
  cronExpression: '0 3 * * *',
  timeZoneId: 'Asia/Shanghai',
  handler: 'inspect_house',
  payload: {},
  catchUpPolicy: 'skip',
  concurrencyPolicy: 'forbid',
  isEnabled: true,
  nextRunAtUtc: '2026-12-26T19:00:00Z',
  revision: 1,
};

const sampleRuns: any[] = [
  {
    runId: 'srun-1',
    scheduleId: 'sch-task-1',
    scheduledFireTimeUtc: '2026-12-21T01:00:00Z',
    startedAtUtc: '2026-12-21T01:00:03Z',
    triggerMode: 'scheduled',
    status: 'dispatched',
    taskId: 'task-abc-123',
  },
  {
    runId: 'srun-2',
    scheduleId: 'sch-task-1',
    scheduledFireTimeUtc: '2026-12-22T02:00:00Z',
    startedAtUtc: '2026-12-22T02:00:01Z',
    triggerMode: 'manual',
    status: 'skipped_concurrent',
  },
  {
    runId: 'srun-3',
    scheduleId: 'sch-task-1',
    scheduledFireTimeUtc: '2026-12-23T01:00:00Z',
    startedAtUtc: '2026-12-23T01:00:01Z',
    triggerMode: 'manual',
    status: 'dispatched',
    workflowRunId: 'run-wf-999',
  },
];

const validPreviewResponse: any = {
  valid: true,
  normalizedCron: '0 9 * * *',
  timeZoneId: 'Asia/Shanghai',
  minIntervalMinutes: 1440,
  nextOccurrencesUtc: [
    '2026-12-26T01:00:00Z',
    '2026-12-27T01:00:00Z',
    '2026-12-28T01:00:00Z',
  ],
};

function renderSchedules(props?: Record<string, any>) {
  return render(
    <App>
      <WorkspaceSchedulesView
        workspaceId="default"
        agents={sampleAgents}
        {...props}
      />
    </App>,
  );
}

describe('WorkspaceSchedulesView 定时计划完整交互与权限收敛', () => {
  beforeEach(() => {
    jest.clearAllMocks();
    mockListSchedules.mockResolvedValue({
      items: [taskSchedule, workflowSchedule, systemSchedule],
    });
    mockListDefinitions.mockResolvedValue(sampleDefinitions);
    mockPreview.mockResolvedValue(validPreviewResponse);
    mockListRuns.mockResolvedValue({
      items: sampleRuns,
      total: sampleRuns.length,
    });
    mockToggleSchedule.mockImplementation(
      async (_ws: string, _id: string, body: { isEnabled: boolean }) => ({
        ...taskSchedule,
        isEnabled: body.isEnabled,
        revision: taskSchedule.revision + 1,
      }),
    );
    mockTriggerNow.mockResolvedValue({
      runId: 'srun-now',
      scheduleId: 'sch-task-1',
      scheduledFireTimeUtc: '2026-12-25T08:00:00Z',
      startedAtUtc: '2026-12-25T08:00:00Z',
      triggerMode: 'manual',
      status: 'dispatched',
      taskId: 'task-new-99',
    });
    mockCreateSchedule.mockResolvedValue({
      ...taskSchedule,
      scheduleId: 'sch-created-1',
    });
    mockUpdateSchedule.mockResolvedValue({
      ...taskSchedule,
      revision: 5,
    });
    mockDeleteSchedule.mockResolvedValue(undefined);
  });

  it('列表展示任务卡、工作流、系统巡检计划，并支持最近结果直达与系统计划写保护', async () => {
    const onJumpToTask = jest.fn();
    const onJumpToWorkflowRun = jest.fn();

    renderSchedules({ onJumpToTask, onJumpToWorkflowRun });

    await screen.findByText('每周一研发周报');
    expect(screen.getByText('任务卡')).toBeTruthy();
    expect(screen.getByText('智能体：研发助手')).toBeTruthy();
    expect(screen.getByText('工作流')).toBeTruthy();
    expect(screen.getByText('每日研发周报流水线')).toBeTruthy();
    expect(screen.getByText('系统巡检')).toBeTruthy();
    expect(screen.getByText('系统保留')).toBeTruthy();

    // 点击最近结果直达任务详情与工作流运行
    fireEvent.click(screen.getByTestId('schedule-last-result-jump-sch-task-1'));
    expect(onJumpToTask).toHaveBeenCalledWith('task-abc-123');

    fireEvent.click(screen.getByTestId('schedule-last-result-jump-sch-wf-2'));
    expect(onJumpToWorkflowRun).toHaveBeenCalledWith('run-wf-789');

    // inspect_house 系统计划隐藏写操作，仅保留运行记录
    expect(screen.queryByTestId('schedule-toggle-sch-sys-3')).toBeNull();
    expect(screen.queryByTestId('schedule-trigger-sch-sys-3')).toBeNull();
    expect(screen.queryByTestId('schedule-edit-sch-sys-3')).toBeNull();
    expect(screen.queryByTestId('schedule-delete-sch-sys-3')).toBeNull();
    expect(screen.getByTestId('schedule-runs-sch-sys-3')).toBeTruthy();
  });

  it('支持启停开关、立即试跑与运行记录抽屉跳转', async () => {
    const onJumpToTask = jest.fn();
    const onJumpToWorkflowRun = jest.fn();
    renderSchedules({ onJumpToTask, onJumpToWorkflowRun });

    await screen.findByText('每周一研发周报');

    // 切换启停开关
    fireEvent.click(screen.getByTestId('schedule-toggle-sch-task-1'));
    await waitFor(() => {
      expect(mockToggleSchedule).toHaveBeenCalledWith('default', 'sch-task-1', {
        isEnabled: false,
        expectedRevision: 4,
      });
    });

    // 立即试跑
    fireEvent.click(screen.getByTestId('schedule-trigger-sch-task-1'));
    await waitFor(() => {
      expect(mockTriggerNow).toHaveBeenCalledWith('default', 'sch-task-1');
    });

    // 打开运行记录抽屉并跳转任务卡与工作流运行
    fireEvent.click(screen.getByTestId('schedule-runs-sch-task-1'));
    await waitFor(() => {
      expect(mockListRuns).toHaveBeenCalledWith('default', 'sch-task-1', 20, 0);
    });
    const runsTable = await screen.findByTestId('schedule-runs-table');
    expect(within(runsTable).getByText('定时触发')).toBeTruthy();
    expect(within(runsTable).getAllByText('手动试跑').length).toBeGreaterThan(0);
    expect(within(runsTable).getByText('并发跳过')).toBeTruthy();

    fireEvent.click(screen.getByTestId('schedule-run-jump-task-srun-1'));
    expect(onJumpToTask).toHaveBeenCalledWith('task-abc-123');

    // 重新打开运行记录验证工作流跳转
    fireEvent.click(screen.getByTestId('schedule-runs-sch-task-1'));
    await screen.findByTestId('schedule-run-jump-workflow-srun-3');
    fireEvent.click(screen.getByTestId('schedule-run-jump-workflow-srun-3'));
    expect(onJumpToWorkflowRun).toHaveBeenCalledWith('run-wf-999');
  });

  it('ReadOnly 成员收敛全部写操作入口，仅允许查看列表与运行记录', async () => {
    const onJumpToTask = jest.fn();
    renderSchedules({ readOnly: true, onJumpToTask });

    await screen.findByText('每周一研发周报');

    expect(screen.queryByTestId('schedules-create-btn')).toBeNull();
    expect(screen.queryByTestId('schedule-toggle-sch-task-1')).toBeNull();
    expect(screen.queryByTestId('schedule-trigger-sch-task-1')).toBeNull();
    expect(screen.queryByTestId('schedule-edit-sch-task-1')).toBeNull();
    expect(screen.queryByTestId('schedule-delete-sch-task-1')).toBeNull();

    // 仍可打开运行记录抽屉
    fireEvent.click(screen.getByTestId('schedule-runs-sch-task-1'));
    await waitFor(() => {
      expect(mockListRuns).toHaveBeenCalledWith('default', 'sch-task-1', 20, 0);
    });

    // 仍可打开只读详情抽屉并实时预览未来 3 次触发时间，且不展示保存提交按钮
    fireEvent.click(screen.getByTestId('schedule-view-sch-task-1'));
    await screen.findByTestId('schedule-preview-occurrences');
    expect(screen.queryByTestId('schedule-submit-btn')).toBeNull();
    expect(screen.getByTestId('schedule-drawer-close-btn')).toBeTruthy();
  });

  it('创建抽屉：实时展示未来 3 次本地触发时间，<5 分钟高频 Cron 标红拦截提交', async () => {
    renderSchedules();
    await screen.findByText('每周一研发周报');

    fireEvent.click(screen.getByTestId('schedules-create-btn'));
    await screen.findByTestId('schedule-preview-box');

    // 默认每天 09:00 触发预览并展示未来 3 次时间
    await waitFor(() => {
      expect(mockPreview).toHaveBeenCalledWith('default', {
        cronExpression: '0 9 * * *',
        timeZoneId: 'Asia/Shanghai',
        count: 3,
      });
    });

    const occurrences = await screen.findByTestId('schedule-preview-occurrences');
    expect(occurrences.textContent).toContain('第 1 次');
    expect(occurrences.textContent).toContain('第 2 次');
    expect(occurrences.textContent).toContain('第 3 次');
    expect(occurrences.textContent).toContain('2026-12-26 09:00:00');
    expect(
      (screen.getByTestId('schedule-submit-btn') as HTMLButtonElement).disabled,
    ).toBe(false);

    // 切换到「自定义 Cron」输入 * * * * *（<5 分钟）
    mockPreview.mockResolvedValueOnce({
      valid: false,
      errorCode: 'schedule.interval_too_short',
      errorMessage: 'Interval must be at least 5 minutes',
      timeZoneId: 'Asia/Shanghai',
      minIntervalMinutes: 1,
      nextOccurrencesUtc: [],
    });

    const cronMode = screen.getByTestId('schedule-cron-mode');
    fireEvent.click(within(cronMode).getByText('自定义 Cron'));
    const customInput = await screen.findByTestId('schedule-custom-cron-input');
    fireEvent.change(customInput, { target: { value: '* * * * *' } });

    const errorBanner = await screen.findByTestId('schedule-preview-error');
    expect(errorBanner.textContent).toContain('5 分钟');
    expect(
      (screen.getByTestId('schedule-submit-btn') as HTMLButtonElement).disabled,
    ).toBe(true);
  });

  it('创建抽屉：支持任务卡与工作流目标切换并提交规范化契约载荷', async () => {
    renderSchedules();
    await screen.findByText('每周一研发周报');

    fireEvent.click(screen.getByTestId('schedules-create-btn'));
    await screen.findByTestId('schedule-preview-occurrences');

    // 默认处于「创建任务卡」模式
    expect(screen.getByTestId('schedule-target-task-fields')).toBeTruthy();

    // 切换到「触发工作流」模式
    const handlerSwitch = screen.getByTestId('schedule-handler-switch');
    fireEvent.click(within(handlerSwitch).getByText('触发工作流'));
    expect(await screen.findByTestId('schedule-target-workflow-fields')).toBeTruthy();

    // 切回「创建任务卡」填写并提交
    fireEvent.click(within(handlerSwitch).getByText('创建任务卡'));
    await screen.findByTestId('schedule-target-task-fields');

    fireEvent.change(screen.getByTestId('schedule-name-input'), {
      target: { value: '每日构建巡检' },
    });
    fireEvent.change(screen.getByTestId('schedule-task-title-input'), {
      target: { value: '检查昨夜构建与测试结果' },
    });

    // 切换到「每小时」预设，验证表达式同步为 0 * * * *
    mockPreview.mockResolvedValueOnce({
      ...validPreviewResponse,
      normalizedCron: '0 * * * *',
      minIntervalMinutes: 60,
    });
    const cronMode = screen.getByTestId('schedule-cron-mode');
    fireEvent.click(within(cronMode).getByText('每小时'));
    expect(screen.getByTestId('schedule-cron-synced-value').textContent).toBe(
      '0 * * * *',
    );

    await waitFor(() => {
      expect(mockPreview).toHaveBeenCalledWith('default', {
        cronExpression: '0 * * * *',
        timeZoneId: 'Asia/Shanghai',
        count: 3,
      });
    });

    await act(async () => {
      fireEvent.click(screen.getByTestId('schedule-submit-btn'));
    });

    await waitFor(() => {
      expect(mockCreateSchedule).toHaveBeenCalledWith(
        'default',
        expect.objectContaining({
          name: '每日构建巡检',
          cronExpression: '0 * * * *',
          timeZoneId: 'Asia/Shanghai',
          handler: 'workspace_task',
          catchUpPolicy: 'skip',
          concurrencyPolicy: 'forbid',
          isEnabled: true,
          payload: expect.objectContaining({
            title: '检查昨夜构建与测试结果',
            priority: 'p2',
            taskType: 'general',
            executionWindow: 'anytime',
            autoDispatchEnabled: true,
            allowAgentFallback: false,
          }),
        }),
      );
    });
  });

  it('编辑抽屉：回填既有配置并携带 expectedRevision 提交更新', async () => {
    renderSchedules();
    await screen.findByText('每周一研发周报');

    fireEvent.click(screen.getByTestId('schedule-edit-sch-task-1'));
    await screen.findByTestId('schedule-preview-occurrences');

    expect(screen.getByTestId('schedule-cron-synced-value').textContent).toBe(
      '0 9 * * 1',
    );

    fireEvent.change(screen.getByTestId('schedule-name-input'), {
      target: { value: '每周一研发周报（修订）' },
    });

    await act(async () => {
      fireEvent.click(screen.getByTestId('schedule-submit-btn'));
    });

    await waitFor(() => {
      expect(mockUpdateSchedule).toHaveBeenCalledWith(
        'default',
        'sch-task-1',
        expect.objectContaining({
          expectedRevision: 4,
          name: '每周一研发周报（修订）',
          handler: 'workspace_task',
        }),
      );
    });
  });

  it('创建抽屉：切换触发工作流后校验 JSON 并提交 workspace_workflow 载荷', async () => {
    renderSchedules();
    await screen.findByText('每周一研发周报');

    fireEvent.click(screen.getByTestId('schedules-create-btn'));
    await screen.findByTestId('schedule-preview-occurrences');

    fireEvent.change(screen.getByTestId('schedule-name-input'), {
      target: { value: '定时触发研发流水线' },
    });

    const handlerSwitch = screen.getByTestId('schedule-handler-switch');
    fireEvent.click(within(handlerSwitch).getByText('触发工作流'));
    await screen.findByTestId('schedule-target-workflow-fields');

    const jsonInput = screen.getByTestId('schedule-workflow-input-json');
    fireEvent.change(jsonInput, { target: { value: '{bad json' } });

    await act(async () => {
      fireEvent.click(screen.getByTestId('schedule-submit-btn'));
    });
    expect(mockCreateSchedule).not.toHaveBeenCalled();

    fireEvent.change(jsonInput, { target: { value: '{"scope":"yesterday"}' } });
    await act(async () => {
      fireEvent.click(screen.getByTestId('schedule-submit-btn'));
    });

    await waitFor(() => {
      expect(mockCreateSchedule).toHaveBeenCalledWith(
        'default',
        expect.objectContaining({
          name: '定时触发研发流水线',
          handler: 'workspace_workflow',
          payload: expect.objectContaining({
            graphId: 'wf-daily-report',
            inputJson: '{"scope":"yesterday"}',
          }),
        }),
      );
    });
  });

  it('支持删除定时计划（带确认弹窗）', async () => {
    renderSchedules();
    await screen.findByText('每周一研发周报');

    fireEvent.click(screen.getByTestId('schedule-delete-sch-task-1'));
    const confirmBtn = await screen.findByRole('button', { name: '删 除' });
    fireEvent.click(confirmBtn);

    await waitFor(() => {
      expect(mockDeleteSchedule).toHaveBeenCalledWith('default', 'sch-task-1');
    });
  });

  it('运行记录超过一页时支持 offset 服务端分页，系统计划支持只读查看与预览', async () => {
    const firstPage = Array.from({ length: 20 }, (_, i) => ({
      runId: `srun-p1-${i}`,
      scheduleId: 'sch-task-1',
      scheduledFireTimeUtc: '2026-12-21T01:00:00Z',
      startedAtUtc: '2026-12-21T01:00:03Z',
      triggerMode: 'scheduled',
      status: 'dispatched',
    }));
    const secondPage = [
      {
        runId: 'srun-p2-0',
        scheduleId: 'sch-task-1',
        scheduledFireTimeUtc: '2026-12-20T01:00:00Z',
        startedAtUtc: '2026-12-20T01:00:03Z',
        triggerMode: 'manual',
        status: 'failed',
        error: '模拟失败',
      },
    ];
    mockListRuns
      .mockResolvedValueOnce({ items: firstPage, total: 21 })
      .mockResolvedValueOnce({ items: secondPage, total: 21 });

    renderSchedules();
    await screen.findByText('每周一研发周报');

    fireEvent.click(screen.getByTestId('schedule-runs-sch-task-1'));
    await waitFor(() => {
      expect(mockListRuns).toHaveBeenCalledWith('default', 'sch-task-1', 20, 0);
    });
    expect(await screen.findByText('当前第 1-20 条 / 共 21 条记录')).toBeTruthy();

    fireEvent.click(screen.getByTitle('2'));
    await waitFor(() => {
      expect(mockListRuns).toHaveBeenCalledWith('default', 'sch-task-1', 20, 20);
    });
    expect(await screen.findByText('模拟失败')).toBeTruthy();

    // 系统巡检计划支持只读查看并展示系统说明
    fireEvent.click(screen.getByTestId('schedule-view-sch-sys-3'));
    expect(await screen.findByTestId('schedule-system-target-info')).toBeTruthy();
    expect(screen.queryByTestId('schedule-submit-btn')).toBeNull();
  });

  it('新建抽屉自动过滤平台内置单卡模板与不可用智能体，并在版本冲突时刷新列表', async () => {
    mockListDefinitions.mockResolvedValue([
      {
        graphId: 'authoritative-single',
        workspaceId: 'default',
        title: '平台单卡内置模板',
        currentRevision: 1,
      },
      ...sampleDefinitions,
    ]);
    mockUpdateSchedule.mockRejectedValueOnce({
      response: { status: 409, data: { code: 'schedule.version_conflict' } },
    });

    renderSchedules({
      agents: [
        ...sampleAgents,
        {
          agentId: 'default.disabled.2',
          name: 'disabled-agent',
          displayName: '已停用助手',
          isEnabled: false,
        },
        {
          agentId: 'default.frozen.3',
          name: 'frozen-agent',
          displayName: '已冻结助手',
          isEnabled: true,
          isFrozen: true,
        },
        {
          agentId: 'default.taskbound.4',
          name: 'taskbound-agent',
          displayName: '临时任务助手',
          isEnabled: true,
          lifecycle: 'TaskBound',
        },
      ],
    });
    await screen.findByText('每周一研发周报');

    // 新建时切换到工作流：默认选中应跳过 authoritative-single，落到 wf-daily-report
    fireEvent.click(screen.getByTestId('schedules-create-btn'));
    await screen.findByTestId('schedule-preview-occurrences');
    fireEvent.change(screen.getByTestId('schedule-name-input'), {
      target: { value: '过滤内置模板校验' },
    });
    const handlerSwitch = screen.getByTestId('schedule-handler-switch');
    fireEvent.click(within(handlerSwitch).getByText('触发工作流'));
    await screen.findByTestId('schedule-target-workflow-fields');

    await act(async () => {
      fireEvent.click(screen.getByTestId('schedule-submit-btn'));
    });
    await waitFor(() => {
      expect(mockCreateSchedule).toHaveBeenCalledWith(
        'default',
        expect.objectContaining({
          handler: 'workspace_workflow',
          payload: expect.objectContaining({ graphId: 'wf-daily-report' }),
        }),
      );
    });

    // 编辑保存遇到 409 schedule.version_conflict 自动触发重新加载列表
    const callsBeforeConflict = mockListSchedules.mock.calls.length;
    fireEvent.click(screen.getByTestId('schedule-edit-sch-task-1'));
    await screen.findByTestId('schedule-preview-occurrences');
    await act(async () => {
      fireEvent.click(screen.getByTestId('schedule-submit-btn'));
    });
    await waitFor(() => {
      expect(mockListSchedules.mock.calls.length).toBeGreaterThan(
        callsBeforeConflict,
      );
    });
  });
});
