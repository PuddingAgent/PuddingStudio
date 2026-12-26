import type { ScopedSessionKey } from '../rules';

export type ChatSurfaceVariant = 'full' | 'modal' | 'drawer' | 'embedded';
export type ChatTarget = ScopedSessionKey & { sessionId?: string };
export type ChatSurfaceBinding = ChatTarget & { readOnly?: boolean };

export interface ChatDraft {
  text: string;
  skills: readonly string[];
  images: readonly File[];
}
export type Approval = {
  approvalId: string;
  decision:
    | 'allow_once'
    | 'always_allow'
    | 'deny'
    | 'approve'
    | 'approve_lease'
    | 'reject';
  reason?: string;
  comment?: string;
  leaseMinutes?: 15 | 30 | 60;
  leaseScope?: 'agent_workspace_tool' | 'current_task';
  suggestAutoRule?: boolean;
  idempotencyKey?: string;
};
export type Plan = {
  planId: string;
  decision: 'approve_and_build' | 'manual' | 'keep_planning';
  steps: { id: string; title: string; description?: string }[];
};
export type ChatCommand =
  | { kind: 'send'; draft: ChatDraft }
  | { kind: 'steer'; turnId: string; text: string }
  | { kind: 'cancel'; turnId: string }
  | { kind: 'approval'; request: Approval }
  | { kind: 'plan'; request: Plan };

export interface SessionFrame {
  sessionId: string;
  sequenceNum: number;
  type: string;
  [field: string]: unknown;
}
export type HistoryCursor = {
  beforeCreatedAt: number;
  beforeMessageId: string;
};
export type ChatPage<T> = { turns: T[]; older?: HistoryCursor };

// Adapter projects the CH-1 snapshot into the same turn model consumed by MessageList.
// The authenticated owner never appears in the ensure-scoped body.
export interface ScopedSession<T> {
  sessionId: string;
  conversationId: string;
  scope: 'ResidentMain' | 'TaskBound';
  readOnly: boolean;
  snapshot: ChatPage<T> & { conversationId: string; snapshotCursor: number };
}
export interface SessionFailure {
  httpStatus?: number;
  code?: string;
}
export interface ChatSessionClient<T> {
  ensureScoped(
    target: ChatTarget,
    signal: AbortSignal,
  ): Promise<ScopedSession<T>>;
  subscribe(
    sessionId: string,
    afterSequence: number,
    handlers: {
      event(frame: SessionFrame): void;
      disconnected(error: SessionFailure): void;
    },
  ): () => void;
  /** Immutable reducer. All protocol fields, including tool and form data, survive the boundary. */
  project(turns: T[], event: SessionFrame): T[];
  history(
    sessionId: string,
    before: HistoryCursor,
    signal: AbortSignal,
  ): Promise<ChatPage<T>>;
  command(
    sessionId: string,
    action: ChatCommand,
    signal: AbortSignal,
  ): Promise<void>;
}

export interface ChatSnapshot<T> extends ChatPage<T> {
  sessionId?: string;
  status: 'opening' | 'ready' | 'error' | 'closed';
  connectionState: 'idle' | 'connected' | 'reconnecting';
  readOnly: boolean;
  draft: ChatDraft;
  sending: boolean;
  loadingOlder: boolean;
  error?: string;
}

export interface ChatActions {
  appendText(text: string): void;
  changeDraft(patch: Partial<ChatDraft>): void;
  sendMessage(): Promise<boolean>;
  steerMessage(turnId: string, text: string): Promise<boolean>;
  cancelTurn(turnId: string): Promise<boolean>;
  decideApproval(request: Approval): Promise<void>;
  decidePlan(request: Plan): Promise<void>;
}

export interface ChatSession<T> extends ChatSnapshot<T> {
  actions?: ChatActions;
  loadOlderHistory(): Promise<void>;
  retry(): void;
}
