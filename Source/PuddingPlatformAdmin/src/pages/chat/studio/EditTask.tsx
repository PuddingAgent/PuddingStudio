import { TaskDependencyEditor, validateDependencies } from '@/components/tasks/TaskDependencyEditor';
import { dependencyError, type TaskDependencyFields } from '@/services/taskDagApi';
import { Form, Switch } from 'antd';
import { PolicyFields, grid } from '@/components/tasks/stageShared';
import React, { useState } from 'react';
import { Alert, Button, Input, Modal, Select } from 'antd';
import { updateTask } from '@/services/platform/api';
import { TASK_STATUS_LABELS, TASK_EXECUTION_WINDOW_LABELS } from '@/services/platform/taskStatus';
import type { TaskDto } from '../../workspace-tasks/types';
import { getAgentName } from '../utils/chatStateUtils';
import type { Studio } from './StudioContext';
import { TaskMarkdownEditor } from './TaskMarkdownEditor';

export function EditTask({ studio, task, close }: { studio: Studio; task: TaskDto; close: () => void }) {
  const [editing, edit] = useState(task);
  const [busy, setBusy] = useState(false);
  const [failed, setFailed] = useState('');
  const [dependencies, setDependencies] = useState<TaskDependencyFields>({});
  const save = async () => {
    if (studio.readOnly || !editing || busy || !editing.title.trim()) return;
    setBusy(true);
    try {
      const {
        version,
        title,
        description,
        priority,
        preferredAgentId,
        status,
      } = editing;
      await validateDependencies(studio.workspaceId, task.taskId, dependencies);
      const result = await updateTask(studio.workspaceId, task.taskId, {
        ...dependencies,
        parallelGroup: dependencies.parallelGroup === undefined ? undefined : dependencies.parallelGroup?.trim() || null,
        expectedVersion: version,
        title: title.trim(),
        description,
        acceptanceCriteria: editing.acceptanceCriteria,
        priority,
        preferredAgentId,
        dispatchPolicyTemplateId: editing.dispatchPolicyTemplateId ?? (task.dispatchPolicyTemplateId ? null : undefined),
        verificationRulePackIds: editing.verificationRulePackIds ?? [],
        autoDispatchEnabled: editing.autoDispatchEnabled,
        executionWindow: editing.executionWindow,
        status: status !== task.status ? status : undefined,
      });
      studio.remember(result);
      close();
    } catch (error) {
      setFailed(dependencyError(error) || '保存失败，任务可能已更新。可以重试或回列表刷新后重新编辑。');
    } finally {
      setBusy(false);
    }
  };
  return (
    <Modal
          title="编辑任务"
          width={680}
          open
          confirmLoading={busy}
          okText="保存"
          cancelText="取消"
          onOk={save}
          onCancel={() => !busy && close()}
          okButtonProps={{ disabled: studio.readOnly || !editing.title.trim() }}
          styles={{ body: { maxHeight: '70vh', overflow: 'auto' } }}
        >
          <div className="ps-stack">
            <label>
              任务名称
              <Input
                value={editing.title}
                maxLength={160}
                onChange={(e) => edit({ ...editing, title: e.target.value })}
              />
            </label>
            <TaskDependencyEditor workspace={studio.workspaceId} taskId={task.taskId} title={editing.title}
              value={dependencies} onChange={setDependencies} disabled={busy || studio.readOnly} />
            <Form layout="vertical" initialValues={task} disabled={busy || studio.readOnly}
              style={grid} onValuesChange={values => edit(old => ({ ...old, ...values }))}>
              <PolicyFields workspace={studio.workspaceId} eager />
              <Form.Item name="autoDispatchEnabled" label="自动推进" valuePropName="checked"><Switch /></Form.Item>
              <Form.Item name="executionWindow" label="执行窗口">
                <Select options={Object.entries(TASK_EXECUTION_WINDOW_LABELS).map(([value,label]) => ({value,label}))} />
              </Form.Item>
            </Form>
            <div>
              任务说明
              <TaskMarkdownEditor
                label="任务说明"
                studio={studio}
                value={editing.description}
                disabled={busy}
                onChange={(description) => edit({ ...editing, description })}
              />
            </div>
            <div>
              验收标准
              <TaskMarkdownEditor
                label="验收标准"
                studio={studio}
                value={editing.acceptanceCriteria}
                disabled={busy}
                placeholder="可以用任务清单列出验收条件"
                onChange={(acceptanceCriteria) =>
                  edit({ ...editing, acceptanceCriteria })
                }
              />
            </div>
            <span>首选智能体（不会发起指派）</span>
            <Select
              aria-label="首选智能体"
              placeholder="未指定"
              value={editing.preferredAgentId}
              options={studio.agents.map((a) => ({
                label: getAgentName(a),
                value: a.agentId,
                disabled: !a.isEnabled || a.isFrozen,
              }))}
              onChange={(id) => edit({ ...editing, preferredAgentId: id })}
            />
            <span>优先级</span>
            <Select
              aria-label="优先级"
              value={editing.priority}
              options={['紧急', '高', '普通', '低'].map((label, i) => ({
                label,
                value: 'p' + i,
              }))}
              onChange={(priority) => edit({ ...editing, priority })}
            />
            {task.allowedTransitions?.some((s) => !['Assigned', 'Reserved', 'Completed', 'Closed'].includes(s)) && (
              <>
                <span>任务状态</span>
                <Select
                  aria-label="任务状态"
                  value={editing.status}
                  options={[
                    task.status,
                    ...task.allowedTransitions.filter(
                      (value) =>
                        !['Assigned', 'Reserved', 'Completed', 'Closed'].includes(value),
                    ),
                  ].map((value) => ({
                    value,
                    label: TASK_STATUS_LABELS[value],
                  }))}
                  onChange={(status) => edit({ ...editing, status })}
                />
              </>
            )}
            {failed && (
              <Alert
                type="warning"
                message={failed}
                action={
                  <Button onClick={() => studio.open('tasks')}>返回列表</Button>
                }
              />
            )}
          </div>
    </Modal>
  );
}
