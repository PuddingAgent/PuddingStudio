import { worktreeName } from '@/components/git/worktreeName';
import { errorText, taskIssue, plainText } from '@/taskPresentation';
import React, { useState } from 'react';
import { Button, Select, Spin } from 'antd';
import type { TaskDto } from '../../workspace-tasks/types';
import type { TaskHistory } from './discussionApi';

const eventNames: Record<string, string> = {
  'task.created': '创建任务',
  'task.updated': '修改了任务',
  'task.ready': '转为待办',
  'task.deferred': '推迟执行',
  'task.reserved': '等待接手',
  'task.assigned': '已指派',
  'task.accepted': '已认领',
  'task.progressed': '更新了进度',
  'task.blocked': '遇到阻塞',
  'task.assignment_rejected': '拒绝认领',
  'task.completed': '完成任务',
  'task.failed': '任务失败',
  'task.reopened': '重新打开任务',
  'task.closed': '关闭任务',
  'task.cancelled': '取消任务',
  'task.archived': '归档任务',
  'task.dispatch.requested': '请求派发',
  'task.dispatch.deferred': '暂缓派发',
  'task.evaluated': '已评估任务',
};
const assignmentNames: Record<string, string> = {
  Reserved: '等待接手',
  Assigned: '已指派',
  InProgress: '进行中',
  Completed: '已完成',
  Failed: '失败',
  Rejected: '未接手',
  Cancelled: '已取消',
};

type Props = {
  task: TaskDto;
  name: (id: string) => string;
  history?: TaskHistory;
  select: (runId: string, nodeId?: string) => void;
};

export function TaskExecutions({ task, name, history, select }: Props) {
  const reply = task.executionView?.ownerReply;
  return (
    <>
      {task.executionView?.activeExecutions.map((e) => (
        <div className="ps-history" key={[e.runId, e.nodeId, e.startedAtUtc, e.agentId].join(':')}>
          <strong>当前执行 · {e.agentId ? name(e.agentId) : '执行者待确认'}</strong>
          <time>{new Date(e.startedAtUtc).toLocaleString('zh-CN')}</time>
          {e.runId && e.nodeId && (
            <Button type="link" onClick={() => e.runId && select(e.runId, e.nodeId || undefined)}>
              {e.step || '查看执行节点'}
            </Button>
          )}
          {e.worktree && <span>工作树 · {worktreeName(e.worktree)}</span>}
          {e.branch && <span>分支 · {e.branch}</span>}
        </div>
      ))}
      {!!history?.assignments.length && (
        <details open={!task.executionView?.activeExecutions.length && history.assignments.length <= 3}>
          <summary>正式指派与协作 · {history.assignments.length} 次</summary>
          {history.assignments.map((a) => (
            <div key={a.attemptId} className="ps-history">
              <time>{new Date(a.createdAtUtc).toLocaleString('zh-CN')}</time>
              <strong>{name(a.agentId)}</strong>
              <span>
                第 {a.attemptNumber} 次 · {reply?.assignmentId === a.attemptId
                  ? '负责人已回复' + (a.status === 'Failed' ? ' · 原指派超时' : '')
                  : assignmentNames[a.status] || '已记录'}
              </span>
              {reply && reply.assignmentId === a.attemptId && (
                <span>
                  开始于 {new Date(reply.startedAtUtc).toLocaleString('zh-CN')}
                  {' · 回复于 ' + new Date(reply.completedAtUtc).toLocaleString('zh-CN')}
                </span>
              )}
              {history.rounds
                ?.filter((b) => b.assignmentId === a.attemptId && b.assignmentId !== reply?.assignmentId)
                .map((b) => (
                  <span key={[b.assignmentId, b.boundAtUtc, b.executionId].join(':')}>
                    {b.startedAtUtc
                      ? '协作开始于 ' + new Date(b.startedAtUtc).toLocaleString('zh-CN')
                      : '已关联，等待开工'}
                    {b.executionId && ' · #' + b.executionId.slice(0, 8)} {b.worktree && worktreeName(b.worktree)} {b.branch}
                  </span>
                ))}
            </div>
          ))}
        </details>
      )}
    </>
  );
}

export function TaskActivity({ task, name, history, select, back }: Props & { back: () => void }) {
  const [filter, setFilter] = useState('全部');
  if (!history) return <Spin />;
  const rows = history.events.map((e) => {
    const action =
      e.decisionCode === 'discussion_resolved'
        ? '结束讨论'
        : e.decisionCode === 'execution_stopped'
          ? '停止执行'
          : e.decisionCode === 'acceptance_verified'
            ? '核对本版证据并验收通过'
            : e.decisionCode === 'owner_reply_ready'
              ? '负责人已回复，等待复核'
              : eventNames[e.kind] || '更新任务进展';
    const reason = e.decisionCode?.startsWith('closed: ')
      ? e.decisionCode.slice(8)
      : e.createdAtUtc === task.updatedAtUtc
        ? errorText(taskIssue(task), '')
        : undefined;
    return {
      id: 'task-' + e.eventId,
      at: Date.parse(e.createdAtUtc),
      source:
        e.kind === 'task.completed' || e.kind === 'task.evaluated'
          ? '验收'
          : ['task.assigned', 'task.accepted', 'task.reserved', 'task.assignment_rejected'].includes(e.kind)
            ? '指派'
            : '任务',
      actor: e.agentId
        ? name(e.agentId)
        : (e.createdAtUtc === task.updatedAtUtc && task.updatedBy) ||
          (e.kind === 'task.created' && task.createdBy) ||
          '未记录操作人',
      content: (
        <span>
          {action}
          {reason && ' · ' + plainText(reason)}
        </span>
      ),
    };
  });
  for (const e of history.workflow ?? [])
    rows.push({
      id: 'workflow-' + e.eventId,
      at: e.occurred,
      source: '工作流',
      actor: name(e.actor || '系统'),
      content: (
        <span>
          {plainText(e.summary, '执行进度已更新')}{' '}
          <Button type="link" onClick={() => select(e.runId, e.nodeId)}>
            {e.title}
          </Button>
        </span>
      ),
    });
  for (const check of history.checks ?? [])
    rows.push({
      id: 'check-' + check.checkRecordId,
      at: Date.parse(check.updatedAtUtc),
      source: '验收',
      actor: '自动检查',
      content: (
        <span>
          第 {check.iterationNo} 轮 · {check.criterionId} ·{' '}
          {check.failureCode ? '检查失败' : check.status === 'finished' ? '检查结束' : '检查尚未完成'}
        </span>
      ),
    });
  const shown = rows.filter((r) => filter === '全部' || r.source === filter).sort((a, b) => b.at - a.at);
  return (
    <section aria-label="活动记录">
      <Select
        aria-label="活动来源"
        value={filter}
        onChange={setFilter}
        options={['全部', '任务', '指派', '工作流', '验收'].map((value) => ({ value, label: value }))}
      />
      {shown.map((r) => (
        <div className="ps-history" key={r.id}>
          <time>{new Date(r.at).toLocaleString('zh-CN')}</time>
          <span>{r.source}</span>
          <strong>{r.actor}</strong>
          {r.content}
        </div>
      ))}
      {!shown.length && (
        <Button onClick={() => (rows.length ? setFilter('全部') : back())}>
          {rows.length ? '该来源暂无活动，查看全部' : '暂无活动，返回任务概述'}
        </Button>
      )}
    </section>
  );
}
