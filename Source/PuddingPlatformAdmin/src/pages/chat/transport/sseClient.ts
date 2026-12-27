// ── P1: SSE Transport Client ──────────────────────────────────
// 封装 subscribeSessionEvents，管理 cursor 推进和事件分发。
// ───────────────────────────────────────────────────────────────

import { subscribeSessionEvents } from '@/services/platform/api';
import type { AdminChatStreamEvent } from '@/services/platform/api';
import { recordPerfEvent } from '@/utils/perfEventRuntime';

export interface SseClientOptions {
  sessionId: string;
  afterSequence?: number;
  generation?: number;
  onEvent: (event: AdminChatStreamEvent, sequenceNum?: number) => void;
  onError?: (error: Error, httpStatus?: number, code?: string) => void;
  signal?: AbortSignal;
}

export interface SseClientHandle {
  lastSequenceNum: number;
  abort: () => void;
}

export function createSseClient(options: SseClientOptions): SseClientHandle {
  const handle: SseClientHandle = {
    lastSequenceNum: options.afterSequence ?? 0,
    abort: () => {
      controller.abort();
    },
  };

  const controller = new AbortController();

  // Link external signal
  if (options.signal) {
    if (options.signal.aborted) {
      return handle;
    }
    options.signal.addEventListener('abort', () => controller.abort());
  }

  // 只记录已成功消费的消息，失败时可从上一条继续。
  const wrappedOnEvent = async (event: AdminChatStreamEvent) => {
    const seq = 'sequenceNum' in event && typeof event.sequenceNum === 'number'
      ? event.sequenceNum
      : undefined;
    await options.onEvent(event, seq);
    if (seq !== undefined && seq > handle.lastSequenceNum) {
      handle.lastSequenceNum = seq;
    }
  };

  subscribeSessionEvents(options.sessionId, wrappedOnEvent, controller.signal, {
    onError: (error, httpStatus, code) => {
      recordPerfEvent('chat.sseClient.error', {
        sessionId: options.sessionId,
        generation: options.generation,
        error: error.message,
        httpStatus,
        code,
      });
      options.onError?.(error, httpStatus, code);
    },
    afterSequence: options.afterSequence,
    generation: options.generation,
  });

  return handle;
}
