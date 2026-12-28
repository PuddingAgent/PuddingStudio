import { request } from '@umijs/max';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { App } from 'antd';
import * as React from 'react';
import { TaskEditorDrawer } from './TaskEditorDrawer';

jest.mock('@umijs/max', () => ({ request: jest.fn() }));
const mockCreateTask = jest.fn();
const mockUpdateTask = jest.fn();
const mockGetTask = jest.fn();

jest.mock('@/services/platform/api', () => ({
  createTask: (...args: unknown[]) => mockCreateTask(...args),
  updateTask: (...args: unknown[]) => mockUpdateTask(...args),
  getTask: (...args: unknown[]) => mockGetTask(...args),
}));

const task = {
  taskId: 'task-1',
  workspaceId: 'default',
  title: '原标题',
  status: 'Backlog',
  boardColumn: 'Backlog',
  allowedTransitions: [] as never[],
  priority: 'p3',
  executionWindow: 'inherit',
  taskType: 'general',
  workItemKind: 'task',
  requiredCapabilityIds: [] as string[],
  allowAgentFallback: true,
  autoDispatchEnabled: false,
  sortOrder: 0,
  version: 2,
  createdAtUtc: '2026-08-16T00:00:00Z',
  updatedAtUtc: '2026-08-16T00:00:00Z',
} as const;

function renderEditor() {
  return render(
    <App>
      <TaskEditorDrawer
        open
        workspaceId="default"
        task={task}
        agents={[]}
        onClose={jest.fn()}
        onSaved={jest.fn()}
      />
    </App>,
  );
}

describe('TaskEditorDrawer（CAS 冲突保留草稿，ST-08A.3）', () => {
  beforeEach(() => {
    (request as jest.Mock).mockReset();
    mockCreateTask.mockReset();
    mockUpdateTask.mockReset();
    mockGetTask.mockReset();
  });

  it('新建时选策略和自动推进，保留偏好并绕开专属负责人直派',async()=>{
    (request as jest.Mock).mockImplementation(async(path:string)=>path.endsWith('templates')
      ?{items:[{templateId:'default',name:'研发模板'}]}:{items:[]});
    mockCreateTask.mockResolvedValueOnce(task);
    render(<App><TaskEditorDrawer open workspaceId="default" task={null} agents={[]}
      onClose={jest.fn()} onSaved={jest.fn()} /></App>);
    fireEvent.change(await screen.findByLabelText('标题'),{target:{value:'新建'}});
    fireEvent.mouseDown(screen.getByLabelText('调度策略模板'));
    fireEvent.click(await screen.findByText('研发模板'));
    fireEvent.click(screen.getByLabelText('自动推进'));
    fireEvent.click(await screen.findByText('按设置创建'));
    await waitFor(()=>expect(mockCreateTask).toHaveBeenCalledWith('default', expect.objectContaining({
      dispatchPolicyTemplateId:'default',autoDispatchEnabled:true,executionWindow:'inherit',priority:'p3'
    })));
    expect((request as jest.Mock).mock.calls.some(([path])=>path.endsWith('/launch'))).toBe(false);
  });

  it('编辑存量卡时回填规则包、策略、偏好与执行窗口并允许暂停',async()=>{
    (request as jest.Mock).mockImplementation(async(path:string)=>path.endsWith('templates')
      ?{items:[{templateId:'default',name:'研发模板'}]}:{items:[{packId:'docs',name:'文档规则',isEnabled:true}]});
    mockUpdateTask.mockResolvedValueOnce(task);
    render(<App><TaskEditorDrawer open workspaceId="default" task={{...task,autoDispatchEnabled:true,
      preferredAgentId:'a',executionWindow:'off_peak_only',dispatchPolicyTemplateId:'default',verificationRulePackIds:['docs']}}
      agents={[]} onClose={jest.fn()} onSaved={jest.fn()} /></App>);
    expect(await screen.findByText('文档规则')).toBeTruthy();
    fireEvent.click(screen.getByLabelText('自动推进'));
    fireEvent.click(screen.getByRole('button',{name:/保\s*存/}));
    await waitFor(()=>expect(mockUpdateTask).toHaveBeenCalledWith('default',task.taskId,expect.objectContaining({
      expectedVersion:2,autoDispatchEnabled:false,preferredAgentId:'a',executionWindow:'off_peak_only'
    })));
    // Resending the same rule packs would reset the verification checklist.
    expect(mockUpdateTask.mock.calls[0][2]).not.toHaveProperty('verificationRulePackIds');
    expect(mockUpdateTask.mock.calls[0][2]).not.toHaveProperty('dispatchPolicyTemplateId');
  });

  it('409 版本冲突时弹出冲突层并保留草稿', async () => {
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

    renderEditor();

    const titleInput = await screen.findByLabelText('标题');
    fireEvent.change(titleInput, { target: { value: '我的草稿标题' } });

    fireEvent.click(screen.getByRole('button', { name: /保\s*存/ }));

    // 冲突弹层出现
    expect(await screen.findByText('版本冲突')).toBeTruthy();
    // 草稿仍保留（未被服务端版本覆盖）
    expect((screen.getByLabelText('标题') as HTMLInputElement).value).toBe(
      '我的草稿标题',
    );
    // 三个处理选项齐全
    expect(screen.getByText('保留我的草稿')).toBeTruthy();
    expect(screen.getByText('加载服务端版本')).toBeTruthy();
    expect(screen.getByText('以服务端版本为基底重试')).toBeTruthy();
  });

  it.each(['sent', 'pending', 'dead'])('新建默认直启，保留负责人和单据，派发状态 %s', async dispatchStatus => {
    const saved = jest.fn();
    const ownerChat = { agentId: 'crew.first', assignmentId: 'a', sessionId: 'private' };
    const receipt = { task, ...ownerChat, dispatchStatus };
    if (dispatchStatus === 'dead')
      (request as jest.Mock).mockRejectedValue({ response: { status: 409, data: receipt } });
    else (request as jest.Mock).mockResolvedValue(receipt);
    render(<App><TaskEditorDrawer open workspaceId="default" task={null}
      defaults={{ workItemKind: 'defect', moduleId: 'm', milestoneId: 'ms' }}
      agents={[]} onClose={jest.fn()} onSaved={saved} /></App>);
    fireEvent.change(await screen.findByLabelText('标题'), { target: { value: ' 复现崩溃 ' } });
    const send = screen.getByRole('button', { name: '创建并交由智能体处理' });
    fireEvent.click(send);
    fireEvent.click(send);
    await waitFor(() => expect(saved).toHaveBeenCalledWith({ ...task, ownerChat }));
    expect(request).toHaveBeenCalledTimes(1);
    expect(request).toHaveBeenCalledWith('/api/workspaces/default/tasks/launch', expect.objectContaining({
      method: 'POST', data: expect.objectContaining({ title: '复现崩溃', workItemKind: 'defect',
        moduleId: 'm', milestoneId: 'ms' }),
    }));
    expect((request as jest.Mock).mock.calls[0][1].data).not.toHaveProperty('preferredAgentId');
    expect(mockCreateTask).not.toHaveBeenCalled();
  });

  it('新建模式下无冲突弹层时正常提交', async () => {
    mockCreateTask.mockResolvedValueOnce({ ...task, title: '新建标题' });

    render(
      <App>
        <TaskEditorDrawer
          open
          workspaceId="default"
          task={null}
          defaults={{ workItemKind: 'issue', moduleId: 'm', milestoneId: 'release' }}
          agents={[]}
          onClose={jest.fn()}
          onSaved={jest.fn()}
        />
      </App>,
    );

    const titleInput = await screen.findByLabelText('标题');
    fireEvent.change(titleInput, { target: { value: '新建标题' } });
    fireEvent.click(screen.getByText('仅创建待办', { selector: '.ant-segmented-item-label' }));
    fireEvent.click(screen.getByText(/高级设置/));
    fireEvent.change(screen.getByLabelText('仓库标识'), { target: { value: 'project' } });
    fireEvent.change(screen.getByLabelText('计划修改的文件或目录'), { target: { value: ' src/ui \n\nApp.slnx' } });
    fireEvent.change(screen.getByLabelText('计划工作树'), { target: { value: 'D:/wt' } });
    fireEvent.change(screen.getByLabelText('计划分支'), { target: { value: 'dev' } });
    fireEvent.click(screen.getByRole('button', { name: '仅创建待办' }));

    expect(await screen.findByText('已创建')).toBeTruthy();
    expect(mockCreateTask).toHaveBeenCalledWith('default', expect.objectContaining({
      workItemKind: 'issue', moduleId: 'm', milestoneId: 'release',
      repositoryId: 'project', writeScopes: ['src/ui', 'App.slnx'], worktree: 'D:/wt', branch: 'dev',
    }));
  });
});
