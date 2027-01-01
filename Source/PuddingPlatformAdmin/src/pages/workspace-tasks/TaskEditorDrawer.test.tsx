import { request } from '@umijs/max';
import { EditorView } from '@codemirror/view';
import { renderTaskView as render } from '../../../tests/renderTaskView';
import { act, fireEvent, screen, waitFor } from '@testing-library/react';
import { App } from 'antd';
import * as React from 'react';
import { TaskEditorDrawer, taskEditorDraftKey } from './TaskEditorDrawer';

jest.mock('@umijs/max', () => ({ request: jest.fn() }));
const mockCreateTask = jest.fn();
const mockUpdateTask = jest.fn();
const mockGetTask = jest.fn();

jest.mock('@/services/platform/api', () => ({
  createTask: (...args: unknown[]) => mockCreateTask(...args),
  updateTask: (...args: unknown[]) => mockUpdateTask(...args),
  getTask: (...args: unknown[]) => mockGetTask(...args),
}));

async function editor(label: string) {
  fireEvent.click(screen.getByRole('button', { name: label === '描述' ? /任务描述/ : /验收标准/ }));
  const element = await screen.findByRole('textbox', { name: label });
  return EditorView.findFromDOM(element)!;
}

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

function renderEditor(currentTask: typeof task | null = task) {
  return render(
    <App>
      <TaskEditorDrawer
        open
        workspaceId="default"
        task={currentTask}
        agents={[]}
        onClose={jest.fn()}
        onSaved={jest.fn()}
      />
    </App>,
  );
}

const expandAdvanced = () => fireEvent.click(screen.getByText('研发与调度高级设置'));
const expandClassification = () => fireEvent.click(screen.getByText('分类与排期'));
const runNow = () => {
  fireEvent.click(screen.getByText('立即执行'));
  return screen.getByRole('button', { name: '创建并立即执行' });
};

describe('TaskEditorDrawer（CAS 冲突保留草稿，ST-08A.3）', () => {
  beforeEach(() => {
    sessionStorage.clear();
    (request as jest.Mock).mockReset();
    mockCreateTask.mockReset();
    mockUpdateTask.mockReset();
    mockGetTask.mockReset();
  });

  it('编辑任务的描述和验收标准分别插图后保留两个工作区链接', async () => {
    mockUpdateTask.mockResolvedValueOnce(task);
    renderEditor();
    for (const [name, key] of [['描述', 'a'], ['验收标准', 'b']] as const) {
      const field = await editor(name);
      (request as jest.Mock).mockResolvedValueOnce({ artifactId: 'vision-' + key.repeat(32) });
      const files = [new File(['png'], 'shot.png', { type: 'image/png' })];
      fireEvent.paste(field.contentDOM, { clipboardData: { files } });
      await waitFor(() => expect(field.state.doc.toString()).toContain('vision-' + key.repeat(32)));
    }
    expect(screen.getByRole('region', { name: '验收标准预览' })).toBeTruthy();
    const description = await editor('描述');
    expect(screen.getByRole('region', { name: '描述预览' })).toBeTruthy();
    const preview = (await screen.findAllByText('图片加载失败，点击重试'))[0];
    act(() => description.dispatch({ changes: { from: description.state.doc.length, insert: '后续说明' } }));
    expect(screen.getAllByText('图片加载失败，点击重试')[0]).toBe(preview);
    fireEvent.click(screen.getByRole('button', { name: '保存修改' }));
    await waitFor(() => expect(mockUpdateTask).toHaveBeenCalledWith('default', task.taskId, expect.objectContaining({
      description: expect.stringContaining('/api/workspaces/default/vision-artifacts/vision-' + 'a'.repeat(32)),
      acceptanceCriteria: expect.stringContaining('/api/workspaces/default/vision-artifacts/vision-' + 'b'.repeat(32)),
    })));
  });

  it('新建抽屉展开后标题自动聚焦，直接输入即写入标题', async () => {
    renderEditor(null);
    const title = await screen.findByLabelText('标题');
    await waitFor(() => expect(document.activeElement).toBe(title));
    fireEvent.input(title, { target: { value: 'abc' } });
    expect(await screen.findByDisplayValue('abc')).toBe(title);
  });

  it('编辑抽屉展开后标题不抢焦点', async () => {
    renderEditor();
    const title = await screen.findByDisplayValue(task.title);
    expect(document.activeElement).not.toBe(title);
  });

  it('新建首屏折叠分类和调度，优先级与截止时间同行，默认回车只保存待办', async () => {
    mockCreateTask.mockResolvedValueOnce(task);
    render(<App><TaskEditorDrawer open workspaceId="default" task={null}
      agents={[]} onClose={jest.fn()} onSaved={jest.fn()} /></App>);
    const title = await screen.findByLabelText('标题');
    const priorityRow = screen.getByLabelText('优先级').closest('.ant-form-item')?.parentElement;
    expect(priorityRow?.contains(screen.getByLabelText('截止时间'))).toBe(true);
    expect(priorityRow?.closest('.ant-collapse')).toBeNull();
    expect(screen.getByText('普通 P3')).toBeTruthy();
    expect(screen.getByLabelText('执行者').closest('.ant-form-item-hidden')).toBeTruthy();
    for (const label of ['分类与排期', '研发与调度高级设置']) {
      expect(screen.getByText(label).closest('[aria-expanded]')?.getAttribute('aria-expanded')).toBe('false');
    }
    for (const field of ['任务类型', '模型', '并行组（可选）', '调度策略模板', '执行窗口']) {
      expect(screen.getByLabelText(field).closest('.ant-collapse-item')?.textContent).toContain('研发与调度高级设置');
    }
    expect(screen.getByText('需求').closest('.te-actions')).toBeTruthy();
    expect(screen.queryByText(/general/)).toBeNull();
    expect(screen.queryByPlaceholderText(/general/)).toBeNull();
    expect(request).not.toHaveBeenCalled();
    fireEvent.change(title, { target: { value: '核对周会清单' } });
    fireEvent.keyDown(title, { key: 'Enter', code: 'Enter', keyCode: 13 });
    await waitFor(() => expect(mockCreateTask).toHaveBeenCalledWith('default', expect.objectContaining({
      priority: 'p3', workItemKind: 'task', taskType: 'general', autoDispatchEnabled: false, preferredAgentId: undefined,
    })));
  });

  it('指派后改回待办，已有执行者不随单提交，缺陷自动推断开发类型', async () => {
    const agent = { agentId: 'lead', name: '开发助手', isEnabled: true, isFrozen: false, createdAt: '', updatedAt: '' };
    mockCreateTask.mockResolvedValueOnce(task);
    render(<App><TaskEditorDrawer open workspaceId="default" task={null}
      draftText="修复翻页失效" agents={[agent]} onClose={jest.fn()} onSaved={jest.fn()} /></App>);
    fireEvent.click(screen.getByText('指派任务'));
    fireEvent.mouseDown(screen.getByLabelText('执行者'));
    fireEvent.click(await screen.findByText('开发助手'));
    fireEvent.click(screen.getByText('保存待办', { selector: 'div' }));
    fireEvent.click(screen.getByRole('button', { name: '保存待办' }));
    await waitFor(() => expect(mockCreateTask).toHaveBeenCalledWith('default', expect.objectContaining({
      taskType: 'implementation', preferredAgentId: undefined, autoDispatchEnabled: false,
    })));
    expect(request).not.toHaveBeenCalled();
  });

  it('恢复立即执行草稿后截止时间仍在主区，阶段提交保留截止时间、排期和中文覆盖类型', async () => {
    const dueAtUtc = '2027-01-15T08:00:00.000Z';
    sessionStorage.setItem(taskEditorDraftKey('default'), JSON.stringify({
      v: 1, mode: 'staged',
      values: { title: '清点库存', workItemKind: 'requirement', dueAtUtc, preferredAgentId: 'lead' },
    }));
    (request as jest.Mock).mockImplementation(async (url: string) => url.endsWith('/task-milestones')
      ? [{ milestoneId: 'ms', title: '一月', status: 'active' }] : []);
    mockCreateTask.mockResolvedValueOnce(task);
    render(<App><TaskEditorDrawer open workspaceId="default" task={null}
      agents={[]} onClose={jest.fn()} onSaved={jest.fn()} /></App>);
    expect(await screen.findByText('已恢复未提交草稿')).toBeTruthy();
    expect((screen.getByLabelText('截止时间') as HTMLInputElement).value).toContain('2027-01-15');
    expect(screen.getByText('研发与调度高级设置').closest('[aria-expanded]')?.getAttribute('aria-expanded')).toBe('false');
    expect(screen.getByText('由系统自动匹配执行者，先调研。')).toBeTruthy();
    expandClassification();
    fireEvent.mouseDown(screen.getByLabelText('排期'));
    fireEvent.click(await screen.findByText('一月'));
    expandAdvanced();
    expect(screen.getByText(/自动判断（调研）/)).toBeTruthy();
    fireEvent.change(screen.getByLabelText('任务类型'), { target: { value: '文档' } });
    fireEvent.click(screen.getByRole('button', { name: '创建并立即执行' }));
    await waitFor(() => expect(mockCreateTask).toHaveBeenCalledWith('default', expect.objectContaining({
      dueAtUtc, preferredAgentId: 'lead', taskType: 'documentation', milestoneId: 'ms',
      dispatchPolicyTemplateId: 'standard_dev_6', autoDispatchEnabled: true,
    })));
  });

  it.each(['立即执行', '由系统调度启动', '指派任务'])('%s 可选执行者和模型，选择执行者不会切换启动方式', async mode => {
    const agent = { agentId: 'lead', name: '开发助手', isEnabled: true, isFrozen: false,
      preferredProviderId: 'chosen', preferredModelId: 'model-v2', createdAt: '', updatedAt: '' };
    const receipt = { task, agentId: 'crew.new', assignmentId: 'a', sessionId: 'isolated', dispatchStatus: 'sent' };
    (request as jest.Mock).mockImplementation(async (url: string) => url.endsWith('/launch') ? receipt : { items: [] });
    mockCreateTask.mockResolvedValueOnce(task);
    const saved = jest.fn();
    render(<App><TaskEditorDrawer open workspaceId="default" task={null} agents={[agent]}
      onClose={jest.fn()} onSaved={saved} /></App>);
    fireEvent.change(await screen.findByLabelText('标题'), { target: { value: '新建' } });
    const direct = mode === '立即执行';
    const manual = mode === '指派任务';
    fireEvent.click(screen.getByText(manual ? mode : '立即执行'));
    expandAdvanced();
    if (!direct && !manual) {
      fireEvent.mouseDown(screen.getByRole('combobox', { name: '执行流程' }));
      fireEvent.click(await screen.findByText(mode));
    }
    fireEvent.mouseDown(screen.getByLabelText('执行者'));
    fireEvent.click(await screen.findByText('开发助手'));
    fireEvent.change(screen.getByLabelText('模型服务商'), { target: { value: 'chosen' } });
    fireEvent.change(screen.getByLabelText('模型'), { target: { value: 'model-v2' } });
    expect(screen.getByLabelText('所需能力').closest('[hidden]')).toBeNull();
    if (direct) expect(screen.getByText(/将使用开发助手的配置/)).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: manual ? '创建并指派' : '创建并立即执行' }));
    await waitFor(() => expect(saved).toHaveBeenCalledTimes(1));
    const calls = (request as jest.Mock).mock.calls.filter(([url]) => url.endsWith('/launch'));
    const route = { requiredProviderId: 'chosen', requiredModelId: 'model-v2' };
    if (direct) {
      expect(calls[0][1].data).toMatchObject({ ...route, cloneFromAgentId: 'lead' });
      expect(mockCreateTask).not.toHaveBeenCalled();
    } else {
      expect(calls).toHaveLength(0);
      expect(mockCreateTask.mock.calls[0][1]).toMatchObject({ ...route, preferredAgentId: 'lead', autoDispatchEnabled: !manual });
    }
  });

  it('新建时选策略和自动推进，保留偏好并绕开专属负责人直派',async()=>{
    (request as jest.Mock).mockImplementation(async(path:string)=>path.endsWith('templates')
      ?{items:[{templateId:'default',name:'研发模板'}]}:{items:[]});
    mockCreateTask.mockResolvedValueOnce(task);
    render(<App><TaskEditorDrawer open workspaceId="default" task={null} agents={[]}
      onClose={jest.fn()} onSaved={jest.fn()} /></App>);
    fireEvent.change(await screen.findByLabelText('标题'),{target:{value:'新建'}});
    expandAdvanced();
    fireEvent.mouseDown(screen.getByLabelText('调度策略模板'));
    fireEvent.click(await screen.findByText('研发模板'));
    const submit = runNow();
    expect(screen.getByText(/满足调度条件后自动启动/)).toBeTruthy();
    fireEvent.click(submit);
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

  it('将聊天中的缺陷转成一张有边界的快速修复任务，不另起负责人', async () => {
    (request as jest.Mock).mockResolvedValue([]);
    mockCreateTask.mockResolvedValueOnce(task);
    render(<App><TaskEditorDrawer open workspaceId="default" task={null}
      draftText="请修复翻页后返回时页码丢失" agents={[]} onClose={jest.fn()} onSaved={jest.fn()} /></App>);
    const submit = runNow();
    expandAdvanced();
    expect(screen.getByText(/未指定修改范围/)).toBeTruthy();
    fireEvent.change(screen.getByLabelText('指定修改范围'), { target: { value: 'src/tasks' } });
    fireEvent.click(submit);
    fireEvent.click(submit);
    await waitFor(() => expect(mockCreateTask).toHaveBeenCalledTimes(1));
    expect(mockCreateTask).toHaveBeenCalledWith('default', expect.objectContaining({
      title: '请修复翻页后返回时页码丢失', workItemKind: 'defect', description: '请修复翻页后返回时页码丢失',
      taskType: 'implementation', dispatchPolicyTemplateId: 'quick_fix_fast', writeScopes: ['src/tasks'],
      autoDispatchEnabled: true, acceptanceCriteria: expect.stringContaining('回归'),
    }));
    expect((request as jest.Mock).mock.calls.some(([url]) => url.endsWith('/launch'))).toBe(false);
  });

  it('聊天草稿丢失响应后原样重试复用提交标识，修改内容或范围后换新标识', async () => {
    (request as jest.Mock).mockResolvedValue([]);
    mockCreateTask.mockRejectedValueOnce(new Error('响应丢失'))
      .mockRejectedValueOnce(new Error('响应丢失'))
      .mockRejectedValueOnce(new Error('响应丢失'))
      .mockResolvedValueOnce(task);
    const saved = jest.fn();
    render(<App><TaskEditorDrawer open workspaceId="default" task={null}
      draftText="修复分页闪退" agents={[]} onClose={jest.fn()} onSaved={saved} /></App>);
    const submit = runNow();
    expandAdvanced();
    const send = async (count: number) => {
      fireEvent.click(submit);
      await waitFor(() => expect(mockCreateTask).toHaveBeenCalledTimes(count));
      return mockCreateTask.mock.calls[count - 1][1].clientRequestId;
    };
    fireEvent.change(screen.getByLabelText('指定修改范围'), { target: { value: 'src/page.ts' } });
    const first = await send(1);
    expect(first).toEqual(expect.stringMatching(/\S/));
    expect(await send(2)).toBe(first);
    fireEvent.change(screen.getByLabelText('标题'), { target: { value: '修复首页闪退' } });
    const edited = await send(3);
    expect(edited).toEqual(expect.stringMatching(/\S/));
    expect(edited).not.toBe(first);
    expect(saved).not.toHaveBeenCalled();
    fireEvent.change(screen.getByLabelText('指定修改范围'), { target: { value: 'src/home.ts' } });
    const scoped = await send(4);
    expect(scoped).not.toBe(edited);
    expect(scoped).toEqual(expect.stringMatching(/\S/));
    await waitFor(() => expect(saved).toHaveBeenCalledTimes(1));
  });

  it('只采用所选模块的范围，保留用户验收标准和多行原文', async () => {
    (request as jest.Mock).mockResolvedValue([
      { moduleId: 'm', name: '列表', defaultWriteScopes: ['src/list', 'tests/list'] },
      { moduleId: 'z', name: '设置', defaultWriteScopes: ['src/settings'] },
    ]);
    mockCreateTask.mockResolvedValueOnce(task);
    const text = '保存后列表仍是旧标题\n请查看 src/other';
    render(<App><TaskEditorDrawer open workspaceId="default" task={null}
      defaults={{ moduleId: 'm' }} draftText={text} agents={[]}
      onClose={jest.fn()} onSaved={jest.fn()} /></App>);
    const submit = runNow();
    expandClassification();
    expandAdvanced();
    await screen.findByText(/src\/list、tests\/list/);
    expect(mockCreateTask).not.toHaveBeenCalled();
    const field = await editor('验收标准');
    act(() => field.dispatch({ changes: { from: 0, to: field.state.doc.length, insert: '立即显示新标题' } }));
    fireEvent.click(submit);
    await waitFor(() => expect(mockCreateTask).toHaveBeenCalledWith('default', expect.objectContaining({
      title: '保存后列表仍是旧标题', description: text, workItemKind: 'defect', moduleId: 'm',
      writeScopes: ['src/list', 'tests/list'], acceptanceCriteria: '立即显示新标题',
      dispatchPolicyTemplateId: 'quick_fix_fast',
    })));
  });

  it('需求没有修改范围时先调研，自动生成验收标准', async () => {
    (request as jest.Mock).mockResolvedValue([]);
    mockCreateTask.mockResolvedValueOnce(task);
    render(<App><TaskEditorDrawer open workspaceId="default" task={null}
      draftText="导出任务清单" agents={[]} onClose={jest.fn()} onSaved={jest.fn()} /></App>);
    fireEvent.click(runNow());
    await waitFor(() => expect(mockCreateTask).toHaveBeenCalledWith('default', expect.objectContaining({
      title: '导出任务清单', workItemKind: 'requirement', taskType: 'research', dispatchPolicyTemplateId: 'standard_dev_6',
      writeScopes: [], autoDispatchEnabled: true, acceptanceCriteria: expect.stringContaining('需求边界'),
    })));
  });

  it('缺陷消息里的路径不授予写入范围，保留修订后的标题和描述，先按标准流程调研', async () => {
    (request as jest.Mock).mockResolvedValue([{ moduleId: 'm', name: '首页', defaultWriteScopes: ['src/home'] }]);
    mockCreateTask.mockResolvedValueOnce(task);
    render(<App><TaskEditorDrawer open workspaceId="default" task={null}
      draftText="请修复 src/home 闪退" agents={[]} onClose={jest.fn()} onSaved={jest.fn()} /></App>);
    fireEvent.change(await screen.findByLabelText('标题'), { target: { value: '首页闪退' } });
    const field = await editor('描述');
    act(() => field.dispatch({ changes: { from: 0, to: field.state.doc.length, insert: '返回首页时闪退' } }));
    expect(mockCreateTask).not.toHaveBeenCalled();
    fireEvent.click(runNow());
    await waitFor(() => expect(mockCreateTask).toHaveBeenCalledWith('default', expect.objectContaining({
      title: '首页闪退', description: '返回首页时闪退', workItemKind: 'defect',
      writeScopes: [], dispatchPolicyTemplateId: 'standard_dev_6', autoDispatchEnabled: true,
    })));
  });

  it('改为需求后即使有范围也走标准调研，手填范围替代模块预设', async () => {
    (request as jest.Mock).mockResolvedValue([{ moduleId: 'm', name: '首页', defaultWriteScopes: ['src/home'] }]);
    mockCreateTask.mockResolvedValueOnce(task);
    render(<App><TaskEditorDrawer open workspaceId="default" task={null}
      draftText="新增报错提示" agents={[]} onClose={jest.fn()} onSaved={jest.fn()} /></App>);
    const submit = runNow();
    expandClassification();
    expandAdvanced();
    fireEvent.mouseDown(await screen.findByRole('combobox', { name: '涉及的模块' }));
    fireEvent.click(await screen.findByText('首页'));
    await screen.findByText(/快速修复/);
    fireEvent.click(screen.getByText('需求'));
    fireEvent.change(screen.getByLabelText('指定修改范围'), { target: { value: ' src/home/error.ts \n\n' } });
    fireEvent.click(submit);
    await waitFor(() => expect(mockCreateTask).toHaveBeenCalledWith('default', expect.objectContaining({
      workItemKind: 'requirement', taskType: 'research', moduleId: 'm', writeScopes: ['src/home/error.ts'],
      dispatchPolicyTemplateId: 'standard_dev_6', autoDispatchEnabled: true,
    })));
  });

  it('从快速修复切到手动调度时只提交用户选择的策略，不沿用草稿范围', async () => {
    (request as jest.Mock).mockImplementation(async (url: string) =>
      url.endsWith('/task-modules') ? [] :
        { items: url.endsWith('templates') ? [{ templateId: 'custom', name: '专项调研' }] : [] });
    mockCreateTask.mockResolvedValueOnce(task);
    render(<App><TaskEditorDrawer open workspaceId="default" task={null}
      draftText="修复列表闪退" agents={[]} onClose={jest.fn()} onSaved={jest.fn()} /></App>);
    runNow();
    expandAdvanced();
    fireEvent.change(await screen.findByLabelText('指定修改范围'), { target: { value: 'src/tasks' } });
    fireEvent.click(screen.getByText('保存待办', { selector: 'div' }));
    fireEvent.mouseDown(screen.getByLabelText('调度策略模板'));
    fireEvent.click(await screen.findByText('专项调研'));
    expect(screen.queryByLabelText('执行流程')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: '保存待办' }));
    await waitFor(() => expect(mockCreateTask).toHaveBeenCalledTimes(1));
    expect(mockCreateTask).toHaveBeenCalledWith('default', expect.objectContaining({
      title: '修复列表闪退', dispatchPolicyTemplateId: 'custom', autoDispatchEnabled: false, writeScopes: [],
    }));
    expect((request as jest.Mock).mock.calls.some(([url]) => url.endsWith('/launch'))).toBe(false);
  });

  it.each(['sent', 'pending', 'dead'])('显式选择直启，保留负责人和单据，派发状态 %s', async dispatchStatus => {
    const saved = jest.fn();
    const ownerChat = { agentId: 'crew.first', assignmentId: 'a', sessionId: 'private' };
    const receipt = { task, ...ownerChat, dispatchStatus };
    (request as jest.Mock).mockImplementation(async (url: string) => {
      if (url.endsWith('/task-modules')) return [];
      if (dispatchStatus === 'dead') throw { response: { status: 409, data: receipt } };
      return receipt;
    });
    render(<App><TaskEditorDrawer open workspaceId="default" task={null}
      defaults={{ workItemKind: 'defect', moduleId: 'm', milestoneId: 'ms' }}
      agents={[]} onClose={jest.fn()} onSaved={saved} /></App>);
    fireEvent.change(await screen.findByLabelText('标题'), { target: { value: ' 复现崩溃 ' } });
    const send = runNow();
    expandAdvanced();
    fireEvent.mouseDown(screen.getByRole('combobox', { name: '执行流程' }));
    fireEvent.click(await screen.findByText('由专属负责人直接处理'));
    fireEvent.click(send);
    fireEvent.click(send);
    await waitFor(() => expect(saved).toHaveBeenCalledWith({ ...task, ownerChat }));
    const launches = (request as jest.Mock).mock.calls.filter(([url]) => url.endsWith('/launch'));
    expect(launches).toHaveLength(1);
    expect(request).toHaveBeenCalledWith('/api/workspaces/default/tasks/launch', expect.objectContaining({
      method: 'POST', data: expect.objectContaining({ title: '复现崩溃', workItemKind: 'defect',
        moduleId: 'm', milestoneId: 'ms' }),
    }));
    expect(launches[0][1].data).not.toHaveProperty('preferredAgentId');
    expect(mockCreateTask).not.toHaveBeenCalled();
  });

  it('从立即执行切换到问题，只保存待办并提示先分诊', async () => {
    (request as jest.Mock).mockResolvedValue([]);
    mockCreateTask.mockResolvedValueOnce(task);
    renderEditor(null);
    fireEvent.change(await screen.findByLabelText('标题'), { target: { value: '列表偶尔为空' } });
    runNow();
    expandClassification();
    fireEvent.click(screen.getByText('问题'));
    expect(await screen.findByText(/分诊/)).toBeTruthy();
    expect(screen.queryByText('立即执行')).toBeNull();
    expect(screen.queryByText('指派任务')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: '保存待办' }));
    await waitFor(() => expect(mockCreateTask).toHaveBeenCalledWith('default', expect.objectContaining({
      workItemKind: 'issue', autoDispatchEnabled: false, preferredAgentId: undefined,
    })));
    expect((request as jest.Mock).mock.calls.some(([url]) => url.endsWith('/launch'))).toBe(false);
  });

  it('恢复带调度策略的问题草稿，不提交旧策略或执行者', async () => {
    sessionStorage.setItem(taskEditorDraftKey('default'), JSON.stringify({
      v: 1, mode: 'launch',
      values: { title: '列表偶尔为空', workItemKind: 'issue', preferredAgentId: 'lead',
        dispatchPolicyTemplateId: 'standard_dev_6' },
    }));
    mockCreateTask.mockResolvedValueOnce(task);
    renderEditor(null);
    expect(await screen.findByText('已恢复未提交草稿')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: '保存待办' }));
    await waitFor(() => expect(mockCreateTask).toHaveBeenCalledTimes(1));
    const body = mockCreateTask.mock.calls[0][1];
    expect(body).toMatchObject({ workItemKind: 'issue', autoDispatchEnabled: false });
    expect(body.preferredAgentId).toBeUndefined();
    expect(body.dispatchPolicyTemplateId).toBeUndefined();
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
    fireEvent.click(screen.getByText(/高级设置/));
    fireEvent.change(screen.getByLabelText('仓库标识'), { target: { value: 'project' } });
    fireEvent.change(screen.getByLabelText('计划修改的文件或目录'), { target: { value: ' src/ui \n\nApp.slnx' } });
    fireEvent.change(screen.getByLabelText('计划工作树'), { target: { value: 'D:/wt' } });
    fireEvent.change(screen.getByLabelText('计划分支'), { target: { value: 'dev' } });
    fireEvent.click(screen.getByRole('button', { name: '保存待办' }));

    expect(await screen.findByText('已保存待办', {}, { timeout: 5000 })).toBeTruthy();
    expect(mockCreateTask).toHaveBeenCalledWith('default', expect.objectContaining({
      workItemKind: 'issue', moduleId: 'm', milestoneId: 'release',
      repositoryId: 'project', writeScopes: ['src/ui', 'App.slnx'], worktree: 'D:/wt', branch: 'dev',
    }));
  });

  it('抽屉显式设置高于详情弹窗的 zIndex (1050)', async () => {
    render(
      <App>
        <TaskEditorDrawer
          open
          workspaceId="default"
          task={null}
          agents={[]}
          onClose={jest.fn()}
          onSaved={jest.fn()}
        />
      </App>,
    );
    await screen.findByLabelText('标题');
    const drawerWrap = document.querySelector('.ant-drawer-content-wrapper') as HTMLElement | null;
    const drawerRoot = document.querySelector('.ant-drawer') as HTMLElement | null;
    expect(drawerRoot?.style.zIndex || drawerWrap?.style.zIndex).toBe('1050');
  });

  it('Esc 回归：打开截止时间 DatePicker 时按 Esc 仅关闭浮层，不关闭抽屉且不丢草稿', async () => {
    const onClose = jest.fn();
    render(
      <App>
        <TaskEditorDrawer
          open
          workspaceId="default"
          task={null}
          agents={[]}
          onClose={onClose}
          onSaved={jest.fn()}
        />
      </App>,
    );

    const titleInput = await screen.findByLabelText('标题');
    fireEvent.change(titleInput, { target: { value: '不能丢失的标题' } });
    const duePicker = screen.getByLabelText('截止时间');
    fireEvent.mouseDown(duePicker);
    fireEvent.click(duePicker);

    await waitFor(() => {
      expect(document.querySelector('.ant-picker-dropdown')).not.toBeNull();
    });

    // Simulate Escape while DatePicker dropdown is visible.
    fireEvent.keyDown(duePicker, { key: 'Escape', code: 'Escape' });

    expect(onClose).not.toHaveBeenCalled();
    expect(screen.queryByText('有未保存的内容')).toBeNull();
    expect((screen.getByLabelText('标题') as HTMLInputElement).value).toBe('不能丢失的标题');
  });

  it('未修改的表单按 Esc 直接关闭，不弹确认框', async () => {
    const onClose = jest.fn();
    render(
      <App>
        <TaskEditorDrawer
          open
          workspaceId="default"
          task={null}
          agents={[]}
          onClose={onClose}
          onSaved={jest.fn()}
        />
      </App>,
    );
    await screen.findByLabelText('标题');
    fireEvent.keyDown(document.body, { key: 'Escape', code: 'Escape' });
    expect(onClose).toHaveBeenCalledTimes(1);
    expect(screen.queryByText('有未保存的内容')).toBeNull();
  });

  it('脏表单退出弹出保留/放弃/继续编辑确认，保留草稿可从 sessionStorage 恢复并支持清空', async () => {
    const onClose = jest.fn();
    const { rerender } = render(
      <App>
        <TaskEditorDrawer
          open
          workspaceId="ws-draft"
          task={null}
          agents={[]}
          onClose={onClose}
          onSaved={jest.fn()}
        />
      </App>,
    );

    const titleInput = await screen.findByLabelText('标题');
    fireEvent.change(titleInput, { target: { value: '草稿标题 A' } });

    // Dismiss via Escape -> confirm dialog appears.
    fireEvent.keyDown(titleInput, { key: 'Escape', code: 'Escape' });
    expect(await screen.findByText('有未保存的内容')).toBeTruthy();
    expect(onClose).not.toHaveBeenCalled();

    // Verify confirm modal zIndex is above the Drawer (1050).
    const confirmWrap = Array.from(document.querySelectorAll('.ant-modal-wrap')).find((el) =>
      el.textContent?.includes('有未保存的内容'),
    ) as HTMLElement | undefined;
    expect(confirmWrap?.style.zIndex).toBe('1100');
    expect(document.querySelectorAll('.ant-modal-mask, .ant-drawer-mask')).toHaveLength(1);

    // Continue editing keeps drawer open and value intact.
    fireEvent.click(screen.getByRole('button', { name: '继续编辑' }));
    expect(onClose).not.toHaveBeenCalled();
    expect((screen.getByLabelText('标题') as HTMLInputElement).value).toBe('草稿标题 A');

    // Cancel -> keep draft closes and persists in sessionStorage.
    fireEvent.click(screen.getByRole('button', { name: /取\s*消/ }));
    expect(await screen.findByText('有未保存的内容')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: '保留草稿' }));
    expect(onClose).toHaveBeenCalledTimes(1);

    const draftKey = taskEditorDraftKey('ws-draft', null);
    expect(sessionStorage.getItem(draftKey)).toContain('草稿标题 A');

    // Close and reopen drawer -> draft restored with banner.
    rerender(
      <App>
        <TaskEditorDrawer
          open={false}
          workspaceId="ws-draft"
          task={null}
          agents={[]}
          onClose={onClose}
          onSaved={jest.fn()}
        />
      </App>,
    );
    rerender(
      <App>
        <TaskEditorDrawer
          open
          workspaceId="ws-draft"
          task={null}
          agents={[]}
          onClose={onClose}
          onSaved={jest.fn()}
        />
      </App>,
    );

    expect(await screen.findByText('已恢复未提交草稿')).toBeTruthy();
    expect((screen.getByLabelText('标题') as HTMLInputElement).value).toBe('草稿标题 A');

    // Clear restored draft resets form and removes sessionStorage entry.
    fireEvent.click(screen.getByRole('button', { name: /清\s*空/ }));
    await waitFor(() => {
      expect(sessionStorage.getItem(draftKey)).toBeNull();
    });
    expect((screen.getByLabelText('标题') as HTMLInputElement).value).toBe('');
  });

  it('放弃修改与提交成功均清理 sessionStorage 草稿', async () => {
    const onClose = jest.fn();
    mockCreateTask.mockResolvedValueOnce({ ...task, title: '提交标题' });
    const draftKey = taskEditorDraftKey('ws-clear', null);

    const { rerender } = render(
      <App>
        <TaskEditorDrawer
          open
          workspaceId="ws-clear"
          task={null}
          agents={[]}
          onClose={onClose}
          onSaved={jest.fn()}
        />
      </App>,
    );

    // 1. Discard removes draft.
    fireEvent.change(await screen.findByLabelText('标题'), { target: { value: '会被放弃' } });
    expect(sessionStorage.getItem(draftKey)).toContain('会被放弃');
    fireEvent.click(screen.getByRole('button', { name: /取\s*消/ }));
    fireEvent.click(await screen.findByRole('button', { name: '放弃修改' }));
    expect(sessionStorage.getItem(draftKey)).toBeNull();
    expect(onClose).toHaveBeenCalledTimes(1);

    // 2. Submit success removes draft.
    rerender(
      <App>
        <TaskEditorDrawer
          open={false}
          workspaceId="ws-clear"
          task={null}
          agents={[]}
          onClose={onClose}
          onSaved={jest.fn()}
        />
      </App>,
    );
    rerender(
      <App>
        <TaskEditorDrawer
          open
          workspaceId="ws-clear"
          task={null}
          agents={[]}
          onClose={onClose}
          onSaved={jest.fn()}
        />
      </App>,
    );
    fireEvent.change(await screen.findByLabelText('标题'), { target: { value: '提交标题' } });
    expect(sessionStorage.getItem(draftKey)).toContain('提交标题');
    fireEvent.click(screen.getByRole('button', { name: '保存待办' }));
    await waitFor(() => expect(mockCreateTask).toHaveBeenCalledTimes(1));
    await waitFor(() => expect(sessionStorage.getItem(draftKey)).toBeNull());
  });
});
