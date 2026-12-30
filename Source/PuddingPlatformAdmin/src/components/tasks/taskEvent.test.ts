import { eventActor, eventChanges } from './taskEvent';

it('工作区预算提醒使用可读名称，并显示用量和提醒原因', () => {
  const message = '工作区今日已达到预算提醒线（900 Token，费用 1.5）。';
  const event = { actorId: 'task-budget', changes: [{ field: 'budgetWarning', before: null, after: message }] };
  expect(eventActor(event, String)).toBe('预算提醒');
  expect(eventChanges(event, String)).toBe(message);
});
