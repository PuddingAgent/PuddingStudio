import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { request } from '@umijs/max';
import { App } from 'antd';
import * as React from 'react';
import { TaskDetailsDrawer } from './TaskDetailsDrawer';

const mockConclusion = jest.fn();
const mockClose = jest.fn();
const mockUpdateTask = jest.fn();
const mockDeleteTask = jest.fn();
const discussion = '/api/workspaces/default/tasks/task-1/discussion';
jest.mock('@/services/platform/taskResourcesApi', () => ({ getTaskConflicts: jest.fn().mockResolvedValue([]) }));
// Isolate the discussion response queue from the room snapshot and checklist requests.
jest.mock('@/components/tasks/TaskStageRoom', () => ({ TaskStageRoom: () => null }));
jest.mock('@/services/platform/taskOrganizationApi', () => ({
  taskOrganization: () => ({ checklist: () => ({ list: async () => [] }) }),
}));
jest.mock('@umijs/max', () => ({
  request: jest.fn(), useModel: () => ({ initialState: { currentUser: { userid: 'test' } } }),
}));
const mockRequest = request as jest.Mock;

beforeEach(() => {
  mockRequest.mockReset().mockResolvedValue({ items: [], assignments: [] });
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

function makeTask(overrides: any = {}) {
  return {
    taskId: 'task-1',
    workspaceId: 'default',
    title: '示例任务',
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
        task={task}
        events={[]}
        onClose={jest.fn()}
        onEdit={jest.fn()}
        onCommand={jest.fn()}
        onDeleted={jest.fn()}
        onChanged={jest.fn()}
      />
    </App>,
  );
  if (tab) fireEvent.click(screen.getByRole('tab', { name: new RegExp('^' + tab) }));
  return view;
}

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
    renderDrawer(makeTask({ status: 'Ready', allowedTransitions: ['Completed'] }));
    expect(screen.queryByRole('combobox', { name: '目标状态' })).toBeNull();
    fireEvent.click(await screen.findByRole('button', { name: '验收完成' }));
    fireEvent.click(await screen.findByText('确认验收'));
    await screen.findByText(message);
    fireEvent.click(screen.getByRole('button', { name: '查看缺口' }));
    expect(screen.getByRole('region', { name: '验收缺口' }).textContent).toContain('真机实测');
    expect(mockConclusion).toHaveBeenCalledWith('default', 'task-1', 'accept', 1);
    expect(mockUpdateTask).not.toHaveBeenCalled();
  });

  it('场景 4：运行中拒绝关闭，可单独停止且不会继续关闭任务', async () => {
    const message = '仍有执行在运行，请先停止执行后再关闭。';
    mockClose.mockRejectedValueOnce({ response: { status: 409, data: { code: 'task.state_conflict', message } } });
    mockConclusion.mockResolvedValueOnce(makeTask({ status: 'Blocked', version: 2 }));
    renderDrawer(makeTask({ status: 'InProgress', activeAssignmentId: 'active' }));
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

  it('纯讨论通过独立动作结束', async () => {
    mockConclusion.mockResolvedValueOnce(makeTask({ status: 'Closed' }));
    renderDrawer(makeTask());
    expect(screen.queryByRole('button', { name: '验收完成' })).toBeNull();
    fireEvent.click(await screen.findByRole('button', { name: '结束讨论' }));
    fireEvent.click(await screen.findByText('确认结束讨论'));
    await waitFor(() => expect(mockConclusion).toHaveBeenCalledWith('default', 'task-1', 'resolve-discussion', 1));
    expect(mockClose).not.toHaveBeenCalled();
    expect(mockUpdateTask).not.toHaveBeenCalled();
  });

  it('渲染 allowedTransitions 选项，点击「流转」触发 updateTask', async () => {
    mockUpdateTask.mockResolvedValue({ ...makeTask(), status: 'Ready' });

    renderDrawer(makeTask({ allowedTransitions: ['Ready', 'Deferred'] }), '属性与流转');

    // 当前状态（中文标签 + wire）
    expect(await screen.findByText(/当前状态：待规划/)).toBeTruthy();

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
    mockUpdateTask.mockResolvedValue({ ...makeTask(), status: 'Ready' });
    mockRequest.mockResolvedValueOnce({ items: [] }).mockResolvedValueOnce({
      commentId: 'note', sequence: 1, content: '状态 Backlog→Ready：补充说明',
    });

    renderDrawer(makeTask({ allowedTransitions: ['Ready'] }), '属性与流转');

    await chooseTransition('待办');

    const note = screen.getByPlaceholderText('流转备注（可选）');
    fireEvent.change(note, { target: { value: '补充说明' } });

    clickByTestId('transition-submit');

    await waitFor(() => {
      expectPost('状态 Backlog→Ready：补充说明');
    });
  });

  it('allowedTransitions 为空时 fail-closed：显示无可迁移状态且无目标可选', async () => {
    renderDrawer(makeTask({ allowedTransitions: [] }), '属性与流转');

    expect(await screen.findByText('无可迁移状态')).toBeTruthy();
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

    renderDrawer(makeTask({ allowedTransitions: ['Ready'] }), '属性与流转');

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

    renderDrawer(makeTask(), '讨论');

    expect(await screen.findByText('第一条备注')).toBeTruthy();
    expect(screen.getByRole('button', { name: '查看 alice 的资料' })).toBeTruthy();

    expect(mockRequest).toHaveBeenCalledWith(discussion, { params: { before: undefined } });
    const input = screen.getByPlaceholderText('写留言…');
    fireEvent.change(input, { target: { value: '第二条备注' } });
    clickByTestId('comment-submit');

    await waitFor(() => {
      expectPost('第二条备注');
    });
    expect(await screen.findByText('第二条备注')).toBeTruthy();
  });

  it('讨论为空时提供第一条留言入口', async () => {

    renderDrawer(makeTask(), '讨论');

    expect(await screen.findByText('写第一条留言')).toBeTruthy();
  });

  it('讨论续页使用 before，重叠留言去重并保留纯附件', async () => {
    const recent = { sequence: 53, commentId: 'new', content: '最近留言' };
    mockRequest.mockResolvedValueOnce({ items: [recent], before: 53 }).mockResolvedValueOnce({
      items: [{ commentId: 'old', sequence: 52, fileName: '记录.txt', fileSize: 17 }, recent],
    });
    renderDrawer(makeTask(), '讨论');
    fireEvent.click(await screen.findByText('加载更早的讨论'));
    expect(await screen.findByText(/记录.txt/)).toBeTruthy();
    expect(mockRequest).toHaveBeenLastCalledWith(discussion, { params: { before: 53 } });
    expect(screen.getAllByText('最近留言')).toHaveLength(1);
    expect(screen.queryByText('加载更早的讨论')).toBeNull();
  });

  it('读取失败时显示重试，成功后才显示空态', async () => {
    mockRequest.mockRejectedValueOnce(new Error('offline'));
    renderDrawer(makeTask(), '讨论');
    expect(await screen.findByText('暂时无法读取讨论。')).toBeTruthy();
    expect(screen.queryByText('写第一条留言')).toBeNull();
    fireEvent.click(screen.getByText(/重\s*试/));
    expect(await screen.findByText('写第一条留言')).toBeTruthy();
  });

  it('任务描述按 Markdown 渲染并支持切换原文', async () => {

    renderDrawer(
      makeTask({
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
      makeTask({
        displayKey: '#256_01',
        workItemKind: 'defect',
        defectSeverity: 'blocker',
        title: '保存偶现失败',
      }),
    );
    expect(await screen.findByText('#256_01')).toBeTruthy();
    expect(screen.getByText('BUG')).toBeTruthy();
    expect(screen.getByText('致命 S0')).toBeTruthy();
  });
});
