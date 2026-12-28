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

type DecisionRequest = InboxRequest & { stepTitle?: string; completedSteps?: number };
type TaskVersion = Pick<InboxRow, 'taskId' | 'version'>;

function isRestart(req: InboxRequest) {
  return req.kind === 'reply' && (req.reason === '执行期间服务重启，请核对已产生的结果后恢复。' ||
    req.reason === 'service_restart_recovery');
}

function decisionContext(req: DecisionRequest) {
  const title = plainText(req.stepTitle, '');
  const step = title ? `「${title}」` : '当前步骤';
  const explanation = {
    start: '这一步需要你同意后才能开始。',
    handoff: '交给下一步之前，需要你确认成果。',
    tool: '执行这项操作需要你的许可。',
    reply: isRestart(req) ? `执行期间服务重启，${step}已暂停，以免重复修改。`
      : `${req.runId ? step : '任务'}需要你补充信息才能继续。`,
    decision: req.canRetry ? '这一步未能完成。' : '需要你核对当前情况。',
    approval: '这项请求需要你批准。',
    accept: '本版交付等待你签收。',
    gap: '本版交付还缺少验收材料。',
    stage: '本阶段需要你审阅后才能继续。',
  }[req.kind];
  let progress = '暂未收到进度摘要，可查看详情核对。';
  if (req.completedSteps != null) {
    progress = req.completedSteps > 0 ? `本次运行已完成 ${req.completedSteps} 个步骤。` : '本次运行尚无已完成的步骤。';
  } else if (req.kind === 'approval' && req.requestId) {
    progress = '本版已通过自动检查和独立验收。';
  } else if (req.kind === 'accept') {
    progress = '本版已通过检查和核验。';
  } else if (req.kind === 'stage' && req.deliveryId) {
    progress = '已提交本阶段的交付材料。';
  }
  return { explanation, progress };
}

export function DecisionSections({ req, question, input, children }: {
  req: DecisionRequest;
  question: string;
  input?: React.ReactNode;
  children: React.ReactNode;
}) {
  const { explanation, progress } = decisionContext(req);
  return <div style={{ display: 'grid', gap: 8, minWidth: 0, overflowWrap: 'anywhere' }}>
    <div><Tag>{steps[req.kind]}</Tag><strong>原因</strong>　{explanation}</div>
    <div><strong>已完成</strong>　{progress}</div>
    <div><strong>需决定什么</strong>　<strong>{question}</strong>{input}</div>
    <div><strong>选项后果</strong></div>
    {children}
  </div>;
}

async function submit(workspace: string, row: TaskVersion, req: InboxRequest, choice: Choice, answer: string) {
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

export function Decision({ workspace, row, req, complete, refresh, open, link, detail }: Omit<Props, 'row'> & {
  req: DecisionRequest;
  row: TaskVersion;
  detail?: boolean;
}) {
  const [state, setState] = useState<'saving' | 'done' | 'error' | 'later'>();
  const [answer, setAnswer] = useState('');
  const locked = useRef(false);
  const prompt = confirmation(req);
  const restart = isRestart(req);
  const question = restart ? '核对已有改动后，要从暂停的步骤继续执行吗？' : prompt.question;
  const records: Choice = { action: 'open', label: '查看执行记录', consequence: '核对这一步的对话和已有改动，暂不执行' };
  const choices: Choice[] = prompt.choices.map(choice => {
    if (restart && choice.action === 'reply') {
      const label = '已核对，继续执行';
      return { action: 'reply', label, answer: label, consequence: '保留已有进度，从暂停的步骤继续' };
    }
    if (detail && choice.action === 'open') return records;
    if (restart && choice.action === 'open')
      return { ...choice, label: '查看恢复选项', consequence: '核对进度，也可选择停止本次运行' };
    return choice;
  });
  if (detail && !choices.some(c => c.action === 'open')) choices.push(records);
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
  return <DecisionSections req={req} question={question} input={free && (
    <Input.TextArea value={answer} aria-label="补充信息" placeholder="写下你的回答"
      maxLength={2000} autoSize={{ minRows: 1, maxRows: 4 }} onChange={e => setAnswer(e.target.value)} />
  )}>
    <div style={{ display: 'grid', gap: 8, gridTemplateColumns: 'repeat(auto-fit,minmax(min(100%,155px),1fr))' }}>
      {choices.map((choice, i) => <Button key={JSON.stringify([choice.action, choice.label, choice.answer])} type={i ? 'default' : 'primary'}
        disabled={state === 'saving' || (!complete && !['open', 'wait'].includes(choice.action)) ||
          (choice.action === 'reply' && free && !answer.trim())}
        style={{ whiteSpace: 'normal', height: 'auto', padding: '9px 12px', textAlign: 'left', justifyContent: 'start' }}
        onClick={() => void choose(choice)}>
        <span><strong>{link && !restart && choice.action === 'open' ? link(req) + ' ›' : choice.label}</strong>{i === 0 && !restart && ' · 推荐'}
          <small style={{ display: 'block', lineHeight: 1.55 }}>{choice.consequence}</small></span>
      </Button>)}
    </div>
    {detail && restart && <small>如需停止本次运行，请在执行记录中选择「终止工作流」并确认。已完成的操作不会撤销。</small>}
  </DecisionSections>;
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
