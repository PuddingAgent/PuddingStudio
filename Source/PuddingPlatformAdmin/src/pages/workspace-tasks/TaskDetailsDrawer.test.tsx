import { EditorView } from '@codemirror/view';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { request } from '@umijs/max';
import { App } from 'antd';
import * as React from 'react';
import { TaskDetailsDrawer } from './TaskDetailsDrawer';

const mockConclusion = jest.fn();
const mockClose = jest.fn();
const mockUpdateTask = jest.fn();
const mockDeleteTask = jest.fn();
const mockChanged = jest.fn();
let mockAdmin = false;
const mockListNodes = jest.fn();
const mockSetNode = jest.fn();
jest.mock('@/services/platform/distributedNodesApi', () => ({
  ...jest.requireActual('@/services/platform/distributedNodesApi'),
  listDistributedNodes: (...args: unknown[]) => mockListNodes(...args),
  setTaskNodeOverride: (...args: unknown[]) => mockSetNode(...args),
}));
const discussion = '/api/workspaces/default/tasks/task-1/discussion';
jest.mock('@/services/platform/taskResourcesApi', () => ({ getTaskConflicts: jest.fn().mockResolvedValue([]) }));
// Isolate the discussion response queue from the room snapshot and checklist requests.
jest.mock('@/components/tasks/TaskStageRoom', () => ({ TaskStageRoom: () => null }));
jest.mock('@/services/platform/taskOrganizationApi', () => ({
  taskOrganization: () => ({ checklist: () => ({ list: async () => [] }) }),
}));
jest.mock('@umijs/max', () => ({
  request: jest.fn(), useModel: () => ({ initialState: { currentUser: { userid: 'test', access: mockAdmin ? 'admin' : 'user' } } }),
}));
const mockRequest = jest.fn();
let deliveryOverrides: Record<string, unknown>;
jest.mock('@/services/platform/pipelineApi', () => ({ listPipelineRuns: async () => [] }));
jest.mock('@/components/tasks/TaskDeliverableManifestPanel', () => ({ TaskDeliverableManifestPanel: () => null }));
jest.mock('./Subtasks', () => ({ StudioSubtasks: () => null }));
const mockEdit = jest.fn();

beforeEach(() => {
  mockAdmin = false;
  mockChanged.mockReset();
  mockSetNode.mockReset().mockResolvedValue(undefined);
  mockListNodes.mockReset().mockResolvedValue({
    enabled: true, local: 'local', nodes: [
      { nodeId: 'n1', name: '编译机', state: 'Online', selectable: true, capabilities: {} },
      { nodeId: 'n2', name: '测试机', state: 'Offline', selectable: false, capabilities: {} },
    ],
  });
  mockEdit.mockReset();
  deliveryOverrides = {};
  mockRequest.mockReset().mockResolvedValue({ items: [], assignments: [] });
  (request as jest.Mock).mockImplementation(async (url: string, options: unknown) => {
    if (url === discussion) return mockRequest(url, options);
    if (url.endsWith('/deliverables')) return {
      taskId: 'task-1', taskVersion: 1, isComplete: true, checks: [], requests: [], posts: [],
      canAccept: true, verificationId: 'receipt-1', participants: 0, gap: '缺少真机实测记录。',
      ...deliveryOverrides,
    };
    return { items: [] };
  });
});

function expectPost(content: string) {
  const posts = mockRequest.mock.calls.filter(([, options]) => options.method === 'POST');
  expect(posts).toHaveLength(1);
  const [path, { data }] = posts[0];
  expect(path).toBe(discussion);
  expect(data).toBeInstanceOf(FormData);
  expect(data.get('content')).toBe(content);
  expect(data.has('mention')).toBe(false);
}

jest.mock('@/services/platform/api', () => ({
  getTask: async () => mockTask({ status: 'Ready' }),
  getConvertedFromTask: async () => ({}),
  taskConclusionAction: (...args: unknown[]) => mockConclusion(...args),
  closeTask: (...args: unknown[]) => mockClose(...args),
  updateTask: (...args: unknown[]) => mockUpdateTask(...args),
  deleteTask: (...args: unknown[]) => mockDeleteTask(...args),
}));

// antd Select 下拉在 jsdom 下依赖 rAF 推进过渡动画，mock 为 setTimeout 确保及时渲染。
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

function mockTask(overrides: any = {}) {
  return {
    taskId: 'task-1',
    workspaceId: 'default',
    title: '示例任务',
    taskType: 'general',
    autoDispatchEnabled: false,
    status: 'Backlog',
    boardColumn: 'Backlog',
    allowedTransitions: [],
    priority: 'p3',
    executionWindow: 'inherit',
    sortOrder: 0,
    version: 1,
    createdAtUtc: '2026-08-16T00:00:00Z',
    updatedAtUtc: '2026-08-16T00:00:00Z',
    ...overrides,
  };
}

function renderDrawer(task: any, tab?: '讨论' | '属性与流转') {
  const view = render(
    <App>
      <TaskDetailsDrawer
        open
        workspaceId="default"
        agents={[{
          agentId: 'assistant', name: 'assistant', displayName: '测试助手',
          isEnabled: true, isFrozen: false, createdAt: '', updatedAt: '',
        }]}
        task={task}
        onClose={jest.fn()}
        onEdit={mockEdit}
        onDeleted={jest.fn()}
        onChanged={mockChanged}
      />
    </App>,
  );
  if (tab === '讨论') fireEvent.click(screen.getByRole('button', { name: tab }));
  if (tab === '属性与流转') fireEvent.click(screen.getByText('任务属性与状态'));
  return view;
}

test('任务详情显示指定的节点名称，普通成员没有修改入口', async () => {
  renderDrawer(mockTask({ nodeOverride: 'n1' }));
  expect(await screen.findByText('工作节点 · 任务指定 · 编译机')).toBeTruthy();
  expect(screen.queryByRole('button', { name: /工作节点/ })).toBeNull();
});

test('管理员可为单张任务指定在线节点，写入成功后同步任务', async () => {
  mockAdmin = true;
  renderDrawer(mockTask());
  fireEvent.click(await screen.findByRole('button', { name: '工作节点 · 跟随智能体' }));
  fireEvent.mouseDown(await screen.findByRole('combobox', { name: '目标工作节点' }));
  const offline = await screen.findByText('测试机 · 离线', { selector: '.ant-select-item-option-content' });
  expect(offline.closest('.ant-select-item-option')?.className).toContain('ant-select-item-option-disabled');
  fireEvent.click(screen.getByText('编译机', { selector: '.ant-select-item-option-content' }));
  fireEvent.click(screen.getByRole('button', { name: '保存设置' }));
  await waitFor(() => expect(mockChanged).toHaveBeenCalledWith(expect.objectContaining({ nodeOverride: 'n1' })));
  expect(mockSetNode).toHaveBeenCalledWith('default', 'task-1', 'n1');
});

test('清除指定节点用 null，冲突时保留当前配置并可重试', async () => {
  mockAdmin = true;
  mockSetNode.mockRejectedValueOnce({ response: { status: 409, data: { message: '请等待任务中的操作结束。' } } });
  renderDrawer(mockTask({ nodeOverride: 'n2' }));
  fireEvent.click(await screen.findByRole('button', { name: '工作节点 · 任务指定 · 测试机' }));
  const clear = await screen.findByRole('button', { name: '清除指定节点' });
  await waitFor(() => expect((clear as HTMLButtonElement).disabled).toBe(false));
  fireEvent.click(clear);
  expect(await screen.findByText('请等待任务中的操作结束。')).toBeTruthy();
  expect(mockChanged).not.toHaveBeenCalled();
  fireEvent.click(clear);
  await waitFor(() => expect(mockChanged).toHaveBeenCalledWith(expect.objectContaining({ nodeOverride: null })));
  expect(mockSetNode).toHaveBeenCalledWith('default', 'task-1', null);
});

/** 打开目标状态 Select 并选择指定中文标签（options 来自 allowedTransitions）。 */
async function chooseTransition(label: string) {
  const combobox = screen.getByRole('combobox', { name: '目标状态' });
  const selector = combobox.closest('.ant-select-selector') as HTMLElement;
  fireEvent.mouseDown(selector);

  let option: Element | undefined;
  await waitFor(
    () => {
      option = Array.from(
        document.querySelectorAll('.ant-select-item-option'),
      ).find((el) => el.textContent === label);
      expect(option).toBeTruthy();
    },
    { timeout: 10000 },
  );

  fireEvent.click(option as Element);
}

/** 点击指定 testid 的按钮。 */
function clickByTestId(testId: string) {
  fireEvent.click(screen.getByTestId(testId));
}

describe('任务详情头部', () => {
  const ready = { boardBucket: 'Ready', isComplete: true, activeExecutions: [] };

  it('受阻子任务的主状态与属性一致，不把看板分组名当作状态', async () => {
    renderDrawer(mockTask({
      status: 'Blocked', parentTaskId: 'parent',
      executionView: { ...ready, boardBucket: 'Attention' },
    }), '属性与流转');
    await screen.findByText('当前状态：已阻塞');
    expect(screen.getByRole('banner').querySelector('.ps-room-state')?.textContent).toBe('已阻塞');
  });

  it('受阻任务已停止执行时保留具体暂停提示', async () => {
    renderDrawer(mockTask({
      status: 'Blocked', blockerKind: 'execution_stopped',
      executionView: { ...ready, boardBucket: 'Attention' },
    }));
    await screen.findByText('0 人');
    expect(screen.getByRole('banner').querySelector('.ps-room-state')?.textContent).toBe('已暂停');
  });

  it.each([
    ['创建并指派', { preferredAgentId: 'assistant' }, '测试助手 · 等待手动启动'],
    ['就绪待办已选执行者', { status: 'Ready', preferredAgentId: 'assistant' }, '测试助手 · 等待手动启动'],
    ['保存待办', {}, '未指派'],
    ['自动调度', { preferredAgentId: 'assistant', autoDispatchEnabled: true }, '未指派'],
    ['已派发', { preferredAgentId: 'assistant', executionView: { ...ready, assignedPendingAgent: '乙' } }, '已派给 乙 · 待接手'],
    ['正在执行', { preferredAgentId: 'assistant', executionView: { ...ready, activeExecutions: [{ agentId: '乙' }] } }, '实际执行 · 乙'],
    ['执行信息不完整', { preferredAgentId: 'assistant', executionView: { ...ready, isComplete: false } }, '执行者待确认'],
  ] as const)('%s 时显示对应执行者', async (_, overrides, expected) => {
    renderDrawer(mockTask({ autoDispatchEnabled: false, executionView: ready, ...overrides }));
    await screen.findByText('0 人');
    expect(screen.getByRole('banner').querySelector('.ps-room-owner')?.textContent).toBe(expected);
  });
});

describe('TaskDetailsDrawer 状态流转区（TB-12 F-3）', () => {
  beforeEach(() => {
    mockConclusion.mockReset();
    mockClose.mockReset();
    mockUpdateTask.mockReset();
    mockDeleteTask.mockReset();
  });

  it('场景 4：旧服务的状态列表也不能直写完成，验收显示缺口', async () => {
    const message = '还差 2 项未达标，缺少当前版本报告和真机实测记录。';
    mockConclusion.mockRejectedValueOnce({ response: { status: 409, data: { code: 'completion_requires_gate', message } } });
    renderDrawer(mockTask({ status: 'Ready', allowedTransitions: ['Completed'] }));
    expect(screen.queryByRole('combobox', { name: '目标状态' })).toBeNull();
    fireEvent.click(await screen.findByRole('button', { name: '验收完成' }));
    fireEvent.click(await screen.findByText('确认验收'));
    await screen.findByText(message);
    fireEvent.click(screen.getByRole('button', { name: '查看缺口' }));
    expect((await screen.findByRole('region', { name: '验收缺口' })).textContent).toContain('真机实测');
    expect(mockConclusion).toHaveBeenCalledWith('default', 'task-1', 'accept', 1, 'receipt-1');
    expect(mockUpdateTask).not.toHaveBeenCalled();
  });

  it('场景 4：运行中拒绝关闭，可单独停止且不会继续关闭任务', async () => {
    const message = '仍有执行在运行，请先停止执行后再关闭。';
    mockClose.mockRejectedValueOnce({ response: { status: 409, data: { code: 'task.state_conflict', message } } });
    mockConclusion.mockResolvedValueOnce(mockTask({ status: 'Blocked', version: 2 }));
    renderDrawer(mockTask({ status: 'InProgress', activeAssignmentId: 'active' }));
    fireEvent.click(await screen.findByRole('button', { name: '更多任务操作' }));
    fireEvent.click(await screen.findByText('关闭任务'));
    fireEvent.change(screen.getByLabelText('关闭原因'), { target: { value: '放弃' } });
    fireEvent.click(await screen.findByText('确认关闭'));
    await screen.findByText(message);
    fireEvent.click(screen.getByRole('button', { name: '停止执行' }));
    fireEvent.click(await screen.findByText('确认停止'));
    await waitFor(() => expect(mockConclusion).toHaveBeenCalledWith('default', 'task-1', 'stop-execution', 1));
    expect(mockClose).toHaveBeenCalledTimes(1);
    expect(mockUpdateTask).not.toHaveBeenCalled();
  });

  it.each([
    ['空白待办', { participants: 0 }],
    ['讨论人数尚未核实', { participants: 1, isComplete: false }],
    ['已有验收凭据', { participants: 1, verificationId: 'receipt-2' }],
    ['已有交付留言', { participants: 1, posts: [{ deliverable: true }] }],
  ] as const)('%s 不提供结束讨论，也不提供停止执行', async (_, snapshot) => {
    deliveryOverrides = { canAccept: false, verificationId: undefined, ...snapshot };
    renderDrawer(mockTask());
    await screen.findByText(`${snapshot.participants} 人`);
    fireEvent.click(screen.getByRole('button', { name: '更多任务操作' }));
    await screen.findByRole('menuitem', { name: '关闭任务' });
    expect(screen.queryByRole('menuitem', { name: '结束讨论' })).toBeNull();
    expect(screen.queryByRole('menuitem', { name: '停止执行' })).toBeNull();
  });

  it('有发言记录的纯讨论通过独立动作结束', async () => {
    deliveryOverrides = { canAccept: false, verificationId: undefined, participants: 1 };
    mockConclusion.mockResolvedValueOnce(mockTask({ status: 'Closed' }));
    renderDrawer(mockTask());
    expect(screen.queryByRole('button', { name: '验收完成' })).toBeNull();
    await screen.findByText('1 人');
    expect(request).toHaveBeenCalledWith('/api/workspaces/default/tasks/task-1/deliverables',
      expect.objectContaining({ params: { includePosts: true } }));
    fireEvent.click(screen.getByRole('button', { name: '更多任务操作' }));
    fireEvent.click(await screen.findByRole('menuitem', { name: '结束讨论' }));
    fireEvent.click(await screen.findByText('确认结束讨论'));
    await waitFor(() => expect(mockConclusion).toHaveBeenCalledWith('default', 'task-1', 'resolve-discussion', 1));
    expect(mockClose).not.toHaveBeenCalled();
    expect(mockUpdateTask).not.toHaveBeenCalled();
  });

  it('渲染 allowedTransitions 选项，点击「流转」触发 updateTask', async () => {
    mockUpdateTask.mockResolvedValue({ ...mockTask(), status: 'Ready' });

    renderDrawer(mockTask({ allowedTransitions: ['Ready', 'Deferred'] }), '属性与流转');

    // 当前状态（中文标签 + wire）
    expect(await screen.findByText(/当前状态：待办/)).toBeTruthy();

    // 打开目标状态下拉，选项来自 allowedTransitions
    const combobox = screen.getByRole('combobox', { name: '目标状态' });
    fireEvent.mouseDown(combobox.closest('.ant-select-selector') as HTMLElement);
    await waitFor(
      () => {
        const labels = Array.from(
          document.querySelectorAll('.ant-select-item-option'),
        ).map((el) => el.textContent);
        expect(labels).toEqual(expect.arrayContaining(['待办', '已推迟']));
      },
      { timeout: 10000 },
    );

    await chooseTransition('待办');
    clickByTestId('transition-submit');

    await waitFor(() => {
      expect(mockUpdateTask).toHaveBeenCalledWith('default', 'task-1', {
        expectedVersion: 1,
        status: 'Ready',
      });
    });
    // 未填备注时不发留言
    expect(mockRequest).not.toHaveBeenCalledWith(expect.anything(), expect.objectContaining({ method: 'POST' }));
  });

  it('填流转备注时，成功后追加「状态 from→to：备注」评论', async () => {
    mockUpdateTask.mockResolvedValue({ ...mockTask(), status: 'Ready' });
    mockRequest.mockResolvedValueOnce({
      commentId: 'note', sequence: 1, content: '状态 Backlog→Ready：补充说明',
    });

    renderDrawer(mockTask({ allowedTransitions: ['Ready'] }), '属性与流转');

    await chooseTransition('待办');

    const note = screen.getByPlaceholderText('流转备注（可选）');
    fireEvent.change(note, { target: { value: '补充说明' } });

    clickByTestId('transition-submit');

    await waitFor(() => {
      expectPost('状态 Backlog→Ready：补充说明');
    });
  });

  it('allowedTransitions 为空时 fail-closed：显示无可迁移状态且无目标可选', async () => {
    renderDrawer(mockTask({ allowedTransitions: [] }), '属性与流转');

    expect(await screen.findByText(/当前无法手动切换状态/)).toBeTruthy();
    expect(screen.queryByRole('combobox', { name: '目标状态' })).toBeNull();
  });

  it('版本冲突时不覆盖并提示刷新', async () => {
    mockUpdateTask.mockRejectedValueOnce({
      response: {
        status: 409,
        data: {
          code: 'task.version_conflict',
          message: '任务已被更新',
          traceId: 'trace-1',
          actualVersion: 3,
        },
      },
    });

    renderDrawer(mockTask({ allowedTransitions: ['Ready'] }), '属性与流转');

    await chooseTransition('待办');
    clickByTestId('transition-submit');

    expect(
      await screen.findByText('任务已被他人更新，请刷新后重试'),
    ).toBeTruthy();
    expect(mockRequest).not.toHaveBeenCalledWith(expect.anything(), expect.objectContaining({ method: 'POST' }));
  });
});

describe('TaskDetailsDrawer 评论/备注区（TB-12 F-4）', () => {
  beforeEach(() => {
    mockConclusion.mockReset();
    mockClose.mockReset();
    mockUpdateTask.mockReset();
    mockDeleteTask.mockReset();
  });

  it('通过 discussion 读取与发表留言，按 sequence 追加', async () => {
    mockRequest.mockResolvedValueOnce({ items: [
      {
        commentId: 'c1', sequence: 1,
        taskId: 'task-1',
        workspaceId: 'default',
        authorKind: 'user',
        authorId: 'alice',
        content: '第一条备注',
        createdAtUtc: '2026-08-16T00:00:00Z',
      },
    ] }).mockResolvedValueOnce({
      commentId: 'c2', sequence: 2,
      taskId: 'task-1',
      workspaceId: 'default',
      authorKind: 'user',
      content: '第二条备注',
      createdAtUtc: '2026-08-16T01:00:00Z',
    });

    renderDrawer(mockTask(), '讨论');

    expect(await screen.findByText('第一条备注')).toBeTruthy();
    expect(screen.getByRole('button', { name: '查看 alice 的资料' })).toBeTruthy();

    expect(mockRequest).toHaveBeenCalledWith(discussion, { params: { before: undefined } });
    const input = screen.getByLabelText('讨论正文');
    React.act(() => EditorView.findFromDOM(input)!.dispatch({ changes: { from: 0, insert: '第二条备注' } }));
    fireEvent.click(screen.getByRole('button', { name: /发\s*表/ }));

    await waitFor(() => {
      expectPost('第二条备注');
    });
    expect(await screen.findByText('第二条备注')).toBeTruthy();
  });

  it('发表第一条留言后立即刷新讨论人数和结束讨论入口', async () => {
    deliveryOverrides = { canAccept: false, verificationId: undefined, participants: 0 };
    renderDrawer(mockTask(), '讨论');
    expect(await screen.findByText('写第一条留言')).toBeTruthy();
    await screen.findByText('0 人');
    mockRequest.mockImplementationOnce(async () => {
      deliveryOverrides.participants = 1;
      return { commentId: 'first', authorKind: 'user', content: '讨论范围', sequence: 1 };
    });
    const input = EditorView.findFromDOM(screen.getByLabelText('讨论正文'))!;
    React.act(() => input.dispatch({ changes: { from: 0, insert: '讨论范围' } }));
    fireEvent.click(screen.getByRole('button', { name: /发\s*表/ }));
    await screen.findByText('1 人');
    fireEvent.click(screen.getByRole('button', { name: '更多任务操作' }));
    expect(await screen.findByRole('menuitem', { name: '结束讨论' })).toBeTruthy();
  });

  it('讨论续页使用 before，重叠留言去重并保留纯附件', async () => {
    const recent = { sequence: 53, commentId: 'new', content: '最近留言' };
    mockRequest.mockResolvedValueOnce({ items: [recent], before: 53 }).mockResolvedValueOnce({
      items: [{ commentId: 'old', sequence: 52, fileName: '记录.txt', fileSize: 17 }, recent],
    });
    renderDrawer(mockTask(), '讨论');
    fireEvent.click(await screen.findByText('加载更早的讨论'));
    expect(await screen.findByText(/记录.txt/)).toBeTruthy();
    expect(mockRequest).toHaveBeenLastCalledWith(discussion, { params: { before: 53 } });
    expect(screen.getAllByText('最近留言')).toHaveLength(1);
    expect(screen.queryByText('加载更早的讨论')).toBeNull();
  });

  it('读取失败时显示重试，成功后才显示空态', async () => {
    mockRequest.mockRejectedValueOnce(new Error('offline'));
    renderDrawer(mockTask(), '讨论');
    expect(await screen.findByText('暂时无法读取讨论。')).toBeTruthy();
    expect(screen.queryByText('写第一条留言')).toBeNull();
    fireEvent.click(screen.getByText(/重\s*试/));
    expect(await screen.findByText('写第一条留言')).toBeTruthy();
  });

  it('任务描述按 Markdown 渲染并支持切换原文', async () => {

    renderDrawer(
      mockTask({
        description: '## 事实核查\n\n- **已确认** `ApprovalController`',
      }),
    );

    expect(await screen.findByRole('heading', { name: '事实核查' })).toBeTruthy();
    expect(screen.getByText('ApprovalController')).toBeTruthy();

    fireEvent.click(screen.getByText('原文'));
    expect(
      await screen.findByText(/## 事实核查/),
    ).toBeTruthy();
  });

  it('头部展示人类可读编号 displayKey 及缺陷 BUG 与严重度徽标', async () => {
    renderDrawer(
      mockTask({
        displayKey: '#256_01',
        workItemKind: 'defect',
        defectSeverity: 'blocker',
        title: '保存偶现失败',
      }),
    );
    expect(await screen.findByText('#256_01')).toBeTruthy();
    expect(screen.getByRole('button', { name: '概述', pressed: true })).toBeTruthy();
    for (const name of ['执行进展', '交付与验收', '讨论', '活动记录']) {
      expect(screen.getByRole('button', { name })).toBeTruthy();
    }
    expect(screen.queryByText('task-1')).toBeNull();
    fireEvent.click(screen.getByText(/展开技术信息/));
    expect(screen.getByText('task-1')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: '编辑任务' }));
    expect(mockEdit).toHaveBeenCalledWith(expect.objectContaining({ displayKey: '#256_01' }));
    expect(screen.getByText('BUG')).toBeTruthy();
    expect(screen.getByText('致命 S0')).toBeTruthy();
  });
});
