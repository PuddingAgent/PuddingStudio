// ── subscribeSessionEvents 404/error 回调单测 ──────────────────────
// 锁定 SSE 连接遇到 HTTP 错误时通过 onError 通知调用方的行为。

import { TextDecoder } from 'node:util';
import { createSseClient } from '@/pages/chat/transport/sseClient';
import { recordPerfEvent } from '@/utils/perfEventRuntime';
import {
  projectConversationEventEnvelope,
  subscribeSessionEvents,
} from './api';

// Mock recordPerfEvent to avoid side effects
jest.mock('@/utils/perfEventRuntime', () => ({
  recordPerfEvent: jest.fn(),
}));

const flushPromises = () => new Promise<void>((resolve) => { setTimeout(resolve, 0); });

describe('subscribeSessionEvents error handling', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    jest.clearAllMocks();
    jest.restoreAllMocks();
  });

  function streamChunks(...chunks: string[]) {
    Object.assign(globalThis, { TextDecoder });
    const read = jest.fn();
    for (const chunk of chunks) {
      read.mockResolvedValueOnce({ value: Buffer.from(chunk) });
    }
    read.mockResolvedValueOnce({ done: true });
    const cancel = jest.fn().mockResolvedValue(undefined);
    global.fetch = jest.fn().mockResolvedValue({
      ok: true,
      status: 200,
      headers: { get: () => 'text/event-stream' },
      body: { getReader: () => ({ read, cancel }) },
    });
    return { cancel };
  }

  it.each(['throw', 'reject'])('stops the stream on handler %s and reports the original error', async (mode) => {
    const { cancel } = streamChunks('id: 23\ndata: {}\n\nid: 24\ndata: {}\n\n');
    const failure = new Error('projection failed');
    const onEvent = jest.fn(() => {
      if (mode === 'reject') return Promise.reject(failure);
      throw failure;
    });
    const onError = jest.fn();
    const onClose = jest.fn();
    subscribeSessionEvents('session-1', onEvent, undefined, { onError, onClose, afterSequence: 22 });
    await flushPromises();

    expect(onEvent).toHaveBeenCalledTimes(1);
    expect(onError).toHaveBeenCalledTimes(1);
    expect(onError).toHaveBeenCalledWith(failure);
    expect(onClose).not.toHaveBeenCalled();
    expect(cancel).toHaveBeenCalledTimes(1);
    expect(recordPerfEvent).not.toHaveBeenCalledWith('chat.sse.parseError', expect.anything());
  });

  it('keeps the transport cursor at the last successfully delivered frame', async () => {
    streamChunks('id: 23\ndata: {}\n\nid: 24\ndata: {}\n\nid: 25\ndata: {}\n\n');
    const onError = jest.fn();
    const onEvent = jest.fn(async (_event: unknown, sequence?: number) => {
      if (sequence === 24) throw new Error('consumer failed');
    });
    const client = createSseClient({ sessionId: 'session-1', afterSequence: 22, onEvent, onError });
    await flushPromises();

    expect(onError).toHaveBeenCalledTimes(1);
    expect(onEvent).toHaveBeenCalledTimes(2);
    expect(client.lastSequenceNum).toBe(23);
  });

  it('keeps reading after malformed JSON and delivers the next valid frame', async () => {
    streamChunks('id: 23\ndata: {\n\nid: 24\ndata: {"reply":"OK"}\n\n');
    const onEvent = jest.fn();
    const onError = jest.fn();
    const onClose = jest.fn();
    subscribeSessionEvents('session-1', onEvent, undefined, { onError, onClose });
    await flushPromises();

    expect(recordPerfEvent).toHaveBeenCalledWith('chat.sse.parseError', expect.objectContaining({ sseId: '23' }));
    expect(onEvent).toHaveBeenCalledTimes(1);
    expect(onEvent).toHaveBeenCalledWith(expect.objectContaining({ sequenceNum: 24 }));
    expect(onClose).toHaveBeenCalledTimes(1);
    expect(onError).not.toHaveBeenCalled();
  });

  it('reports split SSE heartbeat comments without projecting them or changing the cursor', async () => {
    streamChunks(': heart', 'beat\r\n\r\nid: 23\nevent: turn.completed\n', 'data: {"reply":"OK"}\n\n: heartbeat\n\n');
    const onHeartbeat = jest.fn();
    const onEvent = jest.fn();
    const onClose = jest.fn();
    subscribeSessionEvents('session-1', onEvent, undefined, {
      afterSequence: 22,
      onHeartbeat,
      onClose,
    });
    await flushPromises();

    expect(onHeartbeat).toHaveBeenCalledTimes(2);
    expect(onEvent).toHaveBeenCalledTimes(1);
    expect(onEvent).toHaveBeenCalledWith(
      expect.objectContaining({ type: 'turn.completed', sequenceNum: 23 }),
    );
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it('calls onError with httpStatus 404 when fetch returns 404', async () => {
    const onEvent = jest.fn();
    const onError = jest.fn();

    global.fetch = jest.fn().mockResolvedValue({
      ok: false,
      status: 404,
      body: null,
      headers: { get: () => null },
    });

    subscribeSessionEvents('session-1', onEvent, undefined, { onError });

    // flush microtask queue so fetch .then resolves
    await flushPromises();

    expect(onError).toHaveBeenCalledTimes(1);
    expect(onError.mock.calls[0][0]).toBeInstanceOf(Error);
    expect(onError.mock.calls[0][0].message).toContain('404');
    expect(onError.mock.calls[0][1]).toBe(404);
    expect(onEvent).not.toHaveBeenCalled();
  });

  it('calls onError with httpStatus 500 when fetch returns 500', async () => {
    const onEvent = jest.fn();
    const onError = jest.fn();

    global.fetch = jest.fn().mockResolvedValue({
      ok: false,
      status: 500,
      body: null,
      headers: { get: () => null },
    });

    subscribeSessionEvents('session-1', onEvent, undefined, { onError });

    await flushPromises();

    expect(onError).toHaveBeenCalledTimes(1);
    expect(onError.mock.calls[0][1]).toBe(500);
    expect(onEvent).not.toHaveBeenCalled();
  });

  it('does not call onEvent when response is not ok', async () => {
    const onEvent = jest.fn();
    const onError = jest.fn();

    global.fetch = jest.fn().mockResolvedValue({
      ok: false,
      status: 403,
      body: null,
      headers: { get: () => null },
    });

    subscribeSessionEvents('session-1', onEvent, undefined, { onError });

    await flushPromises();

    expect(onEvent).not.toHaveBeenCalled();
    expect(onError).toHaveBeenCalledTimes(1);
  });

  it('calls onError with httpStatus 410 when fetch returns 410 (frozen/archived)', async () => {
    const onEvent = jest.fn();
    const onError = jest.fn();

    global.fetch = jest.fn().mockResolvedValue({
      ok: false,
      status: 410,
      body: null,
      headers: { get: () => null },
    });

    subscribeSessionEvents('session-1', onEvent, undefined, { onError });

    await flushPromises();

    expect(onError).toHaveBeenCalledTimes(1);
    expect(onError.mock.calls[0][0]).toBeInstanceOf(Error);
    expect(onError.mock.calls[0][0].message).toContain('410');
    expect(onError.mock.calls[0][1]).toBe(410);
    expect(onEvent).not.toHaveBeenCalled();
  });

  it('surfaces the structured error code so callers can tell recoverable 410 from terminal 410', async () => {
    const onEvent = jest.fn();
    const onError = jest.fn();

    global.fetch = jest.fn().mockResolvedValue({
      ok: false,
      status: 410,
      body: null,
      headers: { get: () => null },
      json: async () => ({
        code: 'snapshot_required',
        minimumAvailableSequence: 51,
        snapshotUrl: '/api/conversations/session-1/bootstrap',
      }),
    });

    subscribeSessionEvents('session-1', onEvent, undefined, { onError });

    await flushPromises();

    expect(onError).toHaveBeenCalledTimes(1);
    expect(onError.mock.calls[0][1]).toBe(410);
    expect(onError.mock.calls[0][2]).toBe('snapshot_required');
  });

  it('leaves the code undefined when the error body is not JSON', async () => {
    const onEvent = jest.fn();
    const onError = jest.fn();

    global.fetch = jest.fn().mockResolvedValue({
      ok: false,
      status: 500,
      body: null,
      headers: { get: () => null },
      json: async () => {
        throw new Error('Unexpected token < in JSON');
      },
    });

    subscribeSessionEvents('session-1', onEvent, undefined, { onError });

    await flushPromises();

    // 解析失败不得改变错误分类：仍按状态码上报。
    expect(onError).toHaveBeenCalledTimes(1);
    expect(onError.mock.calls[0][1]).toBe(500);
    expect(onError.mock.calls[0][2]).toBeUndefined();
  });

    it('projects a canonical SSE envelope into the chat event shape', () => {
    expect(
      projectConversationEventEnvelope(
        {
          sequence: 23,
          turnId: 'turn-1',
          messageId: 'message-1',
          payload: { reply: 'OK' },
        },
        'turn.completed',
        23,
      ),
    ).toEqual(
      expect.objectContaining({
        // TR-01/CU-02：canonical 事件名直通，不再映射为 legacy done。
        type: 'turn.completed',
        sequenceNum: 23,
        turnId: 'turn-1',
        messageId: 'message-1',
        reply: 'OK',
      }),
    );
  });

  // S3（时效语义）：游标必须显式下发（含 0）。
  // 服务端对「无游标」只推实时帧（fail-safe），因此「显式 0 ＝ 有意全量回放」
  // 与「无游标 ＝ 客户端没有权威位置」必须在协议上可区分。
  it('sends an explicit Last-Event-ID when the cursor is 0', async () => {
    global.fetch = jest.fn().mockResolvedValue({
      ok: false,
      status: 404,
      body: null,
      headers: { get: () => null },
    });

    subscribeSessionEvents('session-1', jest.fn(), undefined, {
      afterSequence: 0,
    });
    await flushPromises();

    const [, init] = (global.fetch as jest.Mock).mock.calls[0];
    expect(init.headers['Last-Event-ID']).toBe('0');
  });

  it('omits Last-Event-ID when no cursor is provided', async () => {
    global.fetch = jest.fn().mockResolvedValue({
      ok: false,
      status: 404,
      body: null,
      headers: { get: () => null },
    });

    subscribeSessionEvents('session-1', jest.fn(), undefined, {});
    await flushPromises();

    const [, init] = (global.fetch as jest.Mock).mock.calls[0];
    expect(init.headers['Last-Event-ID']).toBeUndefined();
  });

  it('surfaces turn.failed errorMessage as message without legacy rename', () => {
    expect(
      projectConversationEventEnvelope(
        {
          sequence: 24,
          turnId: 'turn-2',
          payload: { errorMessage: 'boom', errorCode: 'E1' },
        },
        'turn.failed',
        24,
      ),
    ).toEqual(
      expect.objectContaining({
        type: 'turn.failed',
        message: 'boom',
        errorMessage: 'boom',
        errorCode: 'E1',
        sequenceNum: 24,
      }),
    );
  });
});
