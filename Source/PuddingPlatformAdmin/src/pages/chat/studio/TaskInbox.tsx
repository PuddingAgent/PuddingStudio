import { ConfirmationCard, Decision, DecisionSections } from '@/components/tasks/ConfirmationCard';
import { taskPosts } from '@/components/tasks/taskPosts';
import { useDelivery } from '@/components/tasks/useDelivery';
import { confirmation } from '@/taskPresentation';
import { normalizeNodeStatus } from '@/services/platform/taskStatus';
import { finished } from './runState';
import React, { useState } from 'react';
import { Alert, Button, Spin } from 'antd';
import { decideSessionApproval } from '@/services/platform/api';
import { getAgentName } from '../utils/chatStateUtils';
import type { Studio } from './useStudioState';
import type { InboxRequest, InboxRow, useTaskInbox } from './useTaskInbox';

export const inboxActions = {
  stage: '审阅阶段交付',
  start: '去审批', handoff: '去审批', tool: '去审批', approval: '查看请求',
  reply: '回复问题', decision: '查看异常', accept: '查看交付', gap: '查看验收缺口',
};

export function who(studio: Studio, req: InboxRequest) {
  const agent = studio.agents.find((a) => a.agentId === req.agentId);
  if (agent) return getAgentName(agent);
  return req.agentId || (req.runId ? '工作流' : req.kind === 'accept' || req.kind === 'gap' ? '验收检查' : '执行者待确认');
}

export function openRequest(studio: Studio, row: Pick<InboxRow, 'taskId' | 'title' | 'version'>, req: InboxRequest) {
  const delivery = req.kind === 'stage' || req.kind === 'accept' || req.kind === 'gap' || (req.kind === 'approval' && !!req.requestId);
  const runId = delivery ? undefined : req.runId;
  const section = delivery ? '交付物'
    : req.kind === 'reply' ? (runId ? '任务概述' : '讨论')
    : req.kind === 'approval' ? '讨论' : '执行记录';
  studio.tabs.activate({
    kind: 'detail', taskId: row.taskId, title: row.title,
    runId, nodeId: delivery ? undefined : req.nodeId,
    inboxTarget: { ...req, runId, version: row.version, workspace: studio.workspaceId },
    section,
  });
}

export function TaskInbox({ studio, inbox }: { studio: Studio; inbox: ReturnType<typeof useTaskInbox> }) {
  const open = (row: InboxRow, req: InboxRequest) => openRequest(studio, row, req);
  return (
    <>
      {inbox.failed && (
        <Alert type="warning" message="待处理事项未能完整同步，请刷新核对。"
          action={<Button onClick={inbox.retry}>重试</Button>} />
      )}
      {!inbox.complete && !inbox.failed && <Spin aria-label="正在同步待处理事项" />}
      {inbox.complete && !inbox.rows.length && (
        <Button className="ps-no-results" onClick={() => studio.setTaskView('任务看板')}>
          当前无需你处理，查看任务看板
        </Button>
      )}
      {inbox.rows.map(row => (
        <ConfirmationCard key={row.taskId} workspace={studio.workspaceId} row={row} complete={inbox.complete}
          refresh={inbox.retry} open={req => open(row, req)} link={req => inboxActions[req.kind]} />
      ))}
    </>
  );
}

function ToolDecision({ target }: { target: InboxRequest }) {
  const [status, setStatus] = useState<'saving' | 'done' | 'error'>();
  const decide = async (decision: 'allow_once' | 'deny') => {
    if (!target.requestId || !target.sessionId || status === 'saving') return;
    setStatus('saving');
    try {
      await decideSessionApproval(target.sessionId, { approvalId: target.requestId, decision });
      setStatus('done');
    } catch {
      setStatus('error');
    }
  };
  if (status === 'done') return <span>已提交决定</span>;
  if (status === 'error') return <span>决定未确认，请返回待我确认刷新。</span>;
  return <>
    <div><Button disabled={!!status} onClick={() => void decide('deny')}>拒绝</Button> 阻止这一次操作</div>
    <div><Button disabled={!!status} onClick={() => void decide('allow_once')}>仅允许这一次</Button> 下次仍需询问</div>
  </>;
}

type DetailProps = { studio: Studio; version: number };

function RunDecision({ studio, version, taskId, req }: DetailProps & { taskId: string; req: InboxRequest }) {
  const { runId, nodeId } = req;
  if (!runId) return null;
  const run = studio.snapshots.find(r => r.workspaceId === studio.workspaceId && r.taskId === taskId && r.runId === runId);
  const node = run?.nodes.find(n => n.nodeId === nodeId);
  // Start, handoff and retry already have controls in the execution view. Keep a single submission path there.
  if (req.kind !== 'reply') {
    if (!node || (req.attempt != null && req.attempt !== node.attempt)) return null;
    const state = normalizeNodeStatus(node.status);
    if (!((req.kind === 'start' && state === 'awaitingStartApproval') ||
      (req.kind === 'handoff' && state === 'awaitingHandoffApproval') ||
      (req.kind === 'decision' && state === 'failed'))) return null;
    const { question, choices } = confirmation(req);
    return <section aria-label="待处理请求" className="ps-brief">
      <DecisionSections req={req} question={question}>
        {choices.filter(c => c.action !== 'open').map(c =>
          <div key={c.action}><strong>{c.label}</strong>　{c.consequence}</div>)}
        <span>请在下方的执行记录中核对并操作。</span>
      </DecisionSections>
    </section>;
  }
  const outdated = run && (finished(run) || !node || normalizeNodeStatus(node.status) !== 'awaitingHumanInput' ||
    (req.attempt != null && req.attempt !== node.attempt) ||
    (node.updatedAtUtc && Date.parse(node.updatedAtUtc) !== Date.parse(req.sinceUtc)));
  if (outdated) return <Alert type="info" message="这项请求已变化，请重新核对。"
    action={<Button onClick={() => studio.open('tasks')}>返回待我确认</Button>} />;
  return <section aria-label="待处理请求" className="ps-brief">
    {!run && <span>正在核对执行进度。也可打开执行记录核对这一步。</span>}
    <Decision detail key={JSON.stringify([studio.workspaceId, taskId, version, req.runId, req.nodeId, req.attempt, req.sinceUtc])}
      workspace={studio.workspaceId} row={{ taskId, version }} req={req} complete={!!run && !studio.readOnly}
      refresh={studio.refresh} open={() => studio.tabs.selectNode(runId, nodeId)} />
  </section>;
}

// Direct opens have no inbox target. Only show a prompt addressed to this user, never infer one from a run.
function WaitingTask({ studio, version, taskId }: DetailProps & { taskId: string }) {
  const api = React.useMemo(() => taskPosts(studio.workspaceId, taskId), [studio.workspaceId, taskId]);
  const { delivery } = useDelivery(api, { taskId, version }, false, studio.revision);
  const reply = delivery?.isComplete && delivery.requests.find(r => r.kind === 'reply' && r.runId);
  return reply ? <RunDecision studio={studio} version={version} taskId={taskId} req={reply} /> : null;
}

export function InboxTarget({ studio, version }: DetailProps) {
  const page = studio.tabs.current.page;
  if (page.kind !== 'detail') return null;
  const req = page.inboxTarget;
  const task = studio.view?.task ?? page.task;
  if (!req) return page.section === '任务概述' && task?.executionView?.hasWaitingRequest && task.status !== 'NeedsReview'
    ? <WaitingTask studio={studio} version={version} taskId={task.taskId} /> : null;
  if (req.kind === 'gap' || req.kind === 'accept' || req.kind === 'stage') return null;
  if (req.workspace !== studio.workspaceId || version !== req.version)
    return <Alert type="warning" message="任务已更新，请重新核对待处理事项。"
      action={<Button onClick={() => studio.open('tasks')}>返回待我确认</Button>} />;
  const label = '待处理请求';
  const recipient = studio.agents.find((a) => a.agentId === req.agentId);
  const taskId = page.taskId;
  if (req.runId) return taskId
    ? <RunDecision studio={studio} version={version} taskId={taskId} req={req} /> : null;
  return (
    <section aria-label={label} className="ps-brief">
      <strong>{label} · {who(studio, req)}</strong>
      <DecisionSections req={req} question={confirmation(req).question}>
        {req.kind === 'tool' && <details><summary>查看操作详情</summary><pre>{req.reason}</pre></details>}
        {req.kind === 'reply' && <span>在讨论中回复，发送后对方才能看到你的补充。</span>}
        {req.kind === 'approval' && <span>{req.requestId ? '核对交付后可批准或退回修改。' : '在讨论中说明你的决定。'}</span>}
        {req.kind === 'decision' && <span>查看执行记录后再安排下一步，暂不改变任务进度。</span>}
        {(req.kind === 'reply' || req.kind === 'approval') && recipient && taskId && (
          <Button type="link" disabled={!!studio.postDrafts[taskId]?.mention || !!studio.postDrafts[taskId]?.sending}
            onClick={() => {
              const name = getAgentName(recipient);
              studio.setPostDrafts((old) => ({
                ...old, [taskId]: { ...old[taskId], content: '@' + name + ' ' + (old[taskId]?.content || ''),
                  mention: { id: recipient.agentId, name, start: 0 } },
              }));
            }}>在回复中提及 {getAgentName(recipient)}</Button>
        )}
        {req.kind === 'tool' && !studio.readOnly && <ToolDecision key={req.requestId} target={req} />}
        <Button type="link" onClick={() => studio.open('tasks')}>返回待我确认</Button>
      </DecisionSections>
    </section>
  );
}
