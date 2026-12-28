import * as React from 'react';
import { App } from 'antd';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { request } from '@umijs/max';
import { batchUpdateTasks, listTaskCatalog } from '@/services/platform/api';
import { useTaskCatalog } from '@/components/tasks/useTaskCatalog';
import { policyBatches } from './BatchPolicyDialog';
import { TaskList } from './TaskList';
type ListFilter = import('./workbench').ListFilter;
type TaskDto = import('./types').TaskDto;

jest.mock('@umijs/max', () => ({ request: jest.fn() }));
jest.mock('@/services/platform/api', () => ({ listTaskCatalog: jest.fn(), batchUpdateTasks: jest.fn() }));

const tasks: TaskDto[] = ['父单', '子单', '独立'].map((title, index) => ({
  title, taskId: String(index), workspaceId: 'ws', parentTaskId: index === 1 ? '0' : undefined,
  workItemKind: index === 0 ? 'requirement' : 'task', status: 'Ready', priority: 'p2', version: 2,
  executionView: { isComplete: true, boardBucket: 'Ready', activeExecutions: [] },
  taskType: 'general', boardColumn: 'Todo', allowedTransitions: [], executionWindow: 'inherit',
  requiredCapabilityIds: [], allowAgentFallback: true, autoDispatchEnabled: false, sortOrder: index,
  createdAtUtc: '2026-12-21', updatedAtUtc: '2026-12-21',
}));
const mockCreate = jest.fn();
const empty: TaskDto[] = [];
const counts = { all: 3, active: 3, ended: 0, board: { ready: 3, running: 0, attention: 0, waiting: 0 } };
function Fixture() {
  const [selected, setSelected] = React.useState<TaskDto>();
  const state = useTaskCatalog('ws', true, '列表', false);
  const [list, setList] = React.useState<ListFilter>({});
  return <App><TaskList workspace="ws" agents={[]} onRefresh={jest.fn()} list={list} onFilter={setList}
    state={state} revision={0} items={state.catalog.page?.items ?? empty} onBatchRemove={jest.fn()}
    onCreate={mockCreate}
    selectedId={selected?.taskId} onCloseReview={() => setSelected(undefined)}
    review={() => selected && <aside role="dialog"><input aria-label="备注" />审阅 {selected.title}</aside>}
    onBatchStatus={jest.fn()} onOpen={setSelected} /></App>;
}

const originalInnerWidth = window.innerWidth;

function setViewportWidth(width: number) {
  Object.defineProperty(window, 'innerWidth', {
    configurable: true,
    writable: true,
    value: width,
  });
}

afterAll(() => {
  setViewportWidth(originalInnerWidth);
});

beforeEach(() => {
  localStorage.clear();
  jest.clearAllMocks();
  setViewportWidth(1440);
  (listTaskCatalog as jest.Mock).mockImplementation(async (_, { cursor }) => ({
    items: cursor ? tasks.slice(2) : tasks.slice(0, 2), nextCursor: cursor ? null : '2', counts, isComplete: true,
  }));
  (request as jest.Mock).mockImplementation(async (path: string) => {
    if (path.endsWith('/batch-dispatch-policy')) return {updatedCount:2,skippedCount:1,results:[
      {taskId:'0',updated:true},{taskId:'1',updated:false,code:'stage.version_conflict'},{taskId:'2',updated:true}]};
    if (path.endsWith('dispatch-policy-templates')) return {items:[{templateId:'standard_dev_6',name:'标准研发'}]};
    if (path.endsWith('verification-rule-packs')) return {items:[]};
    if (path.endsWith('task-modules')) return [{ moduleId: 'm', name: '平台', defaultWriteScopes: [] }];
    if (path.endsWith('task-labels')) return [{ labelId: 'l', name: '高频', colorToken: 'blue' }];
    if (path.endsWith('/2/labels')) return [{ labelId: 'l', name: '高频', colorToken: 'blue' }];
    if (path.endsWith('/dependencies')) return { evaluation: { reasonCode: path.includes('/1/') ?
      'waiting_dependency' : 'dependencies_satisfied', waitingOnTaskIds: ['0'], brokenByTaskIds: [] } };
    return [];
  });
});

it('默认折叠，展开显示前置单；选择标签会继续读取首屏之外的单据', async () => {
  render(<Fixture />);
  const row = (await screen.findByText('父单')).closest('tr')!;
  expect(screen.queryByText('子单')).toBeNull();
  fireEvent.click(row.querySelector('.ant-table-row-expand-icon')!);
  expect(await screen.findByText('子单')).toBeTruthy();
  expect(await screen.findByText(/等待前置单/)).toBeTruthy();
  fireEvent.click(within(screen.getByLabelText('任务导航')).getByText('高频'));
  expect(await screen.findByText('独立')).toBeTruthy();
  expect(screen.queryByText('父单')).toBeNull();
  expect(listTaskCatalog).toHaveBeenCalledWith('ws', expect.objectContaining({ cursor: '2' }));
});

it('跨页全选含折叠子单，拖入模块后保留失败项及其原因', async () => {
  (batchUpdateTasks as jest.Mock).mockResolvedValue({ items: tasks.map(({ taskId }) =>
    ({ taskId, succeeded: taskId !== '2', code: 'task.version_conflict' })) });
  render(<Fixture />);
  await screen.findByText('父单');
  fireEvent.click(screen.getByText(/全选匹配项/));
  await screen.findByText('已选 3 项');
  const dataTransfer = { types: [] as string[], setData(type: string) { this.types.push(type); } };
  fireEvent.dragStart(screen.getByText('父单').closest('tr')!, { dataTransfer });
  fireEvent.drop(screen.getByText('平台'), { dataTransfer });
  await waitFor(() => expect(batchUpdateTasks).toHaveBeenCalledWith('ws', {
    taskIds: ['0', '1', '2'], expectedVersions: { '0': 2, '1': 2, '2': 2 }, moduleId: 'm',
  }));
  expect(await screen.findByText('已选 1 项')).toBeTruthy();
  expect(await screen.findByText(/单据已被修改/)).toBeTruthy();
});

it('内联创建子模块带入父级和默认代码路径', async () => {
  render(<Fixture />);
  fireEvent.click(await screen.findByLabelText('在平台下新建'));
  fireEvent.change(screen.getByLabelText('模块名称'), { target: { value: '页面' } });
  fireEvent.change(screen.getByLabelText('默认代码路径'), { target: { value: ' src/ \n api/' } });
  fireEvent.submit(screen.getByLabelText('模块名称').closest('form')!);
  await waitFor(() => expect(request).toHaveBeenCalledWith('/api/workspaces/ws/task-modules',
    expect.objectContaining({ method: 'POST', data: { name: '页面', defaultWriteScopes: ['src/', 'api/'], parentModuleId: 'm' } })));
});

it('方向键按可见行连续审单，输入时不跳单，Esc 关闭', async () => {
  render(<Fixture />);
  const row = (await screen.findByText('父单')).closest('tr')!;
  fireEvent.click(row.querySelector('.ant-table-row-expand-icon')!);
  fireEvent.click(screen.getByText('父单'));
  expect(screen.getByText('审阅 父单')).toBeTruthy();
  fireEvent.keyDown(screen.getByLabelText('备注'), { key: 'ArrowDown' });
  expect(screen.getByText('审阅 父单')).toBeTruthy();
  fireEvent.keyDown(document.body, { key: 'ArrowDown' });
  expect(screen.getByText('审阅 子单')).toBeTruthy();
  expect(document.activeElement).toBe(screen.getByText('子单'));
  fireEvent.keyDown(document.activeElement!, { key: 'ArrowUp' });
  expect(screen.getByText('审阅 父单')).toBeTruthy();
  fireEvent.keyDown(document.body, { key: 'Escape' });
  expect(screen.queryByRole('dialog')).toBeNull();
});

it('C 新建，P 打开当前行优先级，行内选择使用批量字段接口', async () => {
  (batchUpdateTasks as jest.Mock).mockResolvedValue({ items: [{ taskId: '1', succeeded: true }] });
  render(<Fixture />);
  const title = await screen.findByText('父单');
  fireEvent.keyDown(document.body, { key: 'c' });
  expect(mockCreate).toHaveBeenCalledTimes(1);
  title.focus();
  fireEvent.click(title.closest('tr')!.querySelector('.ant-table-row-expand-icon')!);
  fireEvent.click(title);
  fireEvent.keyDown(title, { key: 'ArrowDown' });
  fireEvent.keyDown(document.activeElement!, { key: 'p' });
  fireEvent.click(await screen.findByText('P0'));
  await waitFor(() => expect(batchUpdateTasks).toHaveBeenCalledWith('ws', {
    taskIds: ['1'], expectedVersions: { '1': 2 }, priority: 'p0',
  }));
});

it('全选当前页不包含折叠行，反选已展开行并清空选择', async () => {
  render(<Fixture />);
  const row = (await screen.findByText('父单')).closest('tr')!;
  await waitFor(()=>expect(screen.getByText('全选当前页').closest('button')?.disabled).toBe(false));
  fireEvent.click(screen.getByText('全选当前页'));
  expect(await screen.findByText('已选 2 项')).toBeTruthy();
  fireEvent.click(row.querySelector('.ant-table-row-expand-icon')!);
  const child = (await screen.findByText('子单')).closest('tr')!;
  fireEvent.click(screen.getByRole('button',{name:/反\s*选/}));
  expect(child.querySelector<HTMLInputElement>('input[type=checkbox]')?.checked).toBe(true);
  expect(row.querySelector<HTMLInputElement>('input[type=checkbox]')?.checked).toBe(false);
  fireEvent.click(screen.getByText('清空选择'));
  expect(screen.queryByText('批量设置调度策略模板')).toBeNull();
});

it('批量更换模板保留每张卡的推进开关，主动选择时统一修改，按 200 张分批', () => {
  const selected = Array.from({ length: 203 }, (_, i) => ({
    ...tasks[0], taskId: String(i), autoDispatchEnabled: i < 2,
  }));
  const mixed = policyBatches(selected, { dispatchPolicyTemplateId: 'std' });
  expect(mixed.map(batch => [batch.taskIds.length, batch.autoDispatchEnabled]))
    .toEqual([[200, false], [1, false], [2, true]]);
  expect(mixed[2].taskIds).toEqual(['0', '1']);
  const start = policyBatches(selected, { priority: 'p1', advance: 'start' });
  expect(start.map(batch => [batch.taskIds.length, batch.autoDispatchEnabled, batch.priority]))
    .toEqual([[200, true, 'p1'], [3, true, 'p1']]);
  expect(policyBatches(selected, { priority: 'p0' })[0].autoDispatchEnabled).toBeUndefined();
});

it('关闭单卡抽屉后批量套用策略并暂停推进，保留跳过项', async () => {
  // The closed task editor remains mounted with its own template field.
  render(<><input hidden id="dispatchPolicyTemplateId" /><Fixture /></>);
  const row = (await screen.findByText('父单')).closest('tr')!;
  fireEvent.click(row.querySelector('.ant-table-row-expand-icon')!);
  await screen.findByText('子单');
  await waitFor(()=>expect(screen.getByText('全选当前页').closest('button')?.disabled).toBe(false));
  fireEvent.click(screen.getByText('全选当前页'));
  fireEvent.click(await screen.findByText('批量设置调度策略模板'));
  const template = await screen.findByLabelText('调度策略模板');
  expect(template.closest('[role="dialog"]')).toBeTruthy();
  fireEvent.mouseDown(template);
  fireEvent.click(await screen.findByText('标准研发'));
  fireEvent.mouseDown(screen.getByLabelText('自动推进'));
  fireEvent.click(await screen.findByText('暂停自主推进'));
  fireEvent.click(screen.getByLabelText('立即初始化六阶段'));
  fireEvent.click(screen.getByText('应用到所选任务'));
  await waitFor(()=>expect((request as jest.Mock).mock.calls.find(([url])=>url.endsWith('/batch-dispatch-policy'))?.[1])
    .toMatchObject({method:'POST',data:{taskIds:['0','1','2'],
      dispatchPolicyTemplateId:'standard_dev_6',autoDispatchEnabled:false,initializeStages:true}}));
  expect(await screen.findByText('已更新 2 张任务，跳过 1 张', {selector:'.ant-modal-confirm-title'})).toBeTruthy();
  expect(screen.getByText('已选 1 项')).toBeTruthy();
});

it('1280×720 窄屏（<1440px）默认收起任务导航，点击目录按钮可展开；>=1440px 默认展开', async () => {
  setViewportWidth(1280);
  const narrow = render(<Fixture />);
  await screen.findByText('父单');
  expect(screen.queryByLabelText('任务导航')).toBeNull();
  const dirBtn = screen.getByRole('button', { name: /目\s*录/ });
  expect(dirBtn.getAttribute('aria-expanded')).toBe('false');

  fireEvent.click(dirBtn);
  expect(await screen.findByLabelText('任务导航')).toBeTruthy();
  expect(dirBtn.getAttribute('aria-expanded')).toBe('true');
  narrow.unmount();

  setViewportWidth(1440);
  render(<Fixture />);
  await screen.findByText('父单');
  expect(screen.getByLabelText('任务导航')).toBeTruthy();
});
