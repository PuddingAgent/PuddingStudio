import { fireEvent, render, screen } from '@testing-library/react';
import { errorContent } from './RecoveryMessage';

it('only refreshes after an explicit click and keeps the original code folded', () => {
  const refresh = jest.fn();
  render(errorContent({ code: 'task_state_conflict', message: 'Conflict' }, undefined, { refresh }));
  expect(screen.getByText('task_state_conflict').closest('details')!.open).toBe(false);
  expect(refresh).not.toHaveBeenCalled();
  fireEvent.click(screen.getByRole('button', { name: '刷新任务' }));
  expect(refresh).toHaveBeenCalledTimes(1);
});

it('opens the current task execution when a handler is available', () => {
  const execution = jest.fn();
  render(errorContent('execution_terminal_without_task_settlement', undefined, { execution }));
  fireEvent.click(screen.getByRole('button', { name: '查看执行记录' }));
  expect(execution).toHaveBeenCalledTimes(1);
});

it('does not send a local tool login failure to the web login page', () => {
  const refresh = jest.fn();
  render(errorContent('agy usage: login required', undefined, { refresh }));
  expect(screen.queryByRole('link')).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: '刷新额度' }));
  expect(refresh).toHaveBeenCalledTimes(1);
});
