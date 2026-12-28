import { ResponsiveModal as Modal } from '@/components/ResponsiveOverlay';
import React, { useState } from 'react';
import { Alert, App, Button, Form, Select, Switch } from 'antd';
import { PolicyFields, grid } from '@/components/tasks/stageShared';
import {
  stageError,
  taskStageV2Api,
  type BatchPolicy,
  type BatchPolicyResult,
} from '@/services/taskStageV2Api';
import {
  TASK_PRIORITY_LABELS,
  TASK_EXECUTION_WINDOW_LABELS,
  type TaskDto,
} from './types';

type Values = Omit<BatchPolicy, 'taskIds' | 'autoDispatchEnabled'> & {
  advance?: 'start' | 'stop';
};
// Applying a template implicitly starts dispatch on the server. Preserve a mixed
// selection's switches when the user has only asked to change its template.
export function policyBatches(
  tasks: TaskDto[],
  { advance, ...values }: Values,
): BatchPolicy[] {
  const groups =
    !advance && values.dispatchPolicyTemplateId
      ? [
          tasks.filter((t) => !t.autoDispatchEnabled),
          tasks.filter((t) => t.autoDispatchEnabled),
        ]
      : [tasks];
  const batches: BatchPolicy[] = [];
  for (const group of groups) {
    for (let i = 0; i < group.length; i += 200) {
      batches.push({
        ...values,
        taskIds: group.slice(i, i + 200).map((t) => t.taskId),
        verificationRulePackIds: values.verificationRulePackIds?.length
          ? values.verificationRulePackIds
          : undefined,
        autoDispatchEnabled: advance
          ? advance === 'start'
          : values.dispatchPolicyTemplateId
            ? group[0].autoDispatchEnabled
            : undefined,
      });
    }
  }
  return batches;
}

export function BatchPolicyDialog({
  workspace,
  tasks,
  close,
  done,
}: {
  workspace: string;
  tasks: TaskDto[];
  close: () => void;
  done: (ids: string[]) => void;
}) {
  const { message, modal } = App.useApp();
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState('');
  async function submit({ advance, ...values }: Values) {
    if (saving || !tasks.length) return;
    if (
      !advance &&
      !values.initializeStages &&
      !values.dispatchPolicyTemplateId &&
      !values.priority &&
      !values.executionWindow &&
      !values.verificationRulePackIds?.length
    ) {
      setError('请至少选择一项要修改的设置。');
      return;
    }
    const api = taskStageV2Api(workspace);
    setSaving(true);
    setError('');
    let updated = 0,
      skipped = 0;
    const processed: string[] = [];
    const details: BatchPolicyResult['results'] = [];
    try {
      for (const batch of policyBatches(tasks, { advance, ...values })) {
        const { taskIds } = batch;
        const result = await api.batchPolicy(batch);
        updated += result.updatedCount;
        skipped += result.skippedCount;
        const failed = result.results.filter(
          (r) => r.skipped || r.updated === false,
        );
        details.push(...failed);
        if (!result.skippedCount || failed.length === result.skippedCount)
          processed.push(
            ...taskIds.filter((id) => !failed.some((r) => r.taskId === id)),
          );
      }
      const title = '已更新 ' + updated + ' 张任务，跳过 ' + skipped + ' 张';
      if (skipped)
        modal.warning({
          title,
          okText: '返回列表核对',
          content: (
            <>
              请核对跳过的任务状态和权限后再试。
              {details.map((item) => (
                <div key={item.taskId}>
                  {tasks.find((t) => t.taskId === item.taskId)?.title} ·{' '}
                  {stageError({ code: item.code })}
                </div>
              ))}
            </>
          ),
        });
      else message.success(title);
      done(processed);
    } catch (e) {
      if (processed.length) {
        message.warning(
          '已更新 ' + updated + ' 张，后续操作中断。请刷新后核对剩余任务。',
        );
        done(processed);
      } else setError(stageError(e));
    } finally {
      setSaving(false);
    }
  }
  return (
    <Modal
      open
      title={'批量设置调度策略模板 · ' + tasks.length + ' 张任务'}
      onCancel={() => !saving && close()}
      footer={null}
    >
      <p>
        未选择的设置将保持原值。需要自动调研积压任务时，请同时选择“开启自主推进”。
      </p>
      <p>更换模板或重新初始化会重建阶段。选择规则包将替换原有附加规则包。</p>
      <Form<Values>
        name="taskBatchPolicy"
        layout="vertical"
        disabled={saving}
        onFinish={submit}
      >
        <div style={grid}>
          <PolicyFields workspace={workspace} batch eager />
          <Form.Item name="priority" label="优先级">
            <Select
              allowClear
              placeholder="保持原值"
              options={Object.entries(TASK_PRIORITY_LABELS).map(
                ([value, label]) => ({ value, label }),
              )}
            />
          </Form.Item>
          <Form.Item name="advance" label="自动推进">
            <Select
              allowClear
              placeholder="保持原值"
              options={[
                { value: 'start', label: '开启自主推进' },
                { value: 'stop', label: '暂停自主推进' },
              ]}
            />
          </Form.Item>
          <Form.Item name="executionWindow" label="执行窗口">
            <Select
              allowClear
              placeholder="保持原值"
              options={Object.entries(TASK_EXECUTION_WINDOW_LABELS).map(
                ([value, label]) => ({ value, label }),
              )}
            />
          </Form.Item>
          <Form.Item
            name="initializeStages"
            label="立即初始化六阶段"
            valuePropName="checked"
          >
            <Switch />
          </Form.Item>
        </div>
        {error && <Alert type="warning" message={error} />}
        <Button type="primary" htmlType="submit" loading={saving}>
          应用到所选任务
        </Button>
      </Form>
    </Modal>
  );
}
