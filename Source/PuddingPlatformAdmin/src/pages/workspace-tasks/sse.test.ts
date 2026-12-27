import { TextDecoder, TextEncoder } from 'util';
import { ReadableStream } from 'stream/web';
import { parseSseChunk, watchTasks, watchWorkbench } from './api';
import type { TaskEventWatchEvent } from './types';

// jest-environment-jsdom 不暴露 Node 的 TextEncoder/TextDecoder/ReadableStream
Object.assign(globalThis, {
  TextEncoder,
  TextDecoder,
  ReadableStream,
});

describe('parseSseChunk（SSE 帧解析）', () => {
  it('解析跨 chunk 拆分的 task.event 帧并忽略心跳注释', () => {
    const first = parseSseChunk(
      '',
      ': ping\n\nid: 7\nevent: task.event\ndata: {"taskId":"t1","event',
    );
    expect(first.frames).toEqual([]);

    const second = parseSseChunk(
      first.remainder,
      'Type":"task.updated","sequence":7}\n\n',
    );
    expect(second.remainder).toBe('');
    expect(second.frames).toEqual([
      expect.objectContaining({
        id: '7',
        event: 'task.event',
        data: expect.objectContaining({ taskId: 't1', sequence: 7 }),
      }),
    ]);
  });

  it('孤立坏 JSON 帧不丢弃后续已提交帧', () => {
    const parsed = parseSseChunk(
      '',
      'event: task.event\ndata: {nope}\n\nid: 8\nevent: task.event\ndata: {"taskId":"t2","eventType":"task.created","sequence":8}\n\n',
    );
    expect(parsed.frames).toHaveLength(1);
    expect(parsed.frames[0]).toEqual(
      expect.objectContaining({ id: '8', event: 'task.event' }),
    );
  });
});

describe('watchTasks（SSE Cursor Watch）', () => {
  const originalFetch = globalThis.fetch;
  let fetchMock: jest.Mock;

  function sseResponse(chunks: string[]) {
    const encoder = new TextEncoder();
    let index = 0;
    const stream = new ReadableStream<Uint8Array>({
      pull(controller) {
        if (index < chunks.length) {
          controller.enqueue(encoder.encode(chunks[index]));
          index += 1;
        } else {
          controller.close();
        }
      },
    });
    return { ok: true, status: 200, body: stream } as unknown as Response;
  }

  const frame = (id: number, sequence: number): string =>
    `id: ${id}\nevent: task.event\ndata: ${JSON.stringify({
      taskId: 't1',
      workspaceId: 'default',
      sequence,
      eventType: 'task.updated',
      createdAtUtc: '2026-08-16T00:00:00Z',
    } satisfies TaskEventWatchEvent)}\n\n`;

  beforeEach(() => {
    fetchMock = jest.fn();
    globalThis.fetch = fetchMock as unknown as typeof fetch;
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
  });

  it('依赖变化与工作区就绪集合变化都触发刷新，并按事件编号去重', async () => {
    const names = ['task.dependencies.updated', 'task.dag.frontier_changed'];
    const controller = new AbortController();
    const received: string[] = [];
    fetchMock.mockResolvedValueOnce(sseResponse([0, 0, 1].map(i =>
      'id: ' + (i + 1) + '\nevent: ' + names[i] + '\ndata: ' + JSON.stringify({
        workspaceId: 'default', ...(i === 0 ? { taskId: 't' } : {}),
      }) + '\n\n')));
    await watchWorkbench({
      workspaceId: 'default', afterId: 0, signal: controller.signal,
      onCursor: id => { if (id === '2') controller.abort(); },
      onCountsChanged: jest.fn(), onEvent: event => { received.push(event.eventType); },
    });
    expect(received).toEqual(names);
  });

  it('消费阶段、清单、裁决、团队和无单卡序号的工作区节流事件', async () => {
    const names = ['task.stage.updated','task.stage.checklist_updated','task.stage.delivered',
      'task.stage.verdict','task.stage.rolled_back','task.crew.slot_changed','workspace.throttling.updated'];
    const controller = new AbortController();
    const received: string[] = [];
    fetchMock.mockResolvedValueOnce(sseResponse(names.map((type, i) =>
      'id: ' + (i + 1) + '\nevent: ' + type + '\ndata: ' + JSON.stringify({
        workspaceId: 'default', ...(i < 6 ? {taskId:'t',sequence:i+1} : {}),
      }) + '\n\n')));
    const onCountsChanged = jest.fn();
    await watchWorkbench({
      workspaceId: 'default', afterId: 0, signal: controller.signal,
      onCursor: id => { if (id === '7') controller.abort(); },
      onCountsChanged,
      onEvent: event => { received.push(event.eventType); },
    });
    expect(received).toEqual(names.slice(0, 6));
    expect(onCountsChanged).toHaveBeenCalledTimes(7);
  });

  it('丢弃全局 id <= cursor 的迟到事件（幂等）', async () => {
    const received: TaskEventWatchEvent[] = [];
    const controller = new AbortController();
    fetchMock
      .mockResolvedValueOnce(sseResponse([frame(5, 5), frame(3, 3), frame(6, 6)]))
      .mockResolvedValueOnce(
        ({ ok: false, status: 500, body: null }) as unknown as Response,
      );

    await watchTasks({
      workspaceId: 'default',
      afterId: 0,
      signal: controller.signal,
      onEvent: (event) => {
        received.push(event);
        if (event.sequence >= 6) controller.abort();
      },
    });

    expect(received.map((e) => e.sequence)).toEqual([5, 6]);
  });

  it('跨卡 A 的 12 后接收 B 的 1，断线只按全局 id 续传并去重', async () => {
    const controller = new AbortController();
    const received: TaskEventWatchEvent[] = [];
    const b = 'id: 102\nevent: task.created\ndata: ' + JSON.stringify({
      Id: 102, TaskId: 'B', WorkspaceId: 'default', Sequence: 1,
      EventType: 'task.created', CreatedAtUtc: '2026-08-16T00:01:00Z',
    }) + '\n\n';
    fetchMock
      .mockResolvedValueOnce(sseResponse([frame(99, 12), b]))
      .mockResolvedValueOnce(sseResponse([b, frame(103, 13)]))
      .mockImplementation(() => { controller.abort(); });
    await watchTasks({
      workspaceId: 'default',
      afterId: 0,
      signal: controller.signal,
      onEvent: (event) => {
        received.push(event);
        if (event.sequence === 13) controller.abort();
      },
    });
    expect(received.map(e => [e.taskId, e.sequence])).toEqual([
      ['t1', 12], ['B', 1], ['t1', 13],
    ]);
    expect(fetchMock).toHaveBeenNthCalledWith(2,
      '/api/workspaces/default/tasks/watch?afterId=102&eventsOnly=true',
      expect.objectContaining({
        headers: expect.objectContaining({ 'Last-Event-ID': '102' }),
      }),
    );
  });

  it('按原始十进制全局 Id 精确续传，快照、无游标和异工作区帧不推进游标', async () => {
    const controller = new AbortController();
    const start = '9007199254740992';
    const next = '9007199254740993';
    const received: string[] = [];
    fetchMock.mockResolvedValueOnce(sseResponse([
      'event: task.snapshot\ndata: []\n\n',
      frame(1, 9).replace('id: 1\n', ''),
      frame(1, 8).replace('id: 1', 'id: 9007199254740994').replace('default', 'other'),
      frame(1, 1).replace('id: 1', 'id: ' + next),
    ])).mockImplementation(() => { controller.abort(); });
    await watchTasks({
      workspaceId: 'default',
      afterId: start,
      signal: controller.signal,
      onEvent: (_, id) => { received.push(id); controller.abort(); },
    });
    expect(received).toEqual([next]);
    expect(fetchMock).toHaveBeenCalledWith('/api/workspaces/default/tasks/watch?afterId=' + start + '&eventsOnly=true',
      expect.objectContaining({ headers: expect.objectContaining({ 'Last-Event-ID': start }) }));
  });

  it('携带 Last-Event-ID 与 afterId 游标请求', async () => {
    const controller = new AbortController();
    fetchMock
      .mockResolvedValueOnce(sseResponse([frame(9, 9)]))
      .mockResolvedValueOnce(
        ({ ok: false, status: 500, body: null }) as unknown as Response,
      );

    await watchTasks({
      workspaceId: 'default',
      afterId: 8,
      signal: controller.signal,
      onEvent: (event) => {
        if (event.sequence >= 9) controller.abort();
      },
    });

    expect(fetchMock).toHaveBeenCalledWith(
      '/api/workspaces/default/tasks/watch?afterId=8&eventsOnly=true',
      expect.objectContaining({
        headers: expect.objectContaining({ 'Last-Event-ID': '8' }),
      }),
    );
  });
});
