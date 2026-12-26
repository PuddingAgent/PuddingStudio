import { act, renderHook } from '@testing-library/react';
import { useChatSessionRuntime } from './useChatSessionRuntime';
import { fixture, main, opened, task, turn } from './testing/fixture';
import type { ChatSurfaceBinding } from './types';

const settle = () => act(async () => {});

it('coalesces 20 identical opens, separates tasks, and validates explicit session ids independently', async () => {
  const { runtime, client, active } = fixture();
  const windows = Array.from({ length: 20 }, () =>
    renderHook(() => useChatSessionRuntime(runtime, task)),
  );
  const bad = renderHook(() =>
    useChatSessionRuntime(runtime, { ...task, sessionId: 'main' }),
  );
  const other = renderHook(() =>
    useChatSessionRuntime(runtime, { ...task, scope: 'task', taskId: 'B' }),
  );
  await settle();
  expect(client.ensureScoped).toHaveBeenCalledTimes(3);
  expect(client.ensureScoped.mock.calls[0][0]).toEqual(task);
  expect(bad.result.current.status).toBe('error');
  expect(bad.result.current.actions).toBeUndefined();
  expect(other.result.current.sessionId).toBe('task-B');
  expect(active.size).toBe(2);
  windows.forEach((view) => {
    view.unmount();
  });
  expect(active.size).toBe(1);
});

it('preserves an already-resolved approval conflict for the inline card', async () => {
  const { runtime, client } = fixture();
  const { result } = renderHook(() => useChatSessionRuntime(runtime, task));
  await settle();
  const conflict = {
    httpStatus: 409, code: 'already_resolved',
    response: { status: 409, data: { code: 'already_resolved', resolvedByClient: 'mobile_app' } },
  };
  client.command.mockRejectedValueOnce(conflict);
  await act(async () => {
    await expect(result.current.actions!.decideApproval({ approvalId: 'a', decision: 'deny' }))
      .rejects.toBe(conflict);
  });
});

it('aborts the last waiter and discards a late open after a switch', async () => {
  const { runtime, client, active } = fixture();
  let complete!: () => void;
  client.ensureScoped.mockImplementationOnce(
    () =>
      new Promise((done) => {
        complete = () => done(opened(task));
      }),
  );
  const { result, rerender } = renderHook(
    (binding: ChatSurfaceBinding) => useChatSessionRuntime(runtime, binding),
    { initialProps: task as ChatSurfaceBinding },
  );
  expect(result.current.actions).toBeUndefined();
  rerender(main);
  await settle();
  expect(client.ensureScoped.mock.calls[0][1].aborted).toBe(true);
  await act(async () => complete());
  expect(result.current.sessionId).toBe('main');
  expect(active.size).toBe(1);
  expect(client.subscribe).toHaveBeenCalledTimes(1);
});

it('replaces 90 with 83 after a stream 410, retains draft, then freezes with no retry', async () => {
  const { runtime, client, streams, last, active } = fixture();
  client.ensureScoped
    .mockResolvedValueOnce(opened(main, [turn('old')], 90))
    .mockResolvedValueOnce(opened(main, [turn('snapshot')], 83));
  const { result } = renderHook(() => useChatSessionRuntime(runtime, main));
  await settle();
  const actions = result.current.actions!;
  act(() => actions.changeDraft({ text: '保留' }));
  await act(async () =>
    last('main').disconnected({ httpStatus: 410, code: 'snapshot_required' }),
  );
  expect(streams('main').map((call) => call[1])).toEqual([90, 83]);
  expect(result.current.turns[0].turnId).toBe('snapshot');
  expect(client.ensureScoped.mock.calls[1][0].sessionId).toBe('main');
  act(() =>
    last('main').disconnected({ httpStatus: 410, code: 'conversation_frozen' }),
  );
  expect(result.current.draft.text).toBe('保留');
  expect(result.current.actions).toBeUndefined();
  expect(active.size).toBe(0);
  expect(await actions.sendMessage()).toBe(false);
  expect(await actions.cancelTurn('turn')).toBe(false);
  expect(await actions.steerMessage('turn', 'text')).toBe(false);
  await expect(
    actions.decideApproval({ approvalId: 'a', decision: 'deny' }),
  ).rejects.toThrow();
  await expect(
    actions.decidePlan({ planId: 'p', decision: 'manual', steps: [] }),
  ).rejects.toThrow();
  expect(client.command).not.toHaveBeenCalled();
});

it.each([
  401, 403, 404, 410,
])('stops without automatic reconnect on %s', async (httpStatus) => {
  const { runtime, client, last, active } = fixture();
  const { result } = renderHook(() => useChatSessionRuntime(runtime, task));
  await settle();
  act(() => result.current.actions!.changeDraft({ text: '未发送' }));
  act(() => last('task-A').disconnected({ httpStatus }));
  expect(active.size).toBe(0);
  expect(result.current.draft.text).toBe('未发送');
  expect(result.current.status).toBe('closed');
  expect(result.current.actions).toBeUndefined();
  expect(client.ensureScoped).toHaveBeenCalledTimes(1);
});

it('requires a valid snapshot cursor and retries only the intended binding', async () => {
  const { runtime, client } = fixture();
  client.ensureScoped.mockResolvedValueOnce(opened(main, [], NaN));
  const { result } = renderHook(() => useChatSessionRuntime(runtime, main));
  await settle();
  expect(client.subscribe).not.toHaveBeenCalled();
  expect(result.current.status).toBe('error');
  await act(async () => result.current.retry());
  expect(result.current.sessionId).toBe('main');
  expect(client.subscribe).toHaveBeenCalledTimes(1);
});

it('uses both pagination fields and preserves live frames, including overlapping turns', async () => {
  const { runtime, client, last } = fixture();
  const data = opened(task, [turn('one')]);
  const older = { beforeCreatedAt: 12, beforeMessageId: 'm' };
  data.snapshot.older = older;
  client.ensureScoped.mockResolvedValueOnce(data);
  client.history.mockResolvedValueOnce({ turns: [turn('old'), turn('one')] });
  const { result } = renderHook(() => useChatSessionRuntime(runtime, task));
  await settle();
  await act(async () => {
    const loaded = result.current.loadOlderHistory();
    last('task-A').event({
      sessionId: 'task-A',
      type: 'turn.completed',
      sequenceNum: 42,
    });
    await loaded;
  });
  expect(client.history).toHaveBeenCalledWith(
    'task-A',
    older,
    expect.anything(),
  );
  expect(result.current.turns.map((t) => t.turnId)).toEqual([
    'old',
    'one',
    'task-A-42',
  ]);
  expect(result.current.older).toBeUndefined();
});

it('removes cached data on logout and blocks old actions', async () => {
  const { runtime, client, active } = fixture();
  client.ensureScoped.mockResolvedValueOnce(opened(main, [turn('private')]));
  const { result } = renderHook(() => useChatSessionRuntime(runtime, main));
  await settle();
  const actions = result.current.actions!;
  act(() => actions.changeDraft({ text: 'private' }));
  act(() => runtime.dispose());
  expect(result.current.turns).toEqual([]);
  expect(result.current.draft.text).toBe('');
  expect(active.size).toBe(0);
  expect(await actions.steerMessage('id', 'text')).toBe(false);
  expect(client.command).not.toHaveBeenCalled();
});

it('does not expose a shared writable draft or actions through a read-only lease', async () => {
  const { runtime, active, client } = fixture();
  const writer = renderHook(() => useChatSessionRuntime(runtime, task));
  const reader = renderHook(() =>
    useChatSessionRuntime(runtime, { ...task, readOnly: true }),
  );
  await settle();
  act(() =>
    writer.result.current.actions!.changeDraft({
      text: '草稿',
      skills: ['计划'],
    }),
  );
  expect(active.size).toBe(1);
  expect(reader.result.current.actions).toBeUndefined();
  expect(reader.result.current.draft.text).toBe('');
  expect(reader.result.current.draft.skills).toEqual([]);
  await act(async () => {
    await writer.result.current.actions!.steerMessage('turn', '继续');
    await writer.result.current.actions!.cancelTurn('turn');
  });
  expect(
    client.command.mock.calls.map(([id, action]) => [id, action.kind]),
  ).toEqual([
    ['task-A', 'steer'],
    ['task-A', 'cancel'],
  ]);
});

it('fails closed on another session in a replacement snapshot', async () => {
  const { runtime, client, last, active } = fixture();
  client.ensureScoped
    .mockResolvedValueOnce(opened(main))
    .mockResolvedValueOnce(opened(task));
  const { result } = renderHook(() => useChatSessionRuntime(runtime, main));
  await settle();
  await act(async () =>
    last('main').disconnected({ httpStatus: 410, code: 'snapshot_required' }),
  );
  expect(active.size).toBe(0);
  expect(result.current.status).toBe('closed');
  expect(result.current.actions).toBeUndefined();
});

it('aborts open requests and clears the opening state on owner disposal', async () => {
  const { runtime, client } = fixture();
  client.ensureScoped.mockImplementation(() => new Promise(() => {}));
  const { result } = renderHook(() => useChatSessionRuntime(runtime, main));
  act(() => runtime.dispose());
  expect(client.ensureScoped.mock.calls[0][1].aborted).toBe(true);
  expect(result.current.status).toBe('error');
});

it('aborts in-flight history and commands when their last consumer unmounts', async () => {
  const { runtime, client } = fixture();
  const data = opened(task);
  data.snapshot.older = { beforeCreatedAt: 5, beforeMessageId: 'm' };
  client.ensureScoped.mockResolvedValueOnce(data);
  client.command.mockImplementation(() => new Promise(() => {}));
  client.history.mockImplementation(() => new Promise(() => {}));
  const { result, unmount } = renderHook(() =>
    useChatSessionRuntime(runtime, task),
  );
  await settle();
  act(() => {
    result.current.actions!.changeDraft({ text: '草稿' });
    void result.current.actions!.sendMessage();
    void result.current.loadOlderHistory();
  });
  unmount();
  expect(client.history.mock.calls[0][2].aborted).toBe(true);
  expect(client.command.mock.calls[0][2].aborted).toBe(true);
});

it('stops the live subscription when the server restricts a second view to history', async () => {
  const { runtime, client, active } = fixture();
  const writer = renderHook(() => useChatSessionRuntime(runtime, task));
  await settle();
  const stale = writer.result.current.actions!;
  expect(active.size).toBe(1);
  client.ensureScoped.mockResolvedValue({ ...opened(task), readOnly: true });
  renderHook(() =>
    useChatSessionRuntime(runtime, { ...task, sessionId: 'task-A' }),
  );
  await settle();
  expect(active.size).toBe(0);
  expect(writer.result.current.actions).toBeUndefined();
  expect(await stale.cancelTurn('turn')).toBe(false);
  expect(client.command).not.toHaveBeenCalled();
});

it('does not open a stream for a reclaimed history snapshot', async () => {
  const { runtime, client } = fixture();
  client.ensureScoped.mockResolvedValue({
    ...opened(task, [turn('past')]),
    readOnly: true,
  });
  const view = renderHook(() => useChatSessionRuntime(runtime, task));
  await settle();
  expect(view.result.current.turns[0].turnId).toBe('past');
  expect(client.subscribe).not.toHaveBeenCalled();
});
