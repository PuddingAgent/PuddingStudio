import { TaskPictureGroup } from '@/components/tasks/TaskPicture';
import React, { useLayoutEffect, useRef } from 'react';
import type {
  TaskPipelineNodeRunRecord as Node,
  TaskPipelineRunRecord as Run,
} from '@/services/platform/pipelineTypes';
import { useChatStyles } from '../styles';
import { getAgentName } from '../utils/chatStateUtils';
import { ProfileAvatar } from '../components/ProfileAvatar';
import type { Studio } from './useStudioState';

const Markdown = process.env.NODE_ENV === 'test'
  ? require('../components/MarkdownBlock').default as typeof import('../components/MarkdownBlock').default
  : React.lazy(() => import('../components/MarkdownBlock'));
export function Body({
  text,
  workspaceId,
}: {
  text: string;
  workspaceId: string;
}) {
  const { styles } = useChatStyles();
  return (
    <React.Suspense fallback={<div className="ps-copy">{text}</div>}>
      <TaskPictureGroup>
        <Markdown markdownText={text} styles={styles} workspaceId={workspaceId} taskImages />
      </TaskPictureGroup>
    </React.Suspense>
  );
}
export function NodeConversation({
  run,
  node,
  studio,
  showReview = false,
}: {
  run: Run;
  node: Node;
  studio: Studio;
  showReview?: boolean;
}) {
  const log = useRef<HTMLDivElement>(null);
  const follow = useRef(true);
  const spec = run.definition?.nodes.find((n) => n.nodeId === node.nodeId);
  const owner = studio.agents.find((a) => a.agentId === spec?.targetAgentId);
  const name = owner
    ? getAgentName(owner)
    : spec?.agentProfile?.role || node.title;
  const messages = (node.messages || []).filter(
    (m) => m.nodeId === node.nodeId && m.runId === run.runId,
  );
  const replies = new Set(
    messages.filter((m) => m.role === 'assistant').map((m) => m.content),
  );
  const handoff = run.handoffs?.find((h) => h.fromNodeId === node.nodeId);
  const notes = [
    ...new Set([
      node.lastVerificationSummary,
      node.lastVerificationReason,
      handoff?.summaryMarkdown,
      handoff?.downstreamMessageMarkdown,
    ]),
  ].filter((v): v is string => !!v && !replies.has(v) && v !== node.lastReply);
  useLayoutEffect(() => {
    const el = log.current!;
    const sync = () => {
      if (follow.current) el.scrollTop = el.scrollHeight;
    };
    sync();
    if (typeof ResizeObserver === 'undefined') return;
    const observer = new ResizeObserver(sync);
    observer.observe(el.firstElementChild!);
    return () => observer.disconnect();
  }, []);
  return (
    <>
      {spec?.objective && <div className="ps-objective">{spec.objective}</div>}
      <div
        className="ps-log"
        role="log"
        aria-label={node.title + '的对话'}
        ref={log}
        onScroll={(e) => {
          const el = e.currentTarget;
          follow.current =
            el.scrollHeight - el.scrollTop - el.clientHeight < 48;
        }}
      >
        <div>
          {messages.map((m) => {
            const mine = m.role === 'user' || m.role === 'steering';
            const extra = !mine && m.role !== 'assistant';
            return (
              <article key={m.messageId} className={mine ? 'ps-mine' : ''}>
                {extra ? (
                  <details>
                    <summary>
                      {m.role === 'checker'
                        ? '检查记录'
                        : m.role === 'tool'
                          ? '工具结果'
                          : '执行记录'}
                    </summary>
                    <div className="ps-copy">{m.content}</div>
                  </details>
                ) : (
                  <>
                    <header>
                      {owner && !mine && (
                        <ProfileAvatar agent={owner} size={23} />
                      )}
                      {mine ? '我' : name}
                      <time>{new Date(m.createdAtUtc).toLocaleString()}</time>
                    </header>
                    {m.content && (
                      <div className="ps-bubble">
                        <Body text={m.content} workspaceId={run.workspaceId} />
                      </div>
                    )}
                  </>
                )}
                {m.toolCallsJson && m.toolCallsJson !== '[]' && (
                  <details>
                    <summary>工具调用</summary>
                    <pre>{m.toolCallsJson}</pre>
                  </details>
                )}
              </article>
            );
          })}
          {node.lastReply && !replies.has(node.lastReply) && (
            <article>
              <header>{name}</header>
              <div className="ps-bubble">
                <Body text={node.lastReply} workspaceId={run.workspaceId} />
              </div>
            </article>
          )}
          {!!notes.length && (
            <details open={showReview}>
              <summary>检查与交接记录</summary>
              {notes.map((text) => (
                <Body key={text} text={text} workspaceId={run.workspaceId} />
              ))}
            </details>
          )}
          {!!handoff?.changedFiles?.length && (
            <details>
              <summary>变更文件 · {handoff.changedFiles.length}</summary>
              <pre>{handoff.changedFiles.join('\n')}</pre>
            </details>
          )}
          {!messages.length &&
            !node.lastReply &&
            !notes.length &&
            !node.lastQuestionForHuman && (
              <span className="ps-hint">
                这个节点还没有对话。可在上方选择其他节点或刷新进度。
              </span>
            )}
        </div>
      </div>
      {node.lastQuestionForHuman &&
        !replies.has(node.lastQuestionForHuman) &&
        node.lastReply !== node.lastQuestionForHuman && (
          <div className="ps-question">
            <Body
              text={node.lastQuestionForHuman}
              workspaceId={run.workspaceId}
            />
          </div>
        )}
    </>
  );
}
