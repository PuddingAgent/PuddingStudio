import { errorContent } from '@/components/RecoveryMessage';
import { plainText } from '@/taskPresentation';
import { MoreOutlined } from '@ant-design/icons';
import { Alert, App, Button, Dropdown, Input, Modal } from 'antd';
import React, { useState } from 'react';
import { closeTask, taskConclusionAction } from '@/services/platform/api';
import { parseTaskError } from '@/services/platform/taskError';
import type { TaskDto } from '@/pages/workspace-tasks/types';

const actions = {
  accept: ['验收完成', '确认验收', '平台将核对本版必验项、审批、子任务和执行记录，通过后才记为已完成。'],
  'resolve-discussion': ['结束讨论', '确认结束讨论', '确认本卡只用于讨论，无执行和交付要求。记录将保留，不计为验收通过。'],
  close: ['关闭任务', '确认关闭', '放弃继续推进，保留历史，不计为验收通过。'],
  'stop-execution': ['停止执行', '确认停止', '停止此卡的指派和工作流，停稳后释放工作树。任务不会自动关闭，已执行的操作不会撤销。'],
};
type Action = keyof typeof actions;

export function isDiscussionCandidate(task: TaskDto) {
  return task.status === 'Backlog' && !task.activeAssignmentId &&
    !task.autoDispatchEnabled && !task.acceptanceCriteria?.trim() && !task.childCount &&
    !task.executionView?.lastExecution && !task.executionView?.activeExecutions.length &&
    (task.taskType === 'general' || task.taskType === 'discussion');
}

// The server rechecks all bindings, including workflows outside the current page.
export function TaskConclusionActions({ task, workspaceId, onChanged, disabled, detail }: {
  task: TaskDto;
  workspaceId: string;
  onChanged: (result: TaskDto) => void;
  disabled?: boolean;
  detail?: {
    verificationId?: string;
    canCompleteTodo?: boolean;
    canResolveDiscussion?: boolean;
    canStopExecution?: boolean;
    reload: () => void;
    more: { label: string; onClick: () => void }[];
    showGaps: () => void;
  };
}) {
  const { message } = App.useApp();
  const [selection, setSelection] = useState<{ action: Action; version: number; verificationId?: string }>();
  const [error, setError] = useState('');
  const [reason, setReason] = useState('');
  const [showGaps, setShowGaps] = useState(false);
  const [saving, setSaving] = useState(false);
  const ended = ['Completed', 'Closed', 'Cancelled', 'Archived'].includes(task.status);
  // A waiting workflow or unreleased attempt may have no visible running node.
  const active = detail?.canStopExecution ?? (!!task.executionView?.activeExecutions.length ||
    !!task.activeAssignmentId || ['Assigned', 'Reserved', 'InProgress'].includes(task.status));
  const todo = detail?.canCompleteTodo && !active && !detail.verificationId &&
    (task.status === 'Backlog' || task.status === 'Ready');
  const discussion = detail?.canResolveDiscussion && !active && isDiscussionCandidate(task);
  if (ended && !active && !detail?.more.length) return null;

  const changeTodo = async (version: number, undo = false) => {
    const key = `todo-${workspaceId}-${task.taskId}`;
    if (undo) message.destroy(key);
    setSaving(true);
    try {
      const result = await taskConclusionAction(workspaceId, task.taskId,
        undo ? 'undo-complete-todo' : 'complete-todo', version);
      onChanged(result);
      if (undo) {
        message.success('已撤销完成');
      } else if (result.closeDecision === 'todo_completed' && result.version === version + 1) {
        message.success({
          key, duration: 8,
          content: <>已标记完成 <Button type="link" size="small" onClick={() => changeTodo(result.version, true)}>撤销</Button></>,
        });
      }
    } catch (ex) {
      const { body, httpStatus } = parseTaskError(ex);
      const notice = errorContent(body?.message, httpStatus === 403
        ? '没有操作权限，请联系工作区管理员。' : '任务已变化，请刷新后重试。');
      message.error(<>
        {notice}
        <Button type="link" size="small" onClick={detail?.reload}>刷新任务</Button>
      </>);
    } finally {
      setSaving(false);
    }
  };

  const choose = (action: Action) => {
    setError('');
    setShowGaps(false);
    setReason('');
    setSelection({ action, version: task.version, verificationId: action === 'accept' ? detail?.verificationId : undefined });
  };
  const action = selection?.action;
  const submit = async () => {
    if (!selection || saving) return;
    const { version, action } = selection;
    if (version !== task.version || (action === 'stop-execution' && !active) ||
      (action === 'resolve-discussion' && !discussion) ||
      (action === 'accept' && selection.verificationId !== detail?.verificationId)) {
      setError('任务已更新，请返回后重新确认。');
      return;
    }
    if (action === 'close' && !reason.trim()) {
      setError('请填写关闭原因。');
      return;
    }
    setShowGaps(false);
    setSaving(true);
    try {
      const result = action === 'close'
        ? await closeTask(workspaceId, task.taskId, { expectedVersion: version, reason: reason.trim() })
        : selection.verificationId
          ? await taskConclusionAction(workspaceId, task.taskId, action, version, selection.verificationId)
          : await taskConclusionAction(workspaceId, task.taskId, action, version);
      setSelection(undefined);
      onChanged(result);
    } catch (ex) {
      const { body, httpStatus } = parseTaskError(ex);
      setError(body?.message || (httpStatus === 403 ? '没有操作权限，请联系工作区管理员。' : '操作未确认，请返回并刷新任务后重试。'));
    } finally {
      setSaving(false);
    }
  };
  const menu: Action[] = [];
  if (discussion) menu.push('resolve-discussion');
  if (active) menu.push('stop-execution');
  if (!ended) menu.push('close');
  return (
    <>
      {todo && (
        <Button type="primary" size="small" disabled={disabled || saving} onClick={() => changeTodo(task.version)}>
          ✓ 标记完成
        </Button>
      )}
      {['Ready', 'NeedsReview'].includes(task.status) && (!detail || detail.verificationId) && (
        <Button type={detail ? 'primary' : 'default'} size="small" disabled={disabled || saving} onClick={() => choose('accept')}>验收完成</Button>
      )}
      <Dropdown trigger={['click']} menu={{
        items: [
          ...(detail?.more || []).map(item => ({ ...item, key: item.label })),
          ...menu.map(key => ({ key, label: actions[key][0], danger: key === 'close' || key === 'stop-execution', onClick: () => choose(key) })),
        ],
      }}>
        <Button type="text" size="small" disabled={disabled || saving} aria-label="更多任务操作" icon={<MoreOutlined />} />
      </Dropdown>
      {action && (
        <Modal
          open
          title={actions[action][0]}
          okText={actions[action][1]}
          okButtonProps={{ danger: action === 'close' || action === 'stop-execution' }}
          cancelText={action === 'accept' ? '返回任务' : '返回'}
          confirmLoading={saving}
          onCancel={() => !saving && setSelection(undefined)}
          onOk={submit}
        >
          <p>{actions[action][2]}</p>
          {action === 'close' && (
            <Input.TextArea aria-label="关闭原因" placeholder="请填写关闭原因" maxLength={500}
              value={reason} onChange={(e) => setReason(e.target.value)} />
          )}
          {error && (
            <Alert type="warning" message={errorContent(error)} showIcon action={
              active && action !== 'stop-execution' && error.includes('执行在运行')
                ? <Button size="small" onClick={() => choose('stop-execution')}>停止执行</Button>
                : action === 'accept'
                  ? <Button size="small" onClick={() => {
                    if (detail) { setSelection(undefined); detail.showGaps(); }
                    else setShowGaps(!showGaps);
                  }}>{showGaps ? '收起' : '查看缺口'}</Button>
                  : <Button size="small" onClick={() => setSelection(undefined)}>返回任务</Button>
            } />
          )}
          {showGaps && action === 'accept' && (
            <section aria-label="验收缺口">
              <p>本版验收标准 · {task.acceptanceCriteria || '尚未填写'}</p>
              <ul>{Array.from(new Set(plainText(error).replace(/^还差 \d+ 项未达标，/, '').split('；'))).map(gap => <li key={gap}>{gap}</li>)}</ul>
              <p>请在任务中补齐标准和证据，待检查完成后重新验收。</p>
            </section>
          )}
        </Modal>
      )}
    </>
  );
}
