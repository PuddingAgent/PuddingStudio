import React from 'react';
import { act, fireEvent, render, screen } from '@testing-library/react';
import type { ChatTurn, TimelineItem } from '../types';
import { composerActivity } from './composerActivity';
import ComposerProgress from './ComposerProgress';

const start = Date.parse('2026-12-23T01:00:00Z');
const call: TimelineItem = {
  type: 'tool_call',
  id: 'start',
  toolCallId: 'read-1',
  name: 'read_file',
  status: 'tool_call',
  timestamp: start,
  collapsed: true,
  arguments: 'private',
};

function activity(timelineItems: TimelineItem[], answerMarkdown = '') {
  const turn: ChatTurn = {
    turnId: 'turn1',
    userMessage: {
      id: 'msg',
      text: '核对',
      status: 'success',
      timestamp: start - 20000,
    },
    assistant: {
      id: 'reply',
      status: 'thinking',
      timelineItems,
      answerMarkdown,
      isStreaming: true,
      renderMode: 'structured',
    },
  };
  return composerActivity([turn]);
}

beforeEach(() => {
  jest.useFakeTimers({ now: start + 5000 });
});
afterEach(() => {
  jest.restoreAllMocks();
  jest.useRealTimers();
});

it('按调用身份区分并发、乱序结果和占位，忽略已完成调用', () => {
  const other = {
    ...call,
    id: 'other',
    toolCallId: 'file-2',
    name: 'list_dir',
  };
  const result = { ...other, type: 'tool_result' as const, id: 'end' };
  expect(activity([call, other]).action).toBe('正在调用工具：浏览目录');
  expect(activity([call, result, other]).action).toBe('正在调用工具：读取文件');
  expect(activity([{ ...call, placeholder: true }, other, result]).action).toBe(
    '正在处理工具结果',
  );
  expect(activity([{ ...call, status: 'failed' }]).action).toBe('正在思考');
});

it('本步计时，静默满 60 秒才提示取消，后续事件解除提示且不重置本步', () => {
  const props = { fallback: '', disabled: false, onStop: jest.fn() };
  const setInterval = jest.spyOn(window, 'setInterval');
  const clearInterval = jest.spyOn(window, 'clearInterval');
  const view = render(
    <ComposerProgress {...props} activity={activity([call])} />,
  );
  const clock = setInterval.mock.calls.findIndex(([, delay]) => delay === 1000);
  expect(clock).toBeGreaterThanOrEqual(0);
  expect(screen.getByText('正在调用工具：读取文件')).toBeTruthy();
  expect(screen.getByRole('timer').textContent).toBe('已耗时 5 秒');
  expect(view.container.textContent).not.toContain('private');
  act(() => jest.advanceTimersByTime(54000));
  expect(screen.queryByRole('alert')).toBeNull();
  act(() => jest.advanceTimersByTime(1000));
  expect(screen.getByRole('alert').textContent).toBe('暂未收到新进展');
  expect(screen.getByText('已等待 60 秒')).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: '取消本轮' }));
  expect(props.onStop).toHaveBeenCalledTimes(1);
  view.rerender(
    <ComposerProgress
      {...props}
      activity={activity([
        call,
        {
          ...call,
          id: 'heartbeat',
          type: 'subagent_progress',
          timestamp: Date.now(),
        },
      ])}
    />,
  );
  expect(screen.queryByRole('alert')).toBeNull();
  expect(screen.getByRole('timer').textContent).toBe('已耗时 60 秒');
  view.unmount();
  expect(clearInterval).toHaveBeenCalledWith(
    setInterval.mock.results[clock].value,
  );
});

it('持续输出不会误报超时，等待审批时不催促取消', () => {
  const props = { fallback: '', disabled: false, onStop: jest.fn() };
  const view = render(
    <ComposerProgress {...props} activity={activity([], '初稿')} />,
  );
  act(() => jest.advanceTimersByTime(30000));
  view.rerender(
    <ComposerProgress {...props} activity={activity([], '初稿和增量')} />,
  );
  act(() => jest.advanceTimersByTime(31000));
  expect(screen.queryByRole('alert')).toBeNull();
  view.rerender(
    <ComposerProgress
      {...props}
      activity={{ ...activity([]), waiting: true }}
    />,
  );
  act(() => jest.advanceTimersByTime(120000));
  expect(screen.queryByRole('alert')).toBeNull();
});
