import type { ChatTurn } from '../../types';
import { createChatSessionRuntime } from '../useChatSessionRuntime';
import type {
  ChatSessionClient,
  ChatSurfaceBinding,
  ChatTarget,
  ScopedSession,
} from '../types';

export const main: ChatSurfaceBinding = {
  workspaceId: 'ws',
  agentId: 'same',
  scope: 'resident',
};
export const task: ChatSurfaceBinding = {
  workspaceId: 'ws',
  agentId: 'same',
  scope: 'task',
  taskId: 'A',
};

export function turn(id: string): ChatTurn {
  return {
    turnId: id,
    userMessage: {
      id: id + '-in',
      text: id,
      timestamp: 1000,
      status: 'success',
    },
    assistant: {
      id: id + '-out',
      status: 'success',
      isStreaming: false,
      renderMode: 'structured',
      answerMarkdown: id + ' reply',
      timelineItems: [],
    },
  };
}

export function opened(
  target: ChatTarget,
  turns: ChatTurn[] = [],
  snapshotCursor = 0,
): ScopedSession<ChatTurn> {
  const sessionId = target.taskId ? 'task-' + target.taskId : 'main';
  return {
    sessionId,
    conversationId: sessionId,
    readOnly: false,
    scope: target.scope === 'task' ? 'TaskBound' : 'ResidentMain',
    snapshot: { conversationId: sessionId, snapshotCursor, turns },
  };
}

export function fixture() {
  type Client = ChatSessionClient<ChatTurn>;
  const active = new Set<Parameters<Client['subscribe']>[2]>();
  const client = {
    ensureScoped: jest.fn<
      ReturnType<Client['ensureScoped']>,
      Parameters<Client['ensureScoped']>
    >(async (target) => opened(target)),
    command: jest.fn<
      ReturnType<Client['command']>,
      Parameters<Client['command']>
    >(async () => {}),
    subscribe: jest.fn<
      ReturnType<Client['subscribe']>,
      Parameters<Client['subscribe']>
    >((_id, _after, handlers) => {
      active.add(handlers);
      return () => active.delete(handlers);
    }),
    history: jest.fn<
      ReturnType<Client['history']>,
      Parameters<Client['history']>
    >(async () => ({ turns: [] })),
    project: jest.fn<
      ReturnType<Client['project']>,
      Parameters<Client['project']>
    >((turns, frame) => [
      ...turns,
      turn(frame.sessionId + '-' + frame.sequenceNum),
    ]),
  };
  const streams = (id: string) =>
    client.subscribe.mock.calls.filter(([session]) => session === id);
  const last = (id: string) => streams(id).at(-1)![2];
  return {
    client,
    active,
    streams,
    last,
    runtime: createChatSessionRuntime('me', client),
  };
}
