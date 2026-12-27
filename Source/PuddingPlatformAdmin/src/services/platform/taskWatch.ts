/**
 * workspace-tasks SSE Watch 客户端（TB-04 §5.3）
 *
 * 复用 orchestration 的 SSE 消费模板：parseSseChunk + Last-Event-ID 指数退避
 * 重连；HTTP 400/401/403/404/409 抛错不重连；全局 id <= cursor 的事件丢弃（幂等）。
 *
 * REST 的 13 个函数在 src/services/platform/api.ts（TB-04 §5.1）。
 */
import type { TaskEventWatchEvent } from '@/pages/workspace-tasks/types';

export interface ParsedTaskSseFrame {
  id?: string;
  event?: string;
  data: unknown;
}

/** 解析 SSE 分块，容忍跨 chunk 拆分与孤立坏帧（对齐 orchestration parseSseChunk） */
export function parseSseChunk(
  remainder: string,
  chunk: string,
): { frames: ParsedTaskSseFrame[]; remainder: string } {
  const normalized = `${remainder}${chunk}`.replace(/\r\n/g, '\n');
  const blocks = normalized.split('\n\n');
  const nextRemainder = blocks.pop() ?? '';
  const frames: ParsedTaskSseFrame[] = [];

  for (const block of blocks) {
    if (!block.trim() || block.startsWith(':')) continue;
    let id: string | undefined;
    let event: string | undefined;
    const dataLines: string[] = [];
    for (const line of block.split('\n')) {
      if (line.startsWith('id:')) id = line.slice(3).trimStart();
      else if (line.startsWith('event:')) event = line.slice(6).trimStart();
      else if (line.startsWith('data:'))
        dataLines.push(line.slice(5).trimStart());
    }
    if (dataLines.length === 0) continue;
    try {
      frames.push({ id, event, data: JSON.parse(dataLines.join('\n')) });
    } catch {
      // 孤立坏帧；后续已提交帧仍可消费。
    }
  }

  return { frames, remainder: nextRemainder };
}

const HTTP_NO_RECONNECT = new Set([400, 401, 403, 404, 409]);

class TaskWatchHttpError extends Error {
  constructor(
    message: string,
    readonly status: number,
  ) {
    super(message);
    this.name = 'TaskWatchHttpError';
  }
}

const waitForReconnect = (milliseconds: number, signal: AbortSignal) =>
  new Promise<void>((resolve) => {
    if (signal.aborted) {
      resolve();
      return;
    }
    const timer = window.setTimeout(() => {
      signal.removeEventListener('abort', handleAbort);
      resolve();
    }, milliseconds);
    const handleAbort = () => {
      window.clearTimeout(timer);
      resolve();
    };
    signal.addEventListener('abort', handleAbort, { once: true });
  });

export interface TaskWatchOptions {
  workspaceId: string;
  afterId: number | string;
  signal: AbortSignal;
  onEvent: (event: TaskEventWatchEvent, id: string) => void;
  onError?: (error: Error) => void;
}

function streamId(value: unknown) {
  if (typeof value === 'number' && !Number.isSafeInteger(value)) return;
  const text = String(value);
  if (!/^\d{1,19}$/.test(text)) return;
  const id = BigInt(text);
  return id <= BigInt('9223372036854775807') ? id : undefined;
}

// Watch writes System.Text.Json directly (PascalCase), unlike MVC's camelCase REST responses.
function watchEvent(data: unknown, name?: string) {
  if (!data || typeof data !== 'object' || Array.isArray(data)) return;
  const event = Object.fromEntries(Object.entries(data).map(([key, value]) =>
    [key.charAt(0).toLowerCase() + key.slice(1), value],
  ));
  event.eventType ??= name;
  // Workspace events have no task sequence. Deduplication still uses the stream id.
  if (event.eventType === 'workspace.throttling.updated' ||
      event.eventType === 'task.dependencies.updated' || event.eventType === 'task.dag.frontier_changed') {
    event.taskId ??= '';
    event.sequence ??= 0;
    return event as TaskEventWatchEvent & { id?: number };
  }
  if (typeof event.taskId !== 'string' || !event.taskId ||
      typeof event.eventType !== 'string' || !Number.isSafeInteger(event.sequence)) return;
  return event as TaskEventWatchEvent & { id?: number };
}

/** 订阅任务事件流，断线按 Last-Event-ID 追赶；终态不丢不重。 */
export async function watchTasks(options: TaskWatchOptions): Promise<void> {
  // Keep the SSE decimal string intact even above Number.MAX_SAFE_INTEGER.
  let cursor = streamId(options.afterId) ?? BigInt(0);
  let reconnectAttempt = 0;

  while (!options.signal.aborted) {
    try {
      const token = localStorage.getItem('pudding_token');
      const headers: Record<string, string> = {
        Accept: 'text/event-stream',
      };
      if (token) headers.Authorization = `Bearer ${token}`;
      if (cursor > BigInt(0)) headers['Last-Event-ID'] = String(cursor);
      const url = `/api/workspaces/${encodeURIComponent(
        options.workspaceId,
      )}/tasks/watch?afterId=${cursor}&eventsOnly=true`;
      const response = await fetch(url, {
        method: 'GET',
        headers,
        signal: options.signal,
      });
      if (!response.ok || !response.body) {
        throw new TaskWatchHttpError(
          `任务事件流请求失败：HTTP ${response.status}`,
          response.status,
        );
      }

      const reader = response.body.getReader();
      const decoder = new TextDecoder();
      let remainder = '';
      let receivedEvent = false;
      while (!options.signal.aborted) {
        const { done, value } = await reader.read();
        const decoded = value
          ? decoder.decode(value, { stream: !done })
          : decoder.decode();
        const parsed = parseSseChunk(remainder, decoded);
        remainder = parsed.remainder;
        for (const frame of parsed.frames) {
          if (options.signal.aborted) return;
          const event = watchEvent(frame.data, frame.event);
          if (!event || event.workspaceId !== options.workspaceId) continue;
          const id = streamId(frame.id ?? event.id);
          if (id === undefined || id <= cursor) continue;
          options.onEvent(event, String(id));
          cursor = id;
          receivedEvent = true;
        }
        if (done) break;
      }
      reconnectAttempt = receivedEvent ? 0 : reconnectAttempt + 1;
    } catch (error) {
      if (options.signal.aborted) return;
      const normalized =
        error instanceof Error ? error : new Error(String(error));
      options.onError?.(normalized);
      if (
        normalized instanceof TaskWatchHttpError &&
        HTTP_NO_RECONNECT.has(normalized.status)
      ) {
        throw normalized;
      }
      reconnectAttempt += 1;
    }

    const delay = Math.min(
      4000,
      1000 * 2 ** Math.min(Math.max(reconnectAttempt - 1, 0), 2),
    );
    await waitForReconnect(delay, options.signal);
  }
}
