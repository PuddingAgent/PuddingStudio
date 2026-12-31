import { TaskPictureGroup } from '@/components/tasks/TaskPicture';
import React, { useLayoutEffect, useRef, useState } from 'react';
import { Button, Typography } from 'antd';
import { listDirectory } from '../references/fileTreeApi';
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
function HandoffCard({ run, node, studio, handoff }: {
  run: Run;
  node: Node;
  studio: Studio;
  handoff: NonNullable<Run['handoffs']>[number];
}) {
  const [failedPath, retry] = useState('');
  const next = run.definition?.nodes.filter(n => handoff.toNodeIds?.includes(n.nodeId)).map(n => n.title);
  const checks = node.verifications?.find(v => v.loopIndex === handoff.loopCount)?.l1Results || [];
  const openFile = async (path: string) => {
    retry('');
    try {
      const { rootId } = await listDirectory(run.workspaceId, '', { limit: 1 });
      studio.gitNavigation.showFile({ workspaceId: run.workspaceId, rootId, path, mode: 'working-tree' });
      studio.close();
    } catch { retry(path); }
  };
  return (
    <section aria-label="交接卡" style={{ display: 'grid', gap: 8, padding: 14, overflowWrap: 'anywhere',
      background: 'var(--ant-color-fill-quaternary, rgba(120,130,150,.08))', borderRadius: 10 }}>
      <strong>交接卡 · {node.title}</strong>
      <b>目标完成度</b>
      <Body text={handoff.summaryMarkdown || node.lastReply || '尚未说明完成情况'} workspaceId={run.workspaceId} />
      <b>关键产物</b>
      {handoff.gitBranchName && <Typography.Text copyable>{handoff.gitBranchName}</Typography.Text>}
      {handoff.headCommitSha && <Typography.Text copyable>{handoff.headCommitSha}</Typography.Text>}
      {!!handoff.changedFiles?.length && <details>
        <summary>变更文件 · {handoff.changedFiles.length}（打开当前项目版本）</summary>
        {handoff.changedFiles.map(path => (
          <Button type="link" key={path} style={{ whiteSpace: 'normal', height: 'auto', textAlign: 'left' }}
            onClick={() => openFile(path)}>{path}</Button>
        ))}
        {failedPath && <Button onClick={() => openFile(failedPath)}>暂时无法打开，重试</Button>}
      </details>}
      {!handoff.gitBranchName && !handoff.headCommitSha && !handoff.changedFiles?.length &&
        <span>{handoff.diffSummary || '本次未附文件，详见交接说明。'}</span>}
      <b>验证实录</b>
      {node.lastVerificationSummary && <Body text={node.lastVerificationSummary} workspaceId={run.workspaceId} />}
      {checks.map(check => <span key={check.checkId}>{check.passed ? '通过' : '未通过'} · {check.summary}</span>)}
      {!checks.length && <span>{handoff.l1Passed ? '必需检查已通过' : '没有附带自动检查通过记录，请核对未覆盖项。'}</span>}
      <b>风险与下一步</b>
      <Body workspaceId={run.workspaceId} text={handoff.downstreamMessageMarkdown || node.lastQuestionForHuman ||
        (next?.length ? '请核对遗留风险，再交给' + next.join('、') + '。' : '请核对未覆盖项与遗留风险，再确认交付。')} />
    </section>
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
  const handoff = run.handoffs?.find(h => h.runId === run.runId && h.fromNodeId === node.nodeId && h.status !== 'superseded');
  const notes = [
    ...new Set([
      handoff ? undefined : node.lastVerificationSummary,
      handoff ? undefined : node.lastVerificationReason,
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
          {messages.filter(m => m.role !== 'assistant' || !handoff || m.content !== handoff.summaryMarkdown ||
            (m.toolCallsJson && m.toolCallsJson !== '[]')).map((m) => {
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
          {node.lastReply && node.lastReply !== handoff?.summaryMarkdown && !replies.has(node.lastReply) && (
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
          {handoff && <HandoffCard run={run} node={node} studio={studio} handoff={handoff} />}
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
