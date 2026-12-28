import React, { useEffect, useState } from 'react';
import { AskUserQuestionCard } from '@/components/attention/AskUserQuestionCard';
import { type AgentQuestionDto, getAttentionInbox } from '@/services/mobileApi';
import { createInboxObserver } from '../hooks/workspaceAttention';

const QUESTIONS_POLL_INTERVAL_MS = 12_000;

export interface PendingQuestionsDockProps {
  workspaceId?: string;
  sessionId?: string | null;
  enabled?: boolean;
}

const PendingQuestionsDock: React.FC<PendingQuestionsDockProps> = ({
  workspaceId,
  sessionId,
  enabled = true,
}) => {
  const [questions, setQuestions] = useState<AgentQuestionDto[]>([]);

  useEffect(() => {
    setQuestions([]);
    if (!workspaceId || !enabled || process.env.NODE_ENV === 'test') return;
    const observe = createInboxObserver(workspaceId);
    let active = true;
    let timer: number;
    const poll = async () => {
      try {
        const inbox = await getAttentionInbox({ workspaceId });
        if (!active) return;
        observe(inbox);
        setQuestions(
          inbox.questions.filter((item) => item.status === 'pending'),
        );
      } catch {
        // Keep the last successful snapshot on transient failures.
      } finally {
        if (active) timer = window.setTimeout(poll, QUESTIONS_POLL_INTERVAL_MS);
      }
    };
    void poll();
    return () => {
      active = false;
      window.clearTimeout(timer);
    };
  }, [workspaceId, enabled]);

  // 优先展示当前会话或无 sessionId 绑定的待回答问题
  const visibleQuestions = questions.filter(
    (q) => !sessionId || !q.sessionId || q.sessionId === sessionId,
  );

  if (visibleQuestions.length === 0) return null;

  return (
    <div
      data-testid="pending-questions-dock"
      style={{
        width: '100%',
        maxWidth: 'var(--ps-reading, 1100px)',
        margin: '0 auto 8px',
        padding: '0 16px',
        boxSizing: 'border-box',
      }}
    >
      {visibleQuestions.map((question) => (
        <AskUserQuestionCard
          key={question.questionId}
          question={question}
          compact
          onAnswered={(qId) => {
            window.setTimeout(() => {
              setQuestions((prev) =>
                prev.filter((item) => item.questionId !== qId),
              );
            }, 1800);
          }}
        />
      ))}
    </div>
  );
};

export default PendingQuestionsDock;
