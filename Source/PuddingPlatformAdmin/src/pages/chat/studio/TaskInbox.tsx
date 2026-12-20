import React, { useState } from 'react';
import { Alert, Button, Dropdown, Spin } from 'antd';
import { decideSessionApproval } from '@/services/platform/api';
import { getAgentName } from '../utils/chatStateUtils';
import type { Studio } from './StudioContext';
import type { InboxRequest, InboxRow, useTaskInbox } from './useTaskInbox';

export const inboxActions = {
  start: '去审批', handoff: '去审批', tool: '去审批', approval: '查看请求',
  reply: '回复问题', decision: '查看异常', accept: '查看交付', gap: '查看验收缺口',
};

function waiting(utc: string) {
  const minutes = Math.max(0, Math.floor((Date.now() - Date.parse(utc)) / 60000));
  if (!minutes) return '刚刚';
  return '已等 ' + (minutes < 60 ? minutes + ' 分钟' : Math.floor(minutes / 60) + ' 小时');
}

export function who(studio: Studio, req: InboxRequest) {
  const agent = studio.agents.find((a) => a.agentId === req.agentId);
  if (agent) return getAgentName(agent);
  return req.agentId || (req.runId ? '工作流' : req.kind === 'accept' || req.kind === 'gap' ? '验收检查' : '执行者待确认');
}

export function openRequest(studio: Studio, row: Pick<InboxRow, 'taskId' | 'title' | 'version'>, req: InboxRequest) {
  const delivery = req.kind === 'accept' || req.kind === 'gap';
  const runId = delivery ? undefined : req.runId;
  studio.tabs.activate({
    kind: 'detail', taskId: row.taskId, title: row.title,
    runId, nodeId: delivery ? undefined : req.nodeId,
    inboxTarget: { ...req, runId, version: row.version, workspace: studio.workspaceId },
    section: delivery ? '交付物' : runId ? '执行记录'
      : req.kind === 'reply' || req.kind === 'approval' ? '讨论' : '执行记录',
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
      {!!inbox.rows.length && (
        <div className="ps-inbox-grid ps-headings">
          <span>任务</span><span>为什么需要我</span><span>谁在等 · 已等时长</span><span>下一步</span>
        </div>
      )}
      {inbox.rows.map((row) => {
        const [first, ...rest] = row.requests;
        const due = first.expiresAtUtc || row.dueAtUtc;
        return (
          <div key={row.taskId} className="ps-inbox-item">
            <button type="button" className="ps-inbox-grid ps-task-line" onClick={() => open(row, first)}>
              <span><strong>{row.title}</strong><small>#{row.taskId.slice(0, 8)} · {row.priority.toUpperCase()}</small></span>
              <span>{first.reason}</span>
              <span>{who(studio, first)} · {waiting(first.sinceUtc)}
                <small>{due ? '截止 ' + new Date(due).toLocaleString() : '无期限'}</small>
              </span>
              <span className="ps-action">{inboxActions[first.kind]} ›</span>
            </button>
            {!!rest.length && (
              <Dropdown trigger={['click']} menu={{
                items: rest.map((req, index) => ({ key: index, label: inboxActions[req.kind] + ' · ' + req.reason })),
                onClick: ({ key }) => open(row, rest[Number(key)]),
              }}>
                <Button type="link" size="small">另有 {rest.length} 项</Button>
              </Dropdown>
            )}
          </div>
        );
      })}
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
  if (status === 'error') return <span>决定未确认，请返回待我处理刷新。</span>;
  return <>
    <Button disabled={!!status} onClick={() => void decide('deny')}>拒绝</Button>
    <Button disabled={!!status} onClick={() => void decide('allow_once')}>仅允许这一次</Button>
  </>;
}

export function InboxTarget({ studio, version }: { studio: Studio; version: number }) {
  const page = studio.tabs.current.page;
  if (page.kind !== 'detail' || !page.inboxTarget || page.inboxTarget.runId) return null;
  const req = page.inboxTarget;
  if (req.kind === 'gap' || req.kind === 'accept') return null;
  if (req.workspace !== studio.workspaceId || version !== req.version)
    return <Alert type="warning" message="任务已更新，请重新核对待处理事项。"
      action={<Button onClick={() => studio.open('tasks')}>返回待我处理</Button>} />;
  const label = '待处理请求';
  const recipient = studio.agents.find((a) => a.agentId === req.agentId);
  const taskId = page.taskId;
  return (
    <section aria-label={label} className="ps-brief">
      <strong>{label} · {who(studio, req)}</strong>
      <div>{req.reason}</div>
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
      {req.kind === 'tool' && <ToolDecision key={req.requestId} target={req} />}
      <Button type="link" onClick={() => studio.open('tasks')}>返回待我处理</Button>
    </section>
  );
}
