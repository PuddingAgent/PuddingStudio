import { request } from '@umijs/max';
import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { App } from 'antd';
import * as React from 'react';
import { ResponsiveDrawer, ResponsiveModal } from '@/components/ResponsiveOverlay';
import { catalogSummary } from '@/components/tasks/TaskCatalogControls';
import { useTaskCatalog } from '@/components/tasks/useTaskCatalog';
import { renderTaskView as render } from '../../../tests/renderTaskView';
import { TaskInboxSummary } from './TaskInboxSummary';
import { TaskSectionTabs } from './TaskSectionTabs';
import { TaskTable, navigateRows } from './TaskTable';
import { TaskViewToolbar } from './TaskViewToolbar';
type TaskDto = import('./types').TaskDto;
type TopSection = import('./TaskSectionTabs').TopSection;

jest.mock('@umijs/max', () => ({ request: jest.fn() }));

const width = window.innerWidth;
const resize = (value: number) => {
  Object.defineProperty(window, 'innerWidth', { value, configurable: true });
  act(() => { window.dispatchEvent(new Event('resize')); });
};

beforeEach(() => {
  localStorage.clear();
  resize(375);
});
afterEach(() => resize(width));

function Toolbar() {
  const state = useTaskCatalog(undefined, false, '列表', false, initial);
  return (
    <TaskViewToolbar state={state} agents={[]} summary={catalogSummary(state.catalog, false)}
      pipeline={false} catalogVisible switchView={state.setTaskView} onShowPipeline={jest.fn()} />
  );
}
const initial = { updatedFromUtc: '2026-12-01', updatedBeforeUtc: '2026-12-05' };

it('筛选收进抽屉，日期范围计为一项，清除时同步恢复搜索和范围', async () => {
  render(<Toolbar />);
  expect(screen.queryByLabelText('筛选优先级')).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: /^筛\s*选$/ }));
  const drawer = within(await screen.findByRole('dialog'));
  fireEvent.click(drawer.getByText('仅看阻塞'));
  fireEvent.change(drawer.getByLabelText(/按标题/), { target: { value: '周报' } });
  await waitFor(() => expect(document.querySelector('.ant-badge-count')?.getAttribute('title')).toBe('3'));
  fireEvent.click(drawer.getByText('清除筛选'));
  expect((drawer.getByLabelText(/按标题/) as HTMLInputElement).value).toBe('');
  expect(drawer.getByText('仅看阻塞').getAttribute('aria-pressed')).toBe('false');
  fireEvent.click(drawer.getByRole('button', { name: /完\s*成/ }));
  expect(screen.getByRole('button', { name: /^筛\s*选$/ }).getAttribute('aria-expanded')).toBe('false');
  resize(768);
  expect(screen.getByRole('combobox', { name: '筛选优先级' })).toBeTruthy();
});

it('窄屏保留缺陷入口，切换标签时将当前项滚入视野', () => {
  const scroll = jest.fn();
  function Tabs() {
    const [active, setActive] = React.useState<TopSection>('runs');
    return <TaskSectionTabs topSection={active} standalone openDefectCount={3} onChange={setActive} />;
  }
  render(<Tabs />);
  expect(screen.getByLabelText('未闭环缺陷 3 个')).toBeTruthy();
  const schedules = screen.getByTestId('workflows-top-tab-schedules');
  schedules.scrollIntoView = scroll;
  fireEvent.click(schedules);
  expect(schedules.getAttribute('aria-selected')).toBe('true');
  expect(scroll).toHaveBeenCalledWith(expect.objectContaining({ inline: 'nearest' }));
});

it('767px 下卡片显示执行信息，保留折叠、多选和详情导航，768px 恢复表格', () => {
  resize(767);
  const onOpen = jest.fn();
  const parent: TaskDto = {
    workspaceId: 'ws', taskId: 'a', title: '核对周报', priority: 'p1', status: 'InProgress',
    taskType: 'general', workItemKind: 'task', boardColumn: 'Todo', executionWindow: 'inherit',
    allowedTransitions: [], requiredCapabilityIds: [], allowAgentFallback: true, autoDispatchEnabled: false,
    createdAtUtc: '2026-12-01', updatedAtUtc: '2026-12-06', version: 1, sortOrder: 0,
    executionView: { boardBucket: 'Running', isComplete: true,
      activeExecutions: [{ agentId: 'agent', startedAtUtc: '2026-12-05' }] },
  };
  const items = [parent, { ...parent, taskId: 'b', title: '校验', parentTaskId: 'a' }];
  render(<App><TaskTable items={items} agentNameMap={{ agent: '小林' }} onOpen={onOpen}
    onBatchRemove={jest.fn()} onBatchStatus={jest.fn()} /></App>);
  const host = screen.getByTestId('tasks-table-scroll-host');
  expect(host.querySelector('table')).toBeNull();
  const card = within(screen.getByRole('article'));
  for (const text of ['执行中', 'P1', '小林', '2026-12-06 00:00']) expect(card.getByText(text)).toBeTruthy();
  fireEvent.click(card.getByText('核对周报'));
  expect(onOpen).toHaveBeenCalledWith(expect.objectContaining({ taskId: 'a' }));
  fireEvent.click(card.getByLabelText('展开核对周报的子任务'));
  fireEvent.click(screen.getByLabelText('选择校验'));
  expect(screen.getByText('已选 1 项')).toBeTruthy();
  act(() => navigateRows(host, 'a', 1));
  expect(onOpen).toHaveBeenLastCalledWith(expect.objectContaining({ taskId: 'b' }));
  resize(768);
  expect(host.querySelector('table')).toBeTruthy();
  expect(screen.getByText('校验').closest('tr')).toBeTruthy();
});

it('375px 一次打开待确认，提交沿用原审批版本', async () => {
  const retry = jest.fn();
  const row = { title: '周报', taskId: 'a', version: 7, priority: 'p1', requests: [
    { kind: 'start' as const, reason: '确认开始', runId: 'run', nodeId: 'step', attempt: 1, sinceUtc: '2026-12-05' },
  ] };
  render(<App><TaskInboxSummary workspaceId="ws" onOpen={jest.fn()} onShowBoard={jest.fn()}
    inbox={{ rows: [row], count: 1, complete: true, failed: false, retry }} /></App>);
  fireEvent.click(screen.getByText('待我确认 1'));
  const drawer = within(await screen.findByRole('dialog'));
  fireEvent.click(drawer.getByText('同意开始'));
  await waitFor(() => expect(retry).toHaveBeenCalledTimes(1));
  expect(request).toHaveBeenCalledWith('/api/workspaces/ws/tasks/a/confirm/run/step',
    expect.objectContaining({ data: expect.objectContaining({ action: 'approve', expectedVersion: 7 }) }));
});

it('弹窗与抽屉跟随断点恢复原宽度，输入内容保留', () => {
  render(<>
    <ResponsiveDrawer open width={420}><input aria-label="名称" /></ResponsiveDrawer>
    <ResponsiveModal open width="min(920px, 94vw)" className="qs-modal" />
  </>);
  const drawer = document.querySelector<HTMLElement>('.ant-drawer-content-wrapper');
  const modal = document.querySelector<HTMLElement>('.ant-modal.qs-modal');
  expect(drawer?.style.width).toBe('100vw');
  expect(modal?.style.width).toBe('100vw');
  fireEvent.change(screen.getByLabelText('名称'), { target: { value: '草稿' } });
  resize(768);
  expect(drawer?.style.width).toBe('420px');
  expect(modal?.classList.contains('pudding-mobile-modal')).toBe(false);
  expect(screen.getByDisplayValue('草稿')).toBeTruthy();
});
