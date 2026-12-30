import { canDispatchTask } from '@/components/tasks/feedbackQueues';
import { worktreeName } from '@/components/git/worktreeName';
import { GitButton } from '@/components/git/GitButton';
import { errorContent } from '@/components/RecoveryMessage';
import { taskIssue, plainText } from '@/taskPresentation';
import React, { useState } from 'react';
import { App, Button } from 'antd';
import { ArrowLeftOutlined, EditOutlined, ReloadOutlined } from '@ant-design/icons';
import { TaskConclusionActions } from '@/components/TaskConclusionActions';
import { archiveTask, deleteTask, resumeTask } from '@/services/platform/api';
import { canApplyCommand } from '@/services/platform/taskCommands';
import { DefectBadges } from '@/components/tasks/taskDisplay';
import { CopyIdentifier, taskNumberLabel } from '@/components/tasks/CopyIdentifier';
import { TASK_STATUS_LABELS } from '@/services/platform/taskStatus';
import { bucketLabels, executor } from '@/services/platform/taskExecution';
import type { TaskDto } from '@/contracts/tasks';
import type { Studio } from './useStudioState';
import type { Delivery } from './discussionApi';
import { endedTask, progress } from './taskProgress';
import { inboxActions, openRequest, who } from './TaskInbox';
import { checkProgress } from './TaskDelivery';
import { hasTaskOwner } from './TaskOwnerCard';
import { EditTask } from './EditTask';
import { TaskWorkNode } from './TaskWorkNode';
import { sections, type Section } from './taskSections';
export { sections, type Section } from './taskSections';

export interface TaskRoomHost {
  onEdit: (task: TaskDto) => void;
  onDeleted: (taskId: string) => void;
  onOpenPipeline?: (task: TaskDto) => void;
  onRunNow?: (task: TaskDto) => void;
  onRefreshReview?: () => void;
}

export type RoomStudio = Studio & { detailHost?: TaskRoomHost };

const labels = {
  任务概述: '概述', 负责人对话: '负责人对话', 执行记录: '执行进展',
  交付物: '交付与验收', 讨论: '讨论', 活动记录: '活动记录',
};
export function TaskRoomHeader({
  task,
  studio,
  current,
  go,
  delivery,
  name,
  assign,
  reopen,
  reload,
  busy,
  stale,
  changed,
}: {
  task: TaskDto;
  studio: RoomStudio;
  current: Section;
  go: (section: Section) => void;
  delivery?: Delivery;
  name: (id: string) => string;
  assign?: () => void;
  reopen: () => void;
  reload: () => void;
  busy: boolean;
  stale: boolean;
  changed: (result: TaskDto) => void;
}) {
  const { modal, message } = App.useApp();
  const host = studio.detailHost;
  const [editing, setEditing] = useState(false);
  const [expanded, expand] = useState(false);
  const ended = endedTask(task.status);
  const editable = !studio.readOnly && !ended && task.status !== 'Failed';
  const view = task.executionView;
  const active = view?.activeExecutions ?? [];
  const live = active.find((e) => e.verifying) || active[0];
  const ownerName = (id: string) => {
    if (!id.startsWith('crew.')) return name(id);
    return id === task.ownerProfile?.agentId ? task.ownerProfile.displayName : '临时负责人';
  };
  const replied = !live && view?.ownerReply && !delivery?.verificationId;
  const owner = !live && !view?.ownerReply && delivery?.unclaimedAgentId
    ? '已派给 ' + ownerName(delivery.unclaimedAgentId) + ' · 待接手'
    : executor(task, ownerName, 'detail').label;
  const status = progress(task);
  // Only replace the board's generic fallback. Keep specific states such as a stopped execution.
  const statusLabel = task.status === 'Blocked' && status.label === bucketLabels.Attention
    ? TASK_STATUS_LABELS.Blocked
    : status.label;
  const page = studio.tabs.current.page;
  const target = page.kind === 'detail' ? page.inboxTarget : undefined;
  const outdated =
    target &&
    (target.version !== task.version ||
      (target.kind === 'accept' && target.requestId !== delivery?.verificationId));
  const request = delivery?.requests.find((r) => r.kind !== 'accept' && r.kind !== 'gap');
  const gap =
    !ended &&
    (task.status === 'NeedsReview' ||
      delivery?.unclaimedAgentId ||
      task.status === 'Blocked' ||
      delivery?.verificationId ||
      (task.status === 'Ready' && task.acceptanceCriteria))
      ? delivery?.gap
      : undefined;
  const accept =
    !stale && !outdated && !request && !live && !delivery?.checking && delivery?.isComplete && delivery.canAccept
      ? delivery.verificationId
      : undefined;
  const showDelivery = () => go('交付物');
  const execution = () =>
    live?.runId && live.nodeId ? studio.tabs.selectNode(live.runId, live.nodeId) : go('执行记录');
  const launch = () => studio.open('launch', task);
  const canCompleteTodo = !studio.readOnly && !stale && !outdated && !request && !live &&
    !accept && delivery?.isComplete && delivery.canCompleteTodo;
  const canResolveDiscussion = !studio.readOnly && !stale && !outdated && !request && !live &&
    delivery?.isComplete && delivery.participants > 0 && !delivery.checking &&
    !delivery.verificationId && !delivery.unclaimedAgentId && delivery.posts?.every(post => !post.deliverable);
  function nextAction() {
    if (request) return { label: inboxActions[request.kind], onClick: () => openRequest(studio, task, request) };
    if (live?.verifying) return { label: '等待机检完成', onClick: execution };
    if (delivery?.checking) return current === '交付物' ? undefined : { label: '等待机检完成', onClick: showDelivery };
    if (live) return { label: '查看执行', onClick: execution };
    if (accept || canCompleteTodo) return undefined;
    if (replied && hasTaskOwner(task))
      return current === '负责人对话' ? undefined : { label: '查看负责人回复', onClick: () => go('负责人对话') };
    if (gap) return current === '交付物' ? undefined : { label: '查看缺口', onClick: showDelivery };
    if (delivery?.verificationId && current !== '交付物') return { label: '查看交付', onClick: showDelivery };
    if (assign) return { label: '指派执行', onClick: assign };
    if (editable && canDispatchTask(task) && !task.activeAssignmentId && !task.autoDispatchEnabled && task.status === 'Backlog')
      return { label: '启动工作流', onClick: launch };
    return undefined;
  }
  const primary = nextAction();
  const more = [];
  if (host?.onOpenPipeline) more.push({ label: '查看流水线', onClick: () => host.onOpenPipeline?.(task) });
  if (!studio.readOnly && host?.onRunNow && canDispatchTask(task) && canApplyCommand(task.status, 'RunNow'))
    more.push({ label: '立即执行', onClick: () => host.onRunNow?.(task) });
  if (editable && canDispatchTask(task)) {
    if (assign && primary?.onClick !== assign) more.push({ label: '指派执行', onClick: assign });
    if (primary?.onClick !== launch) more.push({ label: '启动工作流', onClick: launch });
  }
  if (!studio.readOnly) {
    if (canApplyCommand(task.status, 'Reopen')) more.push({ label: '重新打开', onClick: reopen });
    const confirmAction = (label: '删除' | '归档' | '恢复') => modal.confirm({
      title: label + '该任务？',
      content: label === '删除' ? '没有历史记录的待办将永久删除，其余任务将归档。' : task.title,
      okText: label, cancelText: '取消', okType: label === '恢复' ? 'primary' : 'danger',
      onOk: async () => {
        try {
          if (label === '删除') {
            const result = await deleteTask(studio.workspaceId, task.taskId);
            message.success(result.action === 'archived' ? '已归档' : '已删除');
            if (host) host.onDeleted(task.taskId);
            else {
              studio.applyTaskChanges([], [task.taskId]);
              studio.tabs.closeTabs([studio.tabs.current.key]);
            }
            return;
          }
          const command = label === '归档' ? archiveTask : resumeTask;
          changed(await command(studio.workspaceId, task.taskId, { expectedVersion: task.version }));
        } catch (error) {
          message.error(errorContent(error, label + '失败，请刷新后重试。'));
        }
      },
    });
    if (task.status === 'Blocked') more.push({ label: '恢复', onClick: () => confirmAction('恢复') });
    if (canApplyCommand(task.status, 'Archive')) more.push({ label: '归档', onClick: () => confirmAction('归档') });
    more.push({ label: '删除', onClick: () => confirmAction('删除') });
  }
  const decision = request
    ? who(studio, request) + ' · ' + request.reason
    : live?.verifying || delivery?.checking
      ? '机检进行中，检查完成后再核对验收结果。'
      : replied
        ? task.status === 'NeedsReview'
          ? '负责人已回复，请核对结果。任务尚未通过验收。'
          : task.status === 'Blocked'
            ? '负责人已回复。原指派因未能关联执行记录而超时，任务仍被阻塞。请先核对回复，避免重复执行。'
            : '负责人已回复，原指派未记录开工。请先核对回复，避免重复执行。'
        : errorContent(taskIssue(task), '', { refresh: reload, execution }) || (!live && gap && current !== '交付物' && gap);
  const visibleSections = sections.filter(section => section !== '负责人对话' || hasTaskOwner(task));
  const badges = {
    任务概述: '',
    负责人对话: task.ownerProfile?.isReclaimed ? '已回收' : task.ownerProfile?.isFrozen ? '冻结' : live ? TASK_STATUS_LABELS.InProgress : '',
    讨论: delivery ? delivery.participants + ' 人' : '同步中',
    执行记录: live ? '在飞' : '',
    交付物: !ended && (gap || delivery?.verificationId) ? '待验' : '',
    活动记录: '',
  };
  const last = live || view?.lastExecution;
  return (
    <header className="ps-room-header">
      <div className="ps-room-top">
        <Button
          type="text"
          size="small"
          aria-label="返回任务管理"
          title="返回任务管理"
          icon={<ArrowLeftOutlined />}
          onClick={() => studio.open('tasks')}
        />
        <CopyIdentifier key={task.taskId} id={task.taskId} task displayLabel={taskNumberLabel(task)} />
        <h2>
          <button type="button" title={task.title + ' · 查看任务概述'} onClick={() => go('任务概述')}>
            <span>{task.title}</span>
          </button>
        </h2>
        <Button
          type="text"
          size="small"
          aria-label="刷新任务详情"
          title="刷新任务详情"
          icon={<ReloadOutlined />}
          loading={busy}
          onClick={reload}
        />
        {primary && (
          <Button size="small" type="primary" disabled={busy} onClick={primary.onClick}>
            {primary.label}
          </Button>
        )}
        {!studio.readOnly && (
          <Button size="small" aria-label="编辑任务" icon={<EditOutlined />} disabled={busy}
            onClick={() => host ? host.onEdit(task) : setEditing(true)}>编辑</Button>
        )}
        <TaskConclusionActions
          task={task}
          workspaceId={studio.workspaceId}
          disabled={busy || studio.readOnly}
          detail={{
            verificationId: accept,
            canCompleteTodo,
            canResolveDiscussion,
            canStopExecution: delivery?.canStopExecution,
            reload,
            more,
            showGaps: () => {
              showDelivery();
              reload();
            },
          }}
          onChanged={changed}
        />
        {editing && !studio.readOnly && <EditTask studio={studio} task={task} close={() => setEditing(false)} />}
      </div>
      <div className="ps-room-info">
        <DefectBadges workItemKind={task.workItemKind} defectSeverity={task.defectSeverity} />
        <strong>{task.priority?.toUpperCase()}</strong>
        <strong className="ps-room-state" data-tone={status.tone}>
          {stale ? '同步中' : statusLabel}
        </strong>
        <span className="ps-room-owner" title={owner}>
          {live?.agentId ? '实际执行 · ' : ''}
          {owner}
        </span>
        {live?.step && (
          <button type="button" onClick={execution}>
            {live.step}
          </button>
        )}
        <span>任务 v{task.version}</span>
        <TaskWorkNode
          key={JSON.stringify([studio.workspaceId, task.taskId])}
          task={task}
          workspaceId={studio.workspaceId}
          agents={studio.agents}
          readOnly={Boolean(studio.readOnly || busy || stale)}
          changed={changed}
        />
        <button type="button" onClick={showDelivery}>
          {primary?.label === '查看交付' ? '交付' : '查看交付'}
          {delivery?.deliveryVersion != null && ' v' + delivery.deliveryVersion} · {checkProgress(delivery)}
        </button>
        <GitButton workspaceId={studio.workspaceId} task={task} readOnly={studio.readOnly} agentName={name} />
        <time>更新于 {new Date(task.updatedAtUtc).toLocaleString('zh-CN')}</time>
        <button type="button" aria-expanded={expanded} onClick={() => expand(!expanded)}>
          {expanded ? '收起技术信息 ▴' : '展开技术信息 ▾'}
        </button>
      </div>
      {expanded && (
        <div className="ps-meta ps-room-extra">
          <span>首选智能体 · {task.preferredAgentId ? name(task.preferredAgentId) : '未设置'}</span>
          <span>原始状态 · {TASK_STATUS_LABELS[task.status]}</span>
          <span>内部任务编号 · <CopyIdentifier id={task.taskId} task technical /></span>
          {last?.worktree && <span>工作树 · {worktreeName(last.worktree)}</span>}
          {last?.branch && <span>分支 · {last.branch}</span>}
          {delivery && <span>同步于 {new Date(delivery.snapshotAtUtc).toLocaleString('zh-CN')}</span>}
        </div>
      )}
      {decision && (
        <div className="ps-decision" role="status">
          <div>{typeof decision === 'string' ? plainText(decision, '请查看本次请求的详情。') : decision}</div>
          {primary && (
            <Button type="link" size="small" onClick={primary.onClick}>
              前往处理 ›
            </Button>
          )}
        </div>
      )}
      <nav className="ps-task-tools" aria-label="任务内容">
        {visibleSections.map((section) => (
          <button
            type="button"
            key={section}
            aria-label={labels[section]}
            aria-pressed={section === current}
            onClick={() => go(section)}
          >
            {labels[section]}
            {badges[section] && <small>{badges[section]}</small>}
          </button>
        ))}
      </nav>
    </header>
  );
}
