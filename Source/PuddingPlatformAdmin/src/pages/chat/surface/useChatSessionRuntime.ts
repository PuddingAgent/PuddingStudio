import { useMemo, useSyncExternalStore } from 'react';
import { targetKey } from '../rules';
import {
  checkSession,
  createLiveSession,
  emptyDraft,
} from './session/liveSession';
import type {
  ChatActions,
  ChatDraft,
  ChatSession,
  ChatSessionClient,
  ChatSnapshot,
  ChatSurfaceBinding,
  ChatTarget,
  ScopedSession,
} from './types';

export type * from './types';
export { createSessionStream } from './session/sessionStream';

type Turn = { turnId: string };
type Pending<T> = {
  request: Promise<ScopedSession<T>>;
  controller: AbortController;
  waiters: Set<() => void>;
};

/** One pool per authenticated owner. Dispose the pool on logout, including retained drafts. */
export function createChatSessionRuntime<T extends Turn>(
  userId: string,
  client: ChatSessionClient<T>,
) {
  type Live = ReturnType<typeof createLiveSession<T>>;
  const opening = new Map<string, Pending<T>>();
  const sessions = new Map<string, { target: string; live: Live }>();
  const drafts = new Map<string, ChatDraft>();
  let disposed = false;

  function acquire(
    target: ChatTarget,
    ready: (live: Live) => void,
    failed: () => void,
  ) {
    const key = targetKey(userId, target);
    if (target.sessionId !== undefined && !target.sessionId.trim())
      throw new Error('Empty session id');
    // An explicit id is a server-side validation request. Never coalesce it with creation.
    const requestKey = JSON.stringify([key, target.sessionId]);
    let pending = opening.get(requestKey);
    if (!pending) {
      const controller = new AbortController();
      const request = client.ensureScoped(target, controller.signal);
      pending = { controller, request, waiters: new Set() };
      opening.set(requestKey, pending);
    }
    pending.waiters.add(failed);
    const entry = pending;
    let released = false;
    void entry.request
      .then((result) => {
        if (released || disposed) return;
        const sessionId = checkSession(target, result);
        const existing = sessions.get(sessionId);
        if (existing) {
          if (existing.target !== key)
            throw new Error('Conflicting session binding');
          if (result.readOnly) existing.live.restrict();
          ready(existing.live);
          return;
        }
        const live = createLiveSession(
          client,
          target,
          result,
          drafts.get(sessionId) ?? emptyDraft(),
          (draft) => {
            sessions.delete(sessionId);
            if (
              !disposed &&
              (draft.text || draft.skills.length || draft.images.length)
            )
              drafts.set(sessionId, draft);
          },
        );
        drafts.delete(sessionId);
        sessions.set(sessionId, { target: key, live });
        ready(live);
      })
      .catch(() => {
        if (!released && !disposed) failed();
      })
      .finally(() => {
        entry.waiters.delete(failed);
        if (opening.get(requestKey) === entry) opening.delete(requestKey);
      });
    return () => {
      released = true;
      entry.waiters.delete(failed);
      if (!entry.waiters.size && opening.get(requestKey) === entry) {
        opening.delete(requestKey);
        entry.controller.abort();
      }
    };
  }

  // A binding is per view. It starts no I/O during render, including abandoned React renders.
  function bind(binding: ChatSurfaceBinding) {
    const { readOnly, ...target } = binding;
    const initial: ChatSnapshot<T> = {
      status: 'opening',
      connectionState: 'idle',
      turns: [],
      readOnly: true,
      draft: emptyDraft(),
      sending: false,
      loadingOlder: false,
    };
    let live: Live | undefined;
    let state = initial;
    let notify: (() => void) | undefined;
    let release: (() => void) | undefined;
    let unlisten: (() => void) | undefined;
    const sync = () => {
      if (!live) return;
      const next = live.snapshot();
      state = readOnly
        ? { ...next, readOnly: true, draft: initial.draft }
        : next;
      notify?.();
    };
    const failed = () => {
      state = {
        ...initial,
        status: 'error',
        error: '无法打开会话，请检查权限后重试。',
      };
      notify?.();
    };
    function open() {
      if (disposed) return failed();
      try {
        release = acquire(
          target,
          (session) => {
            live = session;
            unlisten = session.listen(sync);
            sync();
          },
          failed,
        );
      } catch {
        failed();
      }
    }
    const actions: ChatActions = {
      appendText: (text) =>
        live?.changeDraft({
          text: state.draft.text ? state.draft.text + '\n' + text : text,
        }),
      changeDraft: (patch) => live?.changeDraft(patch),
      sendMessage: async () =>
        live?.execute({ kind: 'send', draft: state.draft }) ?? false,
      steerMessage: async (turnId, text) =>
        live?.execute({ kind: 'steer', turnId, text }) ?? false,
      cancelTurn: async (turnId) =>
        live?.execute({ kind: 'cancel', turnId }) ?? false,
      async decideApproval(request) {
        if (!(await live?.execute({ kind: 'approval', request })))
          throw new Error('审批提交失败');
      },
      async decidePlan(request) {
        if (!(await live?.execute({ kind: 'plan', request })))
          throw new Error('计划提交失败');
      },
    };
    return {
      subscribe(listener: () => void) {
        notify = listener;
        open();
        return () => {
          notify = undefined;
          release?.();
          unlisten?.();
          unlisten = undefined;
          live = undefined;
          state = initial;
        };
      },
      snapshot: () => state,
      get actions() {
        return state.readOnly ? undefined : actions;
      },
      async loadOlderHistory() {
        await live?.loadOlderHistory();
      },
      retry() {
        if (!notify || state.status !== 'error') return;
        release?.();
        state = initial;
        notify();
        open();
      },
    };
  }

  return {
    bind,
    dispose() {
      disposed = true;
      opening.forEach((entry) => {
        entry.controller.abort();
        entry.waiters.forEach((failed) => {
          failed();
        });
      });
      opening.clear();
      sessions.forEach(({ live }) => {
        live.revoke();
      });
      sessions.clear();
      drafts.clear();
    },
  };
}

export type ChatRuntime<T extends Turn> = ReturnType<
  typeof createChatSessionRuntime<T>
>;

export function useChatSessionRuntime<T extends Turn>(
  runtime: ChatRuntime<T>,
  binding: ChatSurfaceBinding,
): ChatSession<T> {
  const { workspaceId, agentId, scope, taskId, sessionId, readOnly } = binding;
  const view = useMemo(
    () => runtime.bind(binding),
    [runtime, workspaceId, agentId, scope, taskId, sessionId, readOnly],
  );
  const state = useSyncExternalStore(
    view.subscribe,
    view.snapshot,
    view.snapshot,
  );
  return {
    ...state,
    actions: view.actions,
    loadOlderHistory: view.loadOlderHistory,
    retry: view.retry,
  };
}
