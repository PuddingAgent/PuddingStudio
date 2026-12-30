import * as React from 'react';
import { App } from 'antd';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { request } from '@umijs/max';
import { convertTask, getConvertedFromTask, getTask } from '@/services/platform/api';
import { TaskChecklist, TaskConversion } from './TaskReviewTools';

type TaskDto = import('./types').TaskDto;
jest.mock('@umijs/max', () => ({ request: jest.fn() }));
jest.mock('@/services/platform/api', () => ({
  convertTask: jest.fn(), getConvertedFromTask: jest.fn(), getTask: jest.fn(),
}));

const issue = { taskId: 'issue', workItemKind: 'issue', version: 7 } as TaskDto;
const source = { ...issue, convertedToTaskId: 'next' };
const target = { ...issue, taskId: 'next', workItemKind: 'defect' } as TaskDto;

it.each(['defect', 'requirement'])('问题转 %s 传当前版本并打开目标', async kind => {
  const onChanged = jest.fn(), onOpen = jest.fn();
  (convertTask as jest.Mock).mockResolvedValue({ source, target });
  render(<App><TaskConversion workspace="w" task={issue} onChanged={onChanged} onOpen={onOpen} /></App>);
  fireEvent.click(screen.getByText(kind === 'defect' ? '转缺陷' : '转需求'));
  fireEvent.click(await screen.findByText('确认转化'));
  await waitFor(() => expect(onOpen).toHaveBeenCalledWith(target));
  expect(onChanged).toHaveBeenCalledWith(source);
  expect(convertTask).toHaveBeenCalledWith('w', 'issue', { targetKind: kind, expectedVersion: 7 });
});

it.each(['pending_triage', 'need_info', 'rejected'] as const)('%s 问题不能从详情直接转化', triageState => {
  render(<App><TaskConversion workspace="w" task={{ ...issue, triageState }}
    onChanged={jest.fn()} onOpen={jest.fn()} /></App>);
  expect(screen.queryByText(/转缺陷|转需求/)).toBeNull();
});

it('已转化单不能再转，目标单可回到原问题', async () => {
  const onOpen = jest.fn();
  (request as jest.Mock).mockResolvedValue({ nodes: [
    { taskId: 'issue', displayKey: '#481' },
    { taskId: 'next', taskNumber: 482, subtaskNumber: 2 },
  ] });
  (getConvertedFromTask as jest.Mock).mockResolvedValue({ sourceTaskId: 'issue' });
  (getTask as jest.Mock).mockResolvedValue(source);
  const view = (task: TaskDto) => <App><TaskConversion key={task.taskId} workspace="w" task={task}
    onChanged={jest.fn()} onOpen={onOpen} /></App>;
  const { rerender } = render(view(source));
  expect(screen.queryByText('转需求')).toBeNull();
  expect(await screen.findByText('查看转化单据 #482_02')).toBeTruthy();
  rerender(view(target));
  fireEvent.click(await screen.findByText('查看原问题 #481'));
  await waitFor(() => expect(onOpen).toHaveBeenCalledWith(source));
});

it('按单据建立默认清单，提交验收状态与实证后刷新进度', async () => {
  const base = '/api/workspaces/w/tasks/t/checklist';
  const row = { itemId: '1', title: '回归测试', status: 'pending', checkKind: 'manual' };
  (request as jest.Mock).mockResolvedValueOnce([]).mockResolvedValueOnce([row]).mockResolvedValueOnce([row])
    .mockResolvedValueOnce({}).mockResolvedValueOnce([{ ...row, status: 'passed', evidenceRef: 'https://example.org/result' }]);
  render(<App><TaskChecklist workspace="w" taskId="t" /></App>);
  fireEvent.click(await screen.findByText('使用默认清单'));
  await screen.findByText('回归测试');
  expect(request).toHaveBeenCalledWith(base + '/defaults', expect.objectContaining({ method: 'POST' }));
  fireEvent.mouseDown(screen.getByRole('combobox', { name: '验收状态 回归测试' }));
  fireEvent.click(await screen.findByText('通过', { selector: '.ant-select-item-option-content' }));
  fireEvent.change(await screen.findByLabelText('验收实证 回归测试'), { target: { value: 'https://example.org/result' } });
  fireEvent.click(screen.getByText('提交验收'));
  expect(await screen.findByText('1 / 1 项通过')).toBeTruthy();
  expect(request).toHaveBeenCalledWith(base + '/1/status', expect.objectContaining({
    method: 'POST', data: { status: 'passed', evidenceRef: 'https://example.org/result' },
  }));
  expect(screen.getByRole('link').getAttribute('href')).toBe('https://example.org/result');
});
