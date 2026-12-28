import * as React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { request } from '@umijs/max';
import { getTask, taskConclusionAction } from '@/services/platform/api';
import { TaskInboxSummary } from '@/pages/workspace-tasks/TaskInboxSummary';
import { ConfirmationCard } from './ConfirmationCard';
import { useTaskInbox } from './useTaskInbox';
type InboxRequest = import('./useTaskInbox').InboxRequest;

jest.mock('@umijs/max', () => ({ request: jest.fn() }));
jest.mock('@/services/platform/api', () => ({ getTask: jest.fn(), taskConclusionAction: jest.fn() }));
const sinceUtc = '2026-12-20T12:00:01.114Z';
const snapshot = { runId: 'run 1', nodeId: 'step', attempt: 1, reason: '收到申请', sinceUtc };
const refresh = jest.fn();
const open = jest.fn();
const card = (req: Partial<InboxRequest>, complete = true) => <ConfirmationCard
  workspace="ws" complete={complete} refresh={refresh} open={open} row={{
    title: '周报', taskId: 'task', priority: 'p2', workItemKind: 'requirement', version: 7,
    requests: [{ kind: 'start', ...snapshot, ...req }],
  }} />;
beforeEach(() => { jest.clearAllMocks(); (request as jest.Mock).mockResolvedValue(undefined); });
it.each([['start', '同意开始'], ['handoff', '同意交接']] as const)('one click submits %s once', async (kind,label) => {
  render(card({kind}));
  const choice = screen.getByRole('button', { name: new RegExp(label + '.*推荐') });
  fireEvent.click(choice);
  fireEvent.click(choice);
  await waitFor(() => expect(refresh).toHaveBeenCalledTimes(1));
  expect(request).toHaveBeenCalledTimes(1);
  expect(request).toHaveBeenCalledWith('/api/workspaces/ws/tasks/task/confirm/run%201/step',
    expect.objectContaining({ method: 'POST', data: expect.objectContaining({ taskId:'task', kind, action:'approve',
      expectedVersion:7, expectedAttempt:1, expectedUpdatedAt:Date.parse(sinceUtc) }) }));
});
it('sends the selected answer, never raw question data', async () => {
  render(card({ kind:'reply', reason:'展示哪些？选项 A 推荐：默认隐藏，提供开关 / 选项 B：完全隐藏' }));
  fireEvent.click(screen.getByText('完全隐藏'));
  await waitFor(() => expect(refresh).toHaveBeenCalled());
  expect((request as jest.Mock).mock.calls[0][1].data.answer).toBe('完全隐藏');
});
it('signs only the displayed receipt', async () => {
  render(card({ kind:'accept', requestId:'receipt' }));
  fireEvent.click(screen.getByText('签收本版'));
  await waitFor(() => expect(refresh).toHaveBeenCalled());
  expect(taskConclusionAction).toHaveBeenCalledWith('ws','task','accept',7,'receipt');
});
it('待我确认从收件箱加载阶段提醒，点击审阅时保留任务和交付版本', async () => {
  const task = { workspaceId: 'ws', taskId: 'task', version: 7 };
  const review: InboxRequest = {
    kind: 'stage', stageId: 's0', stageKey: 'research', stageVersion: 3, round: 1,
    deliveryId: 'd1', sinceUtc, reason: '调研已有结论，请核对目标和范围。',
  };
  (request as jest.Mock).mockResolvedValueOnce({
    isComplete: true,
    items: [{ taskId: task.taskId, version: task.version, title: '调研', priority: 'p2', requests: [review] }],
  });
  (getTask as jest.Mock).mockResolvedValueOnce(task);
  function Inbox() {
    const inbox = useTaskInbox('ws');
    return <TaskInboxSummary workspaceId="ws" inbox={inbox} onOpen={open} onShowBoard={jest.fn()} />;
  }
  render(<Inbox />);
  fireEvent.click(await screen.findByRole('button', { name: /待我确认 1/ }));
  expect(await screen.findByText('阶段待审')).toBeTruthy();
  expect(screen.getByText(review.reason)).toBeTruthy();
  fireEvent.click(screen.getByText('审阅本次交付'));
  await waitFor(() => expect(open).toHaveBeenCalledWith(task, { ...review, workspace: 'ws', version: 7 }));
  expect(request).toHaveBeenCalledTimes(1);
  expect(request).toHaveBeenCalledWith('/api/workspaces/ws/tasks/inbox', expect.objectContaining({ method: 'GET' }));
});
it('新版阶段交付不沿用上一版的稍后决定，打开只传递新版', () => {
  const review = { kind: 'stage' as const, stageId: 's1', stageKey: 'plan', stageVersion: 3, round: 1 };
  const { rerender } = render(card({ ...review, deliveryId: 'old' }));
  fireEvent.click(screen.getByText('稍后决定'));
  rerender(card({ ...review, deliveryId: 'new' }));
  fireEvent.click(screen.getByText('审阅本次交付'));
  expect(open).toHaveBeenCalledWith(expect.objectContaining({ ...review, deliveryId: 'new' }));
  expect(request).not.toHaveBeenCalled();
});
it('a conflict offers a refresh without retrying', async () => {
  (request as jest.Mock).mockRejectedValueOnce(new Error('Forbidden'));
  const { container } = render(card({kind:'approval',requestId:'gate',reason:'completion_requires_gate'}));
  fireEvent.click(screen.getByText('退回修改'));
  fireEvent.click(await screen.findByRole('button', { name: /刷\s*新/ }));
  expect(request).toHaveBeenCalledTimes(1);
  expect(request).toHaveBeenCalledWith('/api/workspaces/ws/tasks/task/verification/gate/decision',
    expect.objectContaining({ params: {expectedVersion:7}, data:'false' }));
  expect(container.textContent).not.toMatch(/Forbidden|completion_requires_gate/);
});
it('never approves from an incomplete snapshot', () => {
  render(card({}, false));
  fireEvent.click(screen.getByText('同意开始'));
  fireEvent.click(screen.getByText('查看详情'));
  expect(open).toHaveBeenCalled();
  expect(request).not.toHaveBeenCalled();
});

it('待我确认优先显示业务编号，缺少编号时隐藏内部标识', () => {
  const taskId = 'cbeb8c3d015649148e9f8032e395d093';
  const view = (fields: { displayKey?: string; taskNumber?: number; subtaskNumber?: number }) =>
    <ConfirmationCard workspace="ws" complete refresh={refresh} open={open}
      row={{ ...fields, taskId, title: '周报', priority: 'p2', version: 7, requests: [{ kind: 'start', ...snapshot }] }} />;
  const { container, rerender } = render(view({ displayKey: '#472', taskNumber: 8 }));
  expect(screen.getByText('#472')).toBeTruthy();
  rerender(view({ taskNumber: 473, subtaskNumber: 7 }));
  expect(screen.getByText('#473_07')).toBeTruthy();
  rerender(view({}));
  expect(container.textContent).not.toContain('cbeb8c3d');
});
