import React, { useRef } from 'react';
import type { SurfaceSlotProps } from '../surface/EmbeddedChatSurface';
import type { ChatTurn } from '../types';
import { buildUiSubmission } from '../panel/submission';
import { UiSubmissionProvider } from '../uiSubmission/UiSubmissionContext';
import { CompactionRetryContext } from './CompactionCard';
import MessageList from './MessageList';

const formatTime = (timestamp: number) =>
  new Date(timestamp).toLocaleTimeString([], {
    hour: '2-digit',
    minute: '2-digit',
  });

/** Host adapter. Every mounted list owns its viewport and preview, never its own stream. */
export function SurfaceMessageList({
  session,
  binding,
  retryCompaction,
  expandMessage,
}: SurfaceSlotProps<ChatTurn> & {
  retryCompaction?: (sessionId: string) => Promise<void>;
  expandMessage?: (sessionId: string, messageId: string) => void;
}) {
  const list = useRef<HTMLDivElement>(null);
  const end = useRef<HTMLDivElement>(null);
  const { actions, sessionId } = session;
  if (!sessionId) return null;
  return (
    <UiSubmissionProvider
      onSubmit={
        actions && ((payload) => actions.appendText(buildUiSubmission(payload)))
      }
    >
      <CompactionRetryContext.Provider
        value={actions && retryCompaction && (() => retryCompaction(sessionId))}
      >
        <MessageList
          turns={session.turns}
          workspaceId={binding.workspaceId}
          agentId={binding.agentId}
          sessionId={session.sessionId}
          onDecideApproval={session.actions?.decideApproval}
          onDecidePlan={session.actions?.decidePlan}
          historyLoading={session.status === 'opening'}
          loadingMore={session.loadingOlder}
          hasMoreMessages={Boolean(session.older)}
          onLoadMore={session.loadOlderHistory}
          messageListRef={list}
          listEndRef={end}
          formatTime={formatTime}
          error={null}
          onSuggestionClick={actions?.appendText}
          onExpandMessage={
            expandMessage ? (id) => expandMessage(sessionId, id) : null
          }
        />
      </CompactionRetryContext.Provider>
    </UiSubmissionProvider>
  );
}
