import { ResponsiveModal as Modal } from '@/components/ResponsiveOverlay';
import React, { useEffect, useState } from 'react';
import { Button, Input, Radio, Select, Space, Typography } from 'antd';
import type { WorkspaceAgentDto } from '@/services/platform/api';
import { useTaskConflicts } from './TaskConflicts';
import type { TaskDto, WindowDecisionWire } from './types';

const { Text } = Typography;

// ─── 指派/执行对话框（必选 agentId；RunNow 高峰二选一）──────────────────

export function AssignmentModal({
  workspaceId,
  open,
  mode,
  task,
  agents,
  onCancel,
  onSubmit,
}: {
  workspaceId: string;
  open: boolean;
  mode: 'assign' | 'runNow';
  task: TaskDto | null;
  agents: WorkspaceAgentDto[];
  onCancel: () => void;
  onSubmit: (agentId: string, windowDecision?: WindowDecisionWire) => void;
}) {
  const [agentId, setAgentId] = useState<string | undefined>(undefined);
  const [windowDecision, setWindowDecision] = useState<WindowDecisionWire>(
    'deferred_peak_window',
  );
  const [submitting, setSubmitting] = useState(false);
  const conflicts = useTaskConflicts(workspaceId, open ? task?.taskId : null, task?.version);

  useEffect(() => {
    if (open) {
      setAgentId(undefined);
      setWindowDecision('deferred_peak_window');
    }
  }, [open]);

  const enabledAgents = agents.filter(
    (agent) => agent.isEnabled !== false && agent.isFrozen !== true,
  );
  const options = enabledAgents.map((agent) => ({
    value: agent.agentId,
    label: agent.displayName || agent.name || agent.agentId,
  }));

  const submit = async () => {
    if (!agentId) return;
    setSubmitting(true);
    try {
      if (await conflicts.beforeSubmit()) {
        await onSubmit(agentId, mode === 'runNow' ? windowDecision : undefined);
      }
    } finally {
      setSubmitting(false);
    }
  };

  return (
    <Modal
      title={mode === 'assign' ? '指派任务' : '执行任务'}
      open={open}
      onCancel={onCancel}
      onOk={submit}
      okText={mode === 'assign' ? '指派' : '执行'}
      cancelText="取消"
      confirmLoading={submitting}
      okButtonProps={{ disabled: !agentId || !task || conflicts.disabled }}
    >
      {task && (
        <div style={{ marginBottom: 12 }}>
          <Text strong>{task.title}</Text>
        </div>
      )}
      <Space direction="vertical" style={{ width: '100%' }}>
        <div>
          {conflicts.warning(true)}
          <Text>目标智能体（必选）</Text>
          <Select
            showSearch
            optionFilterProp="label"
            placeholder="选择智能体"
            style={{ width: '100%', marginTop: 4 }}
            options={options}
            value={agentId}
            onChange={setAgentId}
          />
        </div>
        {mode === 'runNow' && (
          <>
            <div>
              <Text>高峰窗口策略</Text>
              <Radio.Group
                style={{ display: 'block', marginTop: 4 }}
                value={windowDecision}
                onChange={(e) =>
                  setWindowDecision(e.target.value as WindowDecisionWire)
                }
              >
                <Space direction="vertical">
                  <Radio value="deferred_peak_window">等待空闲时段</Radio>
                  <Radio value="allowed_explicit_override">本次高峰运行</Radio>
                </Space>
              </Radio.Group>
            </div>
            <Text type="secondary" style={{ fontSize: 12 }}>
              提示：当前版本仅记录 windowDecision，峰谷执行判定由 TB-05/TB-07
              接入后生效。
            </Text>
          </>
        )}
      </Space>
    </Modal>
  );
}

export function MarkFailedModal(props: React.ComponentProps<typeof MarkFailedForm>) {
  return (
    <Modal title="标记失败" open={props.task !== null} onCancel={props.onCancel} footer={null}>
      <MarkFailedForm {...props} />
    </Modal>
  );
}

function MarkFailedForm({
  task,
  onCancel,
  onSubmit,
}: {
  task: TaskDto | null;
  onCancel: () => void;
  onSubmit: (reason: string) => void;
}) {
  const [reason, setReason] = useState('');

  useEffect(() => {
    setReason('');
  }, [task]);

  return (
    <>
      <div style={{ marginBottom: 8 }}>
        <Text strong>{task?.title}</Text>
      </div>
      <Input.TextArea
        rows={3}
        placeholder="失败原因（必填）"
        value={reason}
        onChange={(e) => setReason(e.target.value)}
      />
      <Space
        style={{ marginTop: 12, justifyContent: 'flex-end', width: '100%' }}
      >
        <Button onClick={onCancel}>取消</Button>
        <Button
          type="primary"
          danger
          disabled={!reason.trim()}
          onClick={() => onSubmit(reason.trim())}
        >
          标记失败
        </Button>
      </Space>
    </>
  );
}
