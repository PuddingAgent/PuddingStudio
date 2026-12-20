import { MoreOutlined } from '@ant-design/icons';
import { Alert, Button, Dropdown, Input, Modal } from 'antd';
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

// The server rechecks all bindings, including workflows outside the current page.
export function TaskConclusionActions({ task, workspaceId, onChanged, disabled }: {
  task: TaskDto;
  workspaceId: string;
  onChanged: (result: TaskDto) => void;
  disabled?: boolean;
}) {
  const [selection, setSelection] = useState<{ action: Action; version: number }>();
  const [error, setError] = useState('');
  const [reason, setReason] = useState('');
  const [showGaps, setShowGaps] = useState(false);
  const [saving, setSaving] = useState(false);
  const ended = ['Completed', 'Closed', 'Cancelled', 'Archived'].includes(task.status);
  const active = !!task.executionView?.activeExecutions.length;
  if (ended && !active) return null;

  const choose = (action: Action) => {
    setError('');
    setShowGaps(false);
    setReason('');
    setSelection({ action, version: task.version });
  };
  const action = selection?.action;
  const submit = async () => {
    if (!selection || saving) return;
    const { version, action } = selection;
    if (version !== task.version) {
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
  const menu: Action[] = ['stop-execution'];
  if (!ended) menu.push('close');
  return (
    <>
      {!ended && task.status === 'Backlog' && !task.activeAssignmentId && !task.autoDispatchEnabled && !task.acceptanceCriteria && !active && (
        <Button size="small" disabled={disabled || saving} onClick={() => choose('resolve-discussion')}>结束讨论</Button>
      )}
      {['Ready', 'NeedsReview'].includes(task.status) && (
        <Button size="small" disabled={disabled || saving} onClick={() => choose('accept')}>验收完成</Button>
      )}
      <Dropdown trigger={['click']} menu={{
        items: menu.map((key) => ({ key, label: actions[key][0], danger: key === 'close' })),
        onClick: ({ key }) => choose(key as Action),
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
            <Alert type="warning" message={error} showIcon action={
              action !== 'stop-execution' && error.includes('执行在运行')
                ? <Button size="small" onClick={() => choose('stop-execution')}>停止执行</Button>
                : action === 'accept'
                  ? <Button size="small" onClick={() => setShowGaps(!showGaps)}>{showGaps ? '收起' : '查看缺口'}</Button>
                  : <Button size="small" onClick={() => setSelection(undefined)}>返回任务</Button>
            } />
          )}
          {showGaps && action === 'accept' && (
            <section aria-label="验收缺口">
              <p>本版验收标准 · {task.acceptanceCriteria || '尚未填写'}</p>
              <ul>{error.replace(/^还差 \d+ 项未达标，/, '').split('；').map((gap, index) => <li key={index}>{gap}</li>)}</ul>
              <p>请在任务中补齐标准和证据，待检查完成后重新验收。</p>
            </section>
          )}
        </Modal>
      )}
    </>
  );
}
