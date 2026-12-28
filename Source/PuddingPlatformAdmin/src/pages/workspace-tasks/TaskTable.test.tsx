/**
 * TaskTable 结构契约测试（任务看板列表视图：表头固定 + 表格独立滚动）。
 *
 * ⚠️ 诚实声明（必须保留）：jsdom **没有布局引擎**，也不应用 CSS 的布局效果。
 *    因此本测试**无法证明滚动行为正确**——「表头是否真的吸顶」「内容是否真的在
 *    自身区域内滚动」「滚动容器高度是否真的被 flex 撑开」都只能在真实浏览器里
 *    人工确认。它能防住的只有结构性回归：
 *      ① 滚动容器（data-testid="tasks-table-scroll-host"）被误删；
 *      ② 滚动容器被改成不可滚（overflow != auto）；
 *      ③ 高度兜底（minHeight）被删掉 ⇒ 祖先高度未解析时容器塌成 0、表格看不见；
 *      ④ 表格数据被挪出滚动宿主（例如被包进另一个空容器）。
 */
import { fireEvent, render, screen } from '@testing-library/react';
import { App } from 'antd';
import React from 'react';
import { TaskDagContext } from './TaskDagContext';
import { navigateRows, TaskTable } from './TaskTable';
type TaskDto = import('./types').TaskDto;
type TaskDagNodeDto = import('@/services/taskDagApi').TaskDagNodeDto;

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

const noop = () => {};

function renderTable(items: TaskDto[]) {
  return render(
    <App>
      <TaskTable
        items={items}
        onOpen={noop}
        onBatchRemove={noop}
        onBatchStatus={noop}
      />
    </App>,
  );
}

describe('TaskTable 结构契约（表头固定 + 表格独立滚动）', () => {
  it('仅看待我确认时 7 条命中和 3 个上下文父行分开，分组头不参与导航或批量操作', () => {
    const parents = [1, 2, 3].map(n => makeTask({
      taskId: `p${n}`, title: `父任务${n}`, status: 'Blocked', priority: 'p0',
    }));
    const hits = Array.from({ length: 7 }, (_, i) => makeTask({
      taskId: `c${i}`, title: `待确认${i}`, parentTaskId: parents[i % 3].taskId, status: 'NeedsReview',
    }));
    const onOpen = jest.fn();
    render(<App><TaskTable filtered items={hits} source={[...parents, ...hits]}
      onOpen={onOpen} onBatchRemove={noop} onBatchStatus={noop} /></App>);
    const host = screen.getByTestId('tasks-table-scroll-host');
    expect(host.querySelectorAll('[data-task-open]')).toHaveLength(7);
    expect(screen.getAllByText('仅作层级展示')).toHaveLength(3);
    const header = screen.getByText('父任务1').closest('tr');
    expect(header?.querySelector('input, [data-task-open], [data-task-field]')).toBeNull();
    expect(header?.textContent).not.toMatch(/P0|已阻塞|需要关注/);
    navigateRows(host, undefined, 1);
    expect(onOpen).toHaveBeenCalledWith(expect.objectContaining({ status: 'NeedsReview' }));
    fireEvent.click(screen.getByText('全选当前页'));
    expect(screen.getByText('已选 7 项')).toBeTruthy();
    fireEvent.click(screen.getByText('仅看命中项'));
    expect(screen.queryByText('仅作层级展示')).toBeNull();
    expect(host.querySelectorAll('tr[data-row-key]')).toHaveLength(7);
    fireEvent.click(screen.getByText('显示父任务'));
    expect(screen.getAllByText('仅作层级展示')).toHaveLength(3);
  });

  it('表头和工具栏都只选择展开的行，反选与清空不误选折叠的子任务', () => {
    renderTable([
      makeTask({ taskId: 'parent', title: '父任务' }),
      makeTask({ taskId: 'child', parentTaskId: 'parent', title: '子任务' }),
      makeTask({ taskId: 'other', title: '另一张卡' }),
    ]);
    // Ant's sticky table mirrors the header in the measurement table.
    fireEvent.click(screen.getAllByLabelText('选择当前页任务')[0]);
    expect(screen.getByText('已选 2 项')).toBeTruthy();
    fireEvent.click(screen.getByLabelText('展开父任务的子任务'));
    fireEvent.click(screen.getByRole('button', { name: /反\s*选/ }));
    expect(screen.getByText('已选 1 项')).toBeTruthy();
    expect(screen.getByText('子任务').closest('tr')?.querySelector<HTMLInputElement>('input[type=checkbox]')?.checked).toBe(true);
    fireEvent.click(screen.getByText('清空选择'));
    expect(screen.queryByText('批量设置调度策略模板')).toBeNull();
  });

  it('用实际执行者替换首选，未开工时标出待接手', () => {
    renderTable([
      makeTask({ taskId: 'a', preferredAgentId: '首选甲', executionView: {
        boardBucket: 'Running', isComplete: true,
        activeExecutions: ['乙', '丙'].map((agentId) => ({ agentId, startedAtUtc: '2026-12-20T12:00:00Z' })),
      } }),
      makeTask({ taskId: 'b', executionView: {
        boardBucket: 'Ready', isComplete: true, assignedPendingAgent: '丁', activeExecutions: [],
      } }),
      makeTask({ taskId: 'c', status: 'NeedsReview', executionView: {
        boardBucket: 'Waiting', isComplete: true, activeExecutions: [],
        ownerReply: { assignmentId: 'latest', agentId: '戊', startedAtUtc: '2026-12-20T12:00:00Z', completedAtUtc: '2026-12-20T12:00:02Z' },
      } }),
    ]);
    expect(screen.getByText('乙 等 2 人')).toBeTruthy();
    expect(screen.getByText('已派给 丁 · 待接手')).toBeTruthy();
    expect(screen.getByText('戊 · 已回复')).toBeTruthy();
    expect(screen.queryByText('首选甲')).toBeNull();
  });

  it('滚动宿主存在、可滚且保留 minHeight 兜底（祖先高度未解析也不会塌成 0）', () => {
    renderTable([makeTask({ title: '契约任务' })]);

    const host = screen.getByTestId('tasks-table-scroll-host');
    expect(host).toBeTruthy();
    expect(host.style.overflow).toBe('auto');
    // 兜底高度：设计上要求 ≥240，绝不允许出现「滚动容器高度塌成 0、表格看不见」。
    expect(Number.parseInt(host.style.minHeight, 10)).toBeGreaterThanOrEqual(240);
    // flex 收缩/增长声明：表格占满内容槽剩余高度（jsdom 无法验证布局效果）。
    expect(host.getAttribute('style')).toContain('flex');
  });

  it('表格数据仍可见，且位于滚动宿主内部（没有被藏进空容器里）', () => {
    renderTable([makeTask({ title: '契约任务' })]);

    const host = screen.getByTestId('tasks-table-scroll-host');
    const title = screen.getByText('契约任务');
    expect(title).toBeTruthy();
    expect(host.contains(title)).toBe(true);
  });

  it('滚动宿主不依赖 calc 魔法数字（祖先高度失效时仍靠 minHeight 可用）', () => {
    renderTable([makeTask({ title: '契约任务' })]);

    const host = screen.getByTestId('tasks-table-scroll-host');
    const styleAttr = host.getAttribute('style') ?? '';
    expect(styleAttr).not.toContain('calc(');
  });

  it('展示人类可读编号、缺陷 BUG+严重度徽标、默认降噪列与编号正倒序切换', () => {
    localStorage.clear();
    renderTable([
      makeTask({
        taskId: 't-old',
        taskNumber: 12,
        displayKey: '#12',
        title: '旧任务',
        createdAtUtc: '2026-12-01T00:00:00Z',
      }),
      makeTask({
        taskId: 't-bug',
        taskNumber: 256,
        displayKey: '#256',
        title: '登录崩溃缺陷',
        workItemKind: 'defect',
        defectSeverity: 'blocker',
        createdAtUtc: '2026-12-20T00:00:00Z',
      }),
      makeTask({
        taskId: 'legacy-abcdef1234',
        title: '无编号历史任务',
        createdAtUtc: '2026-11-01T00:00:00Z',
      }),
    ]);

    expect(screen.getByText('#256')).toBeTruthy();
    expect(screen.getByText('#12')).toBeTruthy();
    expect(screen.getByText('无编号历史任务')).toBeTruthy();
    expect(document.body.textContent).not.toContain('legacy-a');
    expect(screen.getByText('BUG')).toBeTruthy();
    expect(screen.getByText('致命 S0')).toBeTruthy();

    // 默认隐藏噪音列（波次/依赖状态/并行组/原始状态）
    expect(screen.queryByText('波次')).toBeNull();
    expect(screen.queryByText('并行组')).toBeNull();
    expect(screen.queryByText('原始状态')).toBeNull();

    // 顶层默认编号倒序（#256 在 #12 前）
    const getRowKeys = () =>
      Array.from(document.querySelectorAll('tbody tr[data-row-key]')).map(
        (tr) => tr.getAttribute('data-row-key'),
      );
    expect(getRowKeys()).toEqual(['t-bug', 't-old', 'legacy-abcdef1234']);

    // 一键切换为编号正序
    fireEvent.click(screen.getByRole('button', { name: '切换编号正倒序' }));
    expect(getRowKeys()).toEqual(['t-old', 't-bug', 'legacy-abcdef1234']);
  });

  it('展开子任务行固定按子编号升序，并直显前置依赖编号胶囊可点击打开前置任务', () => {
    localStorage.clear();
    const onOpen = jest.fn();
    const parent = makeTask({
      taskId: 'p-256',
      taskNumber: 256,
      displayKey: '#256',
      title: '父任务 256',
      childCount: 2,
      completedChildCount: 1,
    });
    const sub1 = makeTask({
      taskId: 's-1',
      parentTaskId: 'p-256',
      taskNumber: 256,
      subtaskNumber: 1,
      displayKey: '#256_01',
      title: '后端接口',
      status: 'Completed',
    });
    const sub2 = makeTask({
      taskId: 's-2',
      parentTaskId: 'p-256',
      taskNumber: 256,
      subtaskNumber: 2,
      displayKey: '#256_02',
      title: '前端联调',
      status: 'Ready',
    });
    const sub3 = makeTask({
      taskId: 's-3',
      parentTaskId: 'p-256',
      taskNumber: 256,
      subtaskNumber: 3,
      displayKey: '#256_03',
      title: '端到端验收',
      status: 'Ready',
    });
    const dagNodes = new Map<string, TaskDagNodeDto>([
      ['s-1', { taskId: 's-1', displayKey: '#256_01', title: '后端接口', status: 'Completed', priority: 'p2', taskType: 'general', isContainer: false, isExternalAnchor: false, waveIndex: 0, dagState: 'completed', writeScopes: [], predecessorIds: [], successorIds: ['s-2', 's-3'], waitingOnTaskIds: [], brokenByTaskIds: [], onCriticalPath: false, version: 1 }],
      ['s-2', { taskId: 's-2', displayKey: '#256_02', title: '前端联调', status: 'Ready', priority: 'p2', taskType: 'general', isContainer: false, isExternalAnchor: false, waveIndex: 1, dagState: 'ready', writeScopes: [], predecessorIds: ['s-1'], successorIds: ['s-3'], waitingOnTaskIds: [], brokenByTaskIds: [], onCriticalPath: false, version: 1 }],
      ['s-3', { taskId: 's-3', displayKey: '#256_03', title: '端到端验收', status: 'Ready', priority: 'p2', taskType: 'general', isContainer: false, isExternalAnchor: false, waveIndex: 2, dagState: 'waiting_dependency', writeScopes: [], predecessorIds: ['s-1', 's-2'], successorIds: [], waitingOnTaskIds: ['s-2'], brokenByTaskIds: [], onCriticalPath: false, version: 1 }],
    ]);

    render(
      <App>
        <TaskDagContext.Provider value={{ nodes: dagNodes }}>
          <TaskTable
            items={[parent, sub3, sub2, sub1]}
            onOpen={onOpen}
            onBatchRemove={noop}
            onBatchStatus={noop}
          />
        </TaskDagContext.Provider>
      </App>,
    );

    // 顶层子任务进度条与计数
    expect(screen.getByText('1/3')).toBeTruthy();

    // 展开子任务
    const parentRow = screen.getByText('父任务 256').closest('tr')!;
    fireEvent.click(parentRow.querySelector('.ant-table-row-expand-icon')!);

    // 子任务严格按 #256_01 -> #256_02 -> #256_03 排列
    const rowKeys = Array.from(document.querySelectorAll('tbody tr[data-row-key]')).map(
      (tr) => tr.getAttribute('data-row-key'),
    );
    expect(rowKeys).toEqual(['p-256', 's-1', 's-2', 's-3']);

    // 前置依赖编号胶囊：已完成绿色 前置 #256_01 ✓，未完成琥珀色 等待 #256_02
    const donePills = screen.getAllByText('前置 #256_01 ✓');
    expect(donePills.length).toBeGreaterThanOrEqual(1);
    const waitingPill = screen.getByText('等待 #256_02');
    expect(waitingPill).toBeTruthy();

    // 点击等待前置胶囊直接打开对应前置任务 #256_02
    fireEvent.click(waitingPill);
    expect(onOpen).toHaveBeenCalledWith(expect.objectContaining({ taskId: 's-2' }));
  });

  it('1280px 窄屏自动隐藏创建时间列、次级操作收进单行摘要与「更多操作」菜单', async () => {
    localStorage.clear();
    const originalWidth = window.innerWidth;
    const setWidth = (w: number) =>
      Object.defineProperty(window, 'innerWidth', {
        configurable: true,
        writable: true,
        value: w,
      });

    try {
      setWidth(1280);
      const apply = jest.fn();
      const task = makeTask({
        taskId: 't-narrow',
        taskNumber: 473,
        displayKey: '#473',
        title: '一个用于验证窄屏下不会把标题挤成竖条并且次级操作收敛进更多菜单的长标题任务',
        moduleId: 'mod-1',
      });
      const workbench = {
        selected: [],
        select: jest.fn(),
        drag: jest.fn(),
        toolbar: null,
        ops: {
          busy: false,
          agents: [],
          apply,
          data: {
            modules: [{ moduleId: 'mod-1', name: '任务体验', defaultWriteScopes: [], sortOrder: 0 }],
            milestones: [{ milestoneId: 'ms-1', title: 'Wave 0', status: 'active' as const }],
            labels: [{ labelId: 'lb-1', name: 'P0', colorToken: 'red' as const }],
            labelsByTask: new Map([['t-narrow', [{ labelId: 'lb-1', name: 'P0', colorToken: 'red' as const }]]]),
            dependencies: new Map(),
            views: [],
            errors: [],
            pending: false,
            reload: jest.fn(),
            api: {} as never,
          },
        },
      };

      const view = render(
        <App>
          <TaskTable
            items={[task]}
            workbench={workbench}
            onOpen={noop}
            onOpenTab={noop}
            onBatchRemove={noop}
            onBatchStatus={noop}
          />
        </App>,
      );

      // 1280px (< 1366px) 自动隐藏「创建时间」列
      expect(screen.queryByText('创建时间')).toBeNull();

      // 不再在每行平铺「未排期」「+ 标签」「打开标签页」等撑高行高的占位按钮
      expect(screen.queryByText('未排期')).toBeNull();
      expect(screen.queryByText('+ 标签')).toBeNull();
      expect(screen.queryByText('打开标签页')).toBeNull();

      // 已设置的模块与标签仍以单行轻量摘要展示
      expect(screen.getByText('任务体验')).toBeTruthy();
      expect(screen.getByText('P0')).toBeTruthy();

      // 次级字段操作收敛到行末「更多操作」菜单
      fireEvent.click(screen.getByRole('button', { name: `更多操作 ${task.title}` }));
      expect(await screen.findByText('修改模块')).toBeTruthy();
      expect(screen.getByText('修改排期')).toBeTruthy();
      expect(screen.getByText('管理标签')).toBeTruthy();
      view.unmount();

      // >= 1366px 宽屏保留「创建时间」列
      setWidth(1440);
      render(
        <App>
          <TaskTable
            items={[task]}
            workbench={workbench}
            onOpen={noop}
            onBatchRemove={noop}
            onBatchStatus={noop}
          />
        </App>,
      );
      expect(screen.getAllByText('创建时间').length).toBeGreaterThan(0);
    } finally {
      setWidth(originalWidth);
    }
  });
});
