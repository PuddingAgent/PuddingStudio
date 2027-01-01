import { EditorView } from '@codemirror/view';
import * as React from 'react';
import { App } from 'antd';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { createTask } from '@/services/platform/api';
import { DefectWorkbenchView } from './DefectWorkbenchView';
import { BUG_REPRO_TEMPLATE, QuickBugModal } from './QuickBugModal';
type TaskDto = import('./types').TaskDto;

jest.mock('@/services/platform/api', () => ({
  createTask: jest.fn(),
}));

function makeTask(overrides: Partial<TaskDto> = {}): TaskDto {
  return {
    taskId: 'task-1',
    workspaceId: 'ws',
    title: '普通任务',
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
    createdAtUtc: '2026-12-20T08:00:00Z',
    updatedAtUtc: '2026-12-20T08:00:00Z',
    ...overrides,
  };
}

describe('DefectWorkbenchView 与 QuickBugModal', () => {
  beforeEach(() => {
    jest.clearAllMocks();
  });

  it('展示 Bug 专属列、按严重度与编号筛选，并支持点击关联父任务跳转', () => {
    const onOpenTask = jest.fn();
    const onQuickBug = jest.fn();
    const parent = makeTask({
      taskId: 'parent-100',
      taskNumber: 100,
      displayKey: '#100',
      title: '任务中心改造需求',
      workItemKind: 'requirement',
    });
    const bugS0 = makeTask({
      taskId: 'bug-1',
      taskNumber: 256,
      displayKey: '#256',
      parentTaskId: 'parent-100',
      workItemKind: 'defect',
      defectSeverity: 'blocker',
      priority: 'p0',
      status: 'InProgress',
      title: '提交表单偶发白屏',
      preferredAgentId: 'agent-1',
      moduleId: 'mod-ui',
    });
    const bugS2 = makeTask({
      taskId: 'bug-2',
      taskNumber: 255,
      displayKey: '#255',
      workItemKind: 'defect',
      defectSeverity: 'major',
      priority: 'p2',
      status: 'Ready',
      title: '筛选按钮对齐偏差',
    });
    const closedBug = makeTask({
      taskId: 'bug-3',
      taskNumber: 200,
      displayKey: '#200',
      workItemKind: 'defect',
      defectSeverity: 'minor',
      status: 'Completed',
      title: '已修复历史缺陷',
    });

    render(
      <App>
        <DefectWorkbenchView
          items={[parent, bugS2, bugS0, closedBug]}
          agentNameMap={{ 'agent-1': '前端助手' }}
          modules={[{ moduleId: 'mod-ui', name: '前端界面', defaultWriteScopes: [], sortOrder: 0 }]}
          onOpenTask={onOpenTask}
          onQuickBug={onQuickBug}
        />
      </App>,
    );

    // 默认未闭环视角：展示 #256 与 #255，不展示已闭环 #200 和非缺陷 #100
    expect(screen.getByText('#256')).toBeTruthy();
    expect(screen.getByText('提交表单偶发白屏')).toBeTruthy();
    expect(screen.getByText('#255')).toBeTruthy();
    expect(screen.queryByText('已修复历史缺陷')).toBeNull();
    expect(screen.queryByText('任务中心改造需求')).toBeNull();
    expect(screen.getByText('前端界面')).toBeTruthy();

    // 点击关联父任务直达父任务
    fireEvent.click(screen.getByText(/关联 #100 任务中心改造需求/));
    expect(onOpenTask).toHaveBeenCalledWith(parent);

    // 按严重度快速筛选 S0
    fireEvent.click(screen.getByTestId('defect-severity-filter-blocker'));
    expect(screen.getByText('提交表单偶发白屏')).toBeTruthy();
    expect(screen.queryByText('筛选按钮对齐偏差')).toBeNull();

    // 取消 S0 后按编号搜索 #255
    fireEvent.click(screen.getByTestId('defect-severity-filter-blocker'));
    fireEvent.change(screen.getByLabelText('搜索缺陷'), { target: { value: '255' } });
    expect(screen.getByText('筛选按钮对齐偏差')).toBeTruthy();
    expect(screen.queryByText('提交表单偶发白屏')).toBeNull();

    // 切换已闭环视角
    fireEvent.change(screen.getByLabelText('搜索缺陷'), { target: { value: '' } });
    fireEvent.click(screen.getByText('已闭环 1'));
    expect(screen.getByText('已修复历史缺陷')).toBeTruthy();
    expect(screen.queryByText('提交表单偶发白屏')).toBeNull();
  });

  it('上级不在目录中时隐藏内部编号，仍能按完整标识跳转', () => {
    const parentTaskId = 'fce0cb5bdf7540c593fbdf2b0de5df2d';
    const onOpenTaskById = jest.fn();
    render(
      <App>
        <DefectWorkbenchView
          items={[makeTask({ parentTaskId, workItemKind: 'defect' })]}
          modules={[]}
          onOpenTask={jest.fn()}
          onOpenTaskById={onOpenTaskById}
          onQuickBug={jest.fn()}
        />
      </App>,
    );
    expect(document.body.textContent).not.toContain('fce0cb5b');
    fireEvent.click(screen.getByText('查看上级任务'));
    expect(onOpenTaskById).toHaveBeenCalledWith(parentTaskId);
  });

  it('QuickBugModal 预填缺陷类型、严重度联动优先级与复现步骤模板并正确提交', async () => {
    const created = makeTask({
      taskId: 'bug-new',
      taskNumber: 257,
      displayKey: '#257',
      workItemKind: 'defect',
      defectSeverity: 'blocker',
      priority: 'p0',
      title: '切换视图崩溃',
    });
    (createTask as jest.Mock).mockResolvedValueOnce(created);
    const onCreated = jest.fn();
    const onClose = jest.fn();

    render(
      <App>
        <QuickBugModal
          open
          workspaceId="ws"
          agents={[{ agentId: 'a1', displayName: '小布' } as any]}
          modules={[{ moduleId: 'm1', name: '任务中心', defaultWriteScopes: [], sortOrder: 0 }]}
          parentCandidates={[makeTask({ taskId: 'p1', displayKey: '#10', title: '父需求' })]}
          onClose={onClose}
          onExpand={jest.fn()}
          onCreated={onCreated}
        />
      </App>,
    );

    const descInput = await screen.findByRole('textbox', { name: '复现步骤与预期说明' });
    expect(EditorView.findFromDOM(descInput)?.state.doc.toString()).toBe(BUG_REPRO_TEMPLATE);

    fireEvent.change(screen.getByLabelText('Bug 标题'), { target: { value: '切换视图崩溃' } });
    fireEvent.click(screen.getByText('致命 S0'));
    fireEvent.click(screen.getByTestId('quick-bug-submit'));

    await waitFor(() => {
      expect(createTask).toHaveBeenCalledWith(
        'ws',
        expect.objectContaining({
          title: '切换视图崩溃',
          workItemKind: 'defect',
          defectSeverity: 'blocker',
          priority: 'p0',
          description: BUG_REPRO_TEMPLATE.trim(),
        }),
      );
    });
    expect(onCreated).toHaveBeenCalledWith(created);
    expect(onClose).toHaveBeenCalled();
  });

  it('未填标题也能带着已上传图片和优先级展开，不提前提交', async () => {
    const expand = jest.fn();
    const close = jest.fn();
    render(<App><QuickBugModal open workspaceId="ws" agents={[]} modules={[]}
      parentCandidates={[]} onCreated={jest.fn()} onClose={close} onExpand={expand} /></App>);
    const field = EditorView.findFromDOM(await screen.findByRole('textbox', { name: '复现步骤与预期说明' }))!;
    const image = '![截图](/api/workspaces/ws/vision-artifacts/vision-' + 'a'.repeat(32) + ')';
    React.act(() => field.dispatch({ changes: { from: field.state.doc.length, insert: image } }));
    fireEvent.click(screen.getByText('致命 S0'));
    fireEvent.click(screen.getByRole('button', { name: '在新标签页展开完整编辑' }));
    expect(expand).toHaveBeenCalledWith(expect.objectContaining({
      defaults: expect.objectContaining({ workItemKind: 'defect' }),
      prefill: expect.objectContaining({ title: '', description: BUG_REPRO_TEMPLATE + image,
        priority: 'p0', defectSeverity: 'blocker' }),
    }));
    expect(close).toHaveBeenCalledTimes(1);
    expect(createTask).not.toHaveBeenCalled();
  });
});
