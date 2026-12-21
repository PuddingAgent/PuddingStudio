import React from 'react';
import { act, fireEvent, render, screen, within } from '@testing-library/react';
import type { ChatTurn } from '../types';
import type { ChatRuntime, ChatSurfaceBinding } from './useChatSessionRuntime';
import {
  EmbeddedChatSurface,
  type SurfaceSlotProps,
} from './EmbeddedChatSurface';
import { fixture, main, opened, task } from './testing/fixture';

function Timeline({ session }: SurfaceSlotProps<ChatTurn>) {
  return (
    <ol>
      {session.turns.map((turn) => (
        <li key={turn.turnId}>{turn.turnId}</li>
      ))}
    </ol>
  );
}

function Windows({
  runtime,
  popup = task,
}: {
  runtime: ChatRuntime<ChatTurn>;
  popup?: ChatSurfaceBinding | null;
}) {
  const props = {
    runtime,
    MessageList: Timeline,
    isSendShortcut: (e: React.KeyboardEvent) => e.ctrlKey && e.key === 'Enter',
    composerExtra: ({ session: { actions } }: SurfaceSlotProps<ChatTurn>) => (
      <>
        <button onClick={() => actions?.changeDraft({ skills: ['查资料'] })}>
          查资料
        </button>
        <button onClick={() => actions?.steerMessage('turn', '补充')}>
          干预
        </button>
        <button onClick={() => actions?.cancelTurn('turn')}>取消</button>
      </>
    ),
  };
  return (
    <>
      <EmbeddedChatSurface
        {...props}
        variant="full"
        binding={main}
        label="主窗"
      />
      {popup && (
        <div role="dialog" aria-label="任务">
          <EmbeddedChatSurface
            {...props}
            variant="modal"
            binding={popup}
            label="弹窗"
          />
        </div>
      )}
    </>
  );
}

const settle = () => act(async () => {});
const panel = (index: number) =>
  within(screen.getByRole('region', { name: index ? '弹窗' : '主窗' }));
const input = (index: number) =>
  panel(index).getByRole('textbox') as HTMLTextAreaElement;
const type = (index: number, value: string) =>
  fireEvent.change(input(index), { target: { value } });
const send = (index: number) => fireEvent.click(panel(index).getByText('发送'));

it.each([
  '文本',
  '仅技能',
  '图片',
  '快捷键',
  '失败重试',
])('双窗独立发送 %s', async (mode) => {
  const { runtime, client } = fixture();
  render(<Windows runtime={runtime} />);
  await settle();
  for (const i of [0, 1]) {
    client.command.mockClear();
    const text = mode === '仅技能' ? '' : '正文' + i;
    type(1 - i, '未发送' + i);
    type(i, text);
    const file = new File(['pixels'], 'photo.png', { type: 'image/png' });
    if (mode === '仅技能') fireEvent.click(panel(i).getByText('查资料'));
    if (mode === '图片')
      fireEvent.change(panel(i).getByLabelText('添加图片'), {
        target: { files: [file] },
      });
    input(i).focus();
    expect(document.activeElement).toBe(input(i));
    fireEvent(window, new CustomEvent('pudding:chat:send'));
    expect(client.command).not.toHaveBeenCalled();
    if (mode === '失败重试') {
      client.command.mockRejectedValueOnce(new Error('offline'));
      send(i);
      await settle();
      expect(input(i).value).toBe(text);
      expect(input(1 - i).value).toBe('未发送' + i);
      expect(client.command).toHaveBeenCalledTimes(1);
      expect(client.command.mock.calls[0][0]).toBe(i ? 'task-A' : 'main');
      client.command.mockClear();
    }
    if (mode === '快捷键')
      fireEvent.keyDown(input(i), { key: 'Enter', ctrlKey: true });
    else send(i);
    await settle();
    expect(client.command).toHaveBeenCalledTimes(1);
    expect(client.command).toHaveBeenCalledWith(
      i ? 'task-A' : 'main',
      {
        kind: 'send',
        draft: {
          text,
          skills: mode === '仅技能' ? ['查资料'] : [],
          images: mode === '图片' ? [file] : [],
        },
      },
      expect.anything(),
    );
    expect(input(i).value).toBe('');
    expect(input(1 - i).value).toBe('未发送' + i);
  }
});

it('retains edits made during submission and ignores repeat clicks', async () => {
  const { runtime, client } = fixture();
  let resolve!: () => void;
  client.command.mockImplementationOnce(
    () =>
      new Promise<void>((done) => {
        resolve = done;
      }),
  );
  render(<Windows runtime={runtime} />);
  await settle();
  type(1, '先发送');
  send(1);
  fireEvent.keyDown(input(1), { key: 'Enter', ctrlKey: true });
  type(1, '下一条');
  await act(async () => resolve());
  expect(client.command).toHaveBeenCalledTimes(1);
  expect(input(1).value).toBe('下一条');
});

it.each([
  'binding',
  'server',
])('readOnly %s removes input, shortcuts and active turn controls', async (source) => {
  const { runtime, client } = fixture();
  client.ensureScoped.mockImplementation(async (target) => ({
    ...opened(target),
    readOnly: source === 'server' && target.scope === 'task',
  }));
  render(
    <Windows
      runtime={runtime}
      popup={{ ...task, readOnly: source === 'binding' }}
    />,
  );
  await settle();
  type(0, '主窗草稿');
  expect(panel(1).queryByRole('textbox')).toBeNull();
  for (const name of ['发送', '干预', '取消'])
    expect(panel(1).queryByText(name)).toBeNull();
  fireEvent.keyDown(panel(1).getByText('只读会话'), {
    key: 'Enter',
    ctrlKey: true,
  });
  fireEvent(window, new CustomEvent('pudding:chat:send'));
  expect(client.command).not.toHaveBeenCalled();
  expect(input(0).value).toBe('主窗草稿');
});

it('replays two interleaved streams across disconnect, ignores duplicates and late callbacks', async () => {
  jest.useFakeTimers({ doNotFake: ['queueMicrotask', 'nextTick'] });
  try {
    const { runtime, last, streams, client } = fixture();
    render(<Windows runtime={runtime} />);
    await settle();
    const ids = ['main', 'task-A'];
    const frame = (sessionId: string, sequenceNum: number) => ({
      sessionId,
      sequenceNum,
      type: 'message.content.appended',
    });
    act(() => {
      for (let n = 1; n <= 50; n++)
        for (const id of ids) last(id).event(frame(id, n));
      const old = last('task-A');
      for (const id of ids) last(id).disconnected({});
      jest.advanceTimersByTime(500);
      old.event(frame('task-A', 150));
      last('main').event(frame('task-A', 200));
      for (let n = 48; n <= 100; n++)
        for (const id of ids) last(id).event(frame(id, n));
    });
    expect(client.project).toHaveBeenCalledTimes(200);
    ids.forEach((id, index) => {
      expect(streams(id).map((call) => call[1])).toEqual([0, 50]);
      expect(
        panel(index)
          .getAllByRole('listitem')
          .map((node) => node.textContent),
      ).toEqual(Array.from({ length: 100 }, (_, n) => id + '-' + (n + 1)));
    });
  } finally {
    jest.useRealTimers();
  }
});

it('shares one subscription and releases it only after the last window', async () => {
  const { runtime, client, active, last } = fixture();
  const view = render(<Windows runtime={runtime} popup={main} />);
  await settle();
  expect(client.ensureScoped).toHaveBeenCalledTimes(1);
  expect(client.subscribe).toHaveBeenCalledTimes(1);
  expect(active.size).toBe(1);
  view.rerender(<Windows runtime={runtime} popup={null} />);
  expect(active.size).toBe(1);
  act(() =>
    last('main').event({
      sessionId: 'main',
      type: 'turn.completed',
      sequenceNum: 1,
    }),
  );
  expect(panel(0).getByText('main-1')).toBeTruthy();
  view.unmount();
  expect(active.size).toBe(0);
});

it('returns to baseline after 30 popup cycles, including pending reconnects', async () => {
  jest.useFakeTimers({ doNotFake: ['queueMicrotask', 'nextTick'] });
  try {
    const { runtime, active, last } = fixture();
    const view = render(<Windows runtime={runtime} popup={null} />);
    await settle();
    type(0, '主窗草稿');
    const timers = jest.getTimerCount();
    for (let n = 0; n < 30; n++) {
      view.rerender(<Windows runtime={runtime} />);
      await settle();
      expect(active.size).toBe(2);
      if (n % 2 === 0) {
        act(() => last('task-A').disconnected({}));
        expect(jest.getTimerCount()).toBeGreaterThan(timers);
      }
      view.rerender(<Windows runtime={runtime} popup={null} />);
      expect(active.size).toBe(1);
      expect(jest.getTimerCount()).toBe(timers);
    }
    expect(input(0).value).toBe('主窗草稿');
    view.unmount();
    expect(active.size).toBe(0);
  } finally {
    jest.useRealTimers();
  }
});

it('switches tasks without reusing drafts or accepting stale projection frames', async () => {
  const { runtime, last } = fixture();
  const view = render(<Windows runtime={runtime} />);
  await settle();
  type(1, 'A 草稿');
  const old = last('task-A');
  view.rerender(
    <Windows
      runtime={runtime}
      popup={{ ...task, scope: 'task', taskId: 'B' }}
    />,
  );
  await settle();
  expect(input(1).value).toBe('');
  type(1, 'B 草稿');
  view.rerender(<Windows runtime={runtime} />);
  await settle();
  act(() =>
    old.event({ sessionId: 'task-A', type: 'turn.completed', sequenceNum: 10 }),
  );
  expect(panel(1).queryByRole('listitem')).toBeNull();
  expect(input(1).value).toBe('A 草稿');
});
