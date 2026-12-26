import {
  advanceSessionEventCursor,
  beginSessionEventCursorHydration,
  classifySessionFailure,
  createSessionEventCursorState,
  decideSessionEventStreamStart,
  isSequence,
  updateSessionCursor,
} from '../../rules';
import type {
  ChatCommand,
  ChatDraft,
  ChatSessionClient,
  ChatSnapshot,
  ChatTarget,
  ScopedSession,
  SessionFailure,
  SessionFrame,
} from '../types';

import { createSessionStream } from './sessionStream';

export const emptyDraft = (): ChatDraft => ({
  text: '',
  skills: [],
  images: [],
});

class InvalidBinding extends Error {}

export function checkSession<T>(target: ChatTarget, result: ScopedSession<T>) {
  const { sessionId, conversationId, snapshot, scope, readOnly } = result;
  if (
    !sessionId?.trim() ||
    !snapshot ||
    sessionId !== conversationId ||
    (target.sessionId !== undefined && sessionId !== target.sessionId) ||
    scope !== (target.scope === 'task' ? 'TaskBound' : 'ResidentMain') ||
    typeof readOnly !== 'boolean' ||
    snapshot.conversationId !== sessionId ||
    !isSequence(snapshot.snapshotCursor) ||
    !Array.isArray(snapshot.turns)
  )
    throw new InvalidBinding('Invalid scoped session');
  return sessionId;
}

export function createLiveSession<T extends { turnId: string }>(
  client: ChatSessionClient<T>,
  target: ChatTarget,
  initial: ScopedSession<T>,
  draft: ChatDraft,
  onRelease: (draft: ChatDraft) => void,
) {
  const { sessionId } = initial;
  const cursor = createSessionEventCursorState();
  const lifetime = new AbortController();
  const listeners = new Set<() => void>();
  let state: ChatSnapshot<T> = {
    sessionId,
    status: 'ready',
    connectionState: 'idle',
    readOnly: initial.readOnly,
    turns: [],
    draft,
    sending: false,
    loadingOlder: false,
  };
  const stream = createSessionStream<SessionFrame>();
  let backoff = 500;
  let page: AbortController | undefined;

  function publish(change: Partial<ChatSnapshot<T>>) {
    state = { ...state, ...change };
    listeners.forEach((notify) => {
      notify();
    });
  }

  function close(error?: string) {
    stream.stop();
    page?.abort();
    lifetime.abort();
    publish({
      status: 'closed',
      connectionState: 'idle',
      readOnly: true,
      loadingOlder: false,
      sending: false,
      error,
    });
  }

  function failure(
    source: 'stream' | 'page' | 'open' | 'command',
    error?: SessionFailure,
  ) {
    const reason = classifySessionFailure(
      source,
      error?.httpStatus,
      error?.code,
    );
    if (reason === 'retry' || reason === 'snapshot') return reason;
    close(
      {
        unauthorized: '登录已失效，请重新登录后重试。',
        forbidden: '当前没有访问权限，请向管理员申请后重试。',
        frozen: '会话已冻结，可查看已有消息。',
        gone: '会话已不可用，请重新选择会话。',
      }[reason],
    );
    return reason;
  }

  function applySnapshot(result: ScopedSession<T>) {
    page?.abort();
    page = undefined;
    const { turns, older, snapshotCursor } = result.snapshot;
    updateSessionCursor(cursor, {
      kind: 'snapshot',
      sessionId,
      sequence: snapshotCursor,
      replace: true,
    });
    publish({
      turns,
      older,
      readOnly: state.readOnly || result.readOnly,
      loadingOlder: false,
    });
    if (state.readOnly) {
      stream.stop();
      publish({ connectionState: 'idle' });
    } else connect();
  }

  async function refresh() {
    const request = { ...target, sessionId };
    beginSessionEventCursorHydration(cursor, sessionId);
    try {
      const result = await client.ensureScoped(request, lifetime.signal);
      if (lifetime.signal.aborted) return;
      checkSession(request, result);
      applySnapshot(result);
    } catch (error) {
      if (lifetime.signal.aborted) return;
      if (error instanceof InvalidBinding) {
        close('无法验证会话，请重新打开。');
        return;
      }
      if (failure('open', error as SessionFailure) === 'retry')
        reconnect(refresh);
    }
  }

  function reconnect(next: () => void) {
    publish({ connectionState: 'reconnecting' });
    stream.retry(backoff, next);
    backoff = Math.min(backoff * 2, 30000);
  }

  function connect() {
    if (lifetime.signal.aborted) return;
    const start = decideSessionEventStreamStart({ state: cursor, sessionId });
    if (start.kind !== 'open') return;
    const connected = stream.open(
      sessionId,
      start.afterSequence,
      client.subscribe.bind(client),
      {
        event(frame) {
          if (
            frame.sessionId !== sessionId ||
            !isSequence(frame.sequenceNum) ||
            frame.sequenceNum <= cursor.sequence
          )
            return;
          const turns = client.project(state.turns, frame);
          if (advanceSessionEventCursor(cursor, sessionId, frame.sequenceNum)) {
            backoff = 500;
            publish({ turns });
          }
        },
        disconnected(error) {
          const reason = failure('stream', error);
          if (reason === 'snapshot') {
            publish({ connectionState: 'reconnecting' });
            void refresh();
          }
          if (reason === 'retry') reconnect(connect);
        },
      },
    );
    if (connected) publish({ connectionState: 'connected' });
  }

  async function loadOlderHistory() {
    if (!state.older || page || lifetime.signal.aborted) return;
    const request = new AbortController();
    page = request;
    publish({ loadingOlder: true, error: undefined });
    try {
      const result = await client.history(
        sessionId,
        state.older,
        request.signal,
      );
      if (request.signal.aborted) return;
      const current = new Set(state.turns.map((turn) => turn.turnId));
      publish({
        turns: [
          ...result.turns.filter((turn) => !current.has(turn.turnId)),
          ...state.turns,
        ],
        older: result.older,
      });
    } catch (error) {
      if (
        !request.signal.aborted &&
        failure('page', error as SessionFailure) === 'retry'
      )
        publish({ error: '历史消息加载失败，请重试。' });
    } finally {
      if (page === request) {
        page = undefined;
        publish({ loadingOlder: false });
      }
    }
  }

  async function execute(action: ChatCommand) {
    if (state.readOnly || lifetime.signal.aborted) return false;
    const sending = action.kind === 'send';
    if (sending) {
      const { text, images, skills } = action.draft;
      if (state.sending || !(text.trim() || images.length || skills.length))
        return false;
    }
    publish({ sending: sending || state.sending, error: undefined });
    try {
      await client.command(sessionId, action, lifetime.signal);
      if (lifetime.signal.aborted) return false;
      if (action.kind === 'send' && action.draft === state.draft)
        publish({ draft: emptyDraft() });
      return true;
    } catch (error) {
      const rejected = error as SessionFailure;
      if (action.kind === 'approval' && rejected?.httpStatus === 409 && rejected.code === 'already_resolved')
        throw error; // ApprovalCard shows who resolved it instead of offering an invalid retry.
      if (
        !lifetime.signal.aborted &&
        failure('command', error as SessionFailure) === 'retry'
      )
        publish({ error: '提交失败，草稿已保留，请重试。' });
      return false;
    } finally {
      if (sending && !lifetime.signal.aborted) publish({ sending: false });
    }
  }

  applySnapshot(initial);
  return {
    snapshot: () => state,
    listen(notify: () => void) {
      listeners.add(notify);
      return () => {
        listeners.delete(notify);
        if (!listeners.size) {
          close();
          onRelease(state.draft);
        }
      };
    },
    revoke() {
      close('登录身份已切换，请重新打开会话。');
      publish({ turns: [], draft: emptyDraft(), older: undefined });
    },
    restrict() {
      if (!state.readOnly) {
        stream.stop();
        publish({ readOnly: true, connectionState: 'idle' });
      }
    },
    changeDraft(patch: Partial<ChatDraft>) {
      if (!state.readOnly) publish({ draft: { ...state.draft, ...patch } });
    },
    execute,
    loadOlderHistory,
  };
}
