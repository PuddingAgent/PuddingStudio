import {
  subscribeSessionEvents,
  type AdminChatStreamEvent,
} from '@/services/platform/api';
import type {
  SessionFailure,
  SessionFrame,
} from '../surface/useChatSessionRuntime';

/** One fetch per attempt. Only the surface runtime schedules another attempt. */
export function subscribeSurfaceEvents(
  sessionId: string,
  afterSequence: number,
  handlers: {
    event(frame: AdminChatStreamEvent): void;
    disconnected(error: SessionFailure): void;
    onOpen?(): void;
    onHeartbeat?(): void;
  },
) {
  const controller = new AbortController();
  try {
    subscribeSessionEvents(
      sessionId,
      (event) => {
        if (controller.signal.aborted) return;
        const frame = event as Record<string, unknown>;
        // Canonical conversationId is authoritative. A nested payload may itself
        // refer to a subagent's session, which is not the source conversation.
        const source = frame.conversationId ?? frame.sessionId;
        if (source != null && source !== sessionId) return;
        handlers.event(event);
      },
      controller.signal,
      {
        afterSequence,
        onOpen: () => {
          if (!controller.signal.aborted) handlers.onOpen?.();
        },
        onHeartbeat: () => {
          if (!controller.signal.aborted) handlers.onHeartbeat?.();
        },
        onClose: () => handlers.disconnected({}),
        onError: (_, httpStatus, code) =>
          handlers.disconnected({ httpStatus, code }),
      },
    );
  } catch (error) {
    controller.abort();
    throw error;
  }
  return () => controller.abort();
}

export function subscribeScopedFrames(
  id: string,
  after: number,
  handlers: {
    event(frame: SessionFrame): void;
    disconnected(error: SessionFailure): void;
  },
) {
  return subscribeSurfaceEvents(id, after, {
    disconnected: handlers.disconnected,
    event(frame) {
      const { conversationId, sequenceNum } = frame as Record<string, unknown>;
      if (conversationId === id && typeof sequenceNum === 'number')
        handlers.event({ ...frame, sessionId: id, sequenceNum });
    },
  });
}
