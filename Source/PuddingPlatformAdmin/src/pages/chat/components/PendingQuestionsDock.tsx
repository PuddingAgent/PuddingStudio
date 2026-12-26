import React, { useCallback, useEffect, useRef, useState } from 'react';
import {
  listMyAgentQuestions,
  type AgentQuestionDto,
} from '@/services/mobileApi';
import { AskUserQuestionCard } from '@/components/attention/AskUserQuestionCard';
import { attentionCenter } from '@/utils/attentionCenter';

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
  const baselineInitRef = useRef(false);

  const loadQuestions = useCallback(async () => {
    if (!workspaceId || !enabled || process.env.NODE_ENV === 'test') return;
    try {
      const list = await listMyAgentQuestions({
        workspaceId,
        status: 'pending',
      });
      const pending = list.filter((item) => item.status === 'pending');

      if (!baselineInitRef.current) {
        baselineInitRef.current = true;
        attentionCenter.markBaselineKeys(
          pending.map((q) => `question:${q.questionId}`),
        );
      } else {
        for (const q of pending) {
          attentionCenter.notify({
            eventKey: `question:${q.questionId}`,
            priority: 'p0',
            workspaceId: q.workspaceId,
            sessionId: q.sessionId,
            pendingCount: pending.length,
            title: `${q.agentName || '智能体'} 询问了一个问题`,
            body: q.title,
          });
        }
      }

      setQuestions(pending);
    } catch {
      // 端点未就绪或网络抖动时静默
    }
  }, [workspaceId, enabled]);

  useEffect(() => {
    baselineInitRef.current = false;
    setQuestions([]);
    if (!workspaceId || !enabled || process.env.NODE_ENV === 'test') return;

    void loadQuestions();
    const timer = window.setInterval(() => {
      void loadQuestions();
    }, QUESTIONS_POLL_INTERVAL_MS);
    return () => window.clearInterval(timer);
  }, [workspaceId, enabled, loadQuestions]);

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
              setQuestions((prev) => prev.filter((item) => item.questionId !== qId));
            }, 1800);
          }}
        />
      ))}
    </div>
  );
};

export default PendingQuestionsDock;
