import React, { useRef, useState } from 'react';
import { Alert, Button, Input, Tag } from 'antd';
import { request } from '@umijs/max';
import { decideSessionApproval, taskConclusionAction } from '@/services/platform/api';
import { confirmation, plainText, versionProof, type Choice } from '@/taskPresentation';
import { taskNumberLabel } from './CopyIdentifier';
import type { TaskKeyLike } from './taskDisplay';
import { taskPosts } from './taskPosts';
import type { InboxRequest, InboxRow } from './useTaskInbox';

const kinds = { requirement: '需求', defect: '缺陷', issue: '问题', task: '任务' };
const steps = { start: '开始前', handoff: '交接前', tool: '操作前', reply: '等待回复',
  decision: '需要决定', approval: '等待批准', accept: '等待签收', gap: '需要补充材料', stage: '阶段待审' };

async function submit(workspace: string, row: InboxRow, req: InboxRequest, choice: Choice, answer: string) {
  const { taskId, version } = row;
  const { action } = choice;
  const base = taskPosts(workspace, taskId).base;
  if (action === 'accept' && req.requestId)
    return taskConclusionAction(workspace, taskId, 'accept', version, req.requestId);
  if (req.kind === 'tool' && req.sessionId && req.requestId && (action === 'allow_once' || action === 'deny'))
    return decideSessionApproval(req.sessionId, { approvalId: req.requestId, decision: action });
  if (req.kind === 'approval' && req.requestId && (action === 'approve' || action === 'reject'))
    return request(base + '/verification/' + encodeURIComponent(req.requestId) + '/decision', {
      method: 'POST', params: { expectedVersion: version }, skipErrorHandler: true,
      headers: { 'Content-Type': 'application/json' }, data: JSON.stringify(action === 'approve'),
    });
  if (!req.runId || !req.nodeId) throw new Error();
  return request(base + '/confirm/' + encodeURIComponent(req.runId) + '/' + encodeURIComponent(req.nodeId), {
    method: 'POST', skipErrorHandler: true, data: { ...versionProof(taskId, version, req), action,
      answer: action === 'reply' ? choice.answer || answer.trim() : undefined },
  });
}

type Props = {
  workspace: string;
  row: InboxRow & TaskKeyLike;
  complete: boolean;
  refresh: () => void;
  open: (req: InboxRequest) => void;
  link?: (req: InboxRequest) => string;
};

function Decision({ workspace, row, req, complete, refresh, open, link }: Props & { req: InboxRequest }) {
  const [state, setState] = useState<'saving' | 'done' | 'error' | 'later'>();
  const [answer, setAnswer] = useState('');
  const locked = useRef(false);
  const { question, choices } = confirmation(req);
  const free = choices.some(c => c.action === 'reply' && !c.answer);
  const choose = async (choice: Choice) => {
    if (choice.action === 'open') return open(req);
    if (choice.action === 'wait') return setState('later');
    if (locked.current || !complete) return;
    locked.current = true;
    setState('saving');
    try {
      await submit(workspace, row, req, choice, answer);
      setState('done');
      refresh();
    } catch {
      setState('error');
    }
  };
  if (state === 'later') return <Button onClick={() => setState(undefined)}>已保留提醒，继续查看</Button>;
  if (state === 'done') return <span role="status">决定已提交，正在更新进度。</span>;
  if (state === 'error') return <Alert type="warning" message="暂时无法确认结果，请刷新后核对。"
    action={<Button onClick={() => { refresh(); locked.current = false; setState(undefined); }}>刷新</Button>} />;
  return <div style={{ display: 'grid', gap: 8 }}>
    <div>{question !== steps[req.kind] && <Tag>{steps[req.kind]}</Tag>}{question}</div>
    {free && <Input.TextArea value={answer} aria-label="补充信息" placeholder="写下你的回答"
      maxLength={2000} autoSize={{ minRows: 1, maxRows: 4 }} onChange={e => setAnswer(e.target.value)} />}
    <div style={{ display: 'grid', gap: 8, gridTemplateColumns: 'repeat(auto-fit,minmax(min(100%,155px),1fr))' }}>
      {choices.map((choice, i) => <Button key={JSON.stringify([choice.action, choice.label, choice.answer])} type={i ? 'default' : 'primary'}
        disabled={state === 'saving' || (!complete && !['open', 'wait'].includes(choice.action)) ||
          (choice.action === 'reply' && free && !answer.trim())}
        style={{ whiteSpace: 'normal', height: 'auto', padding: '9px 12px', textAlign: 'left', justifyContent: 'start' }}
        onClick={() => void choose(choice)}>
        <span><strong>{link && choice.action === 'open' ? link(req) + ' ›' : choice.label}</strong>{i === 0 && ' · 推荐'}
          <small style={{ display: 'block', lineHeight: 1.55 }}>{choice.consequence}</small></span>
      </Button>)}
    </div>
  </div>;
}

export function ConfirmationCard(props: Props) {
  const { row, open } = props;
  const number = taskNumberLabel(row);
  const [first, ...others] = row.requests;
  // A new snapshot owns a fresh draft and click lock, also for parallel requests on one card.
  const render = (req: InboxRequest) => <Decision {...props} req={req} key={JSON.stringify([
    props.workspace, row.taskId, row.version, req.kind, req.runId, req.nodeId, req.requestId, req.attempt, req.sinceUtc,
    req.stageId, req.stageKey, req.stageVersion, req.round, req.deliveryId,
  ])} />;
  return <article aria-label="待我确认" style={{ display: 'grid', gap: 10, padding: 14, overflowWrap: 'anywhere',
    borderRadius: 12, border: '1px solid var(--pudding-chat-border, #8885)', marginBottom: 10 }}>
    <div><Tag>{kinds[row.workItemKind || 'task']}</Tag>
      <Button type="link" size="small" style={{ whiteSpace: 'normal', height: 'auto', textAlign: 'left', maxWidth: '100%' }}
        onClick={() => open(first)}>{plainText(row.title, '查看单据')}</Button>
      {number && <small> {number}</small>}
    </div>
    {render(first)}
    {!!others.length && <details><summary style={{ cursor: 'pointer' }}>另有 {others.length} 项</summary>
      {others.map(render)}</details>}
  </article>;
}
