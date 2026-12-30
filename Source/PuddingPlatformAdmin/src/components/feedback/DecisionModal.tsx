import { Form, Input, Radio } from 'antd';
import React from 'react';
import { ResponsiveModal } from '@/components/ResponsiveOverlay';
import type { TaskDto } from '@/contracts/tasks';
import type { FeedbackTarget } from '@/services/artifactsApi';
import { submitFeedbackDecision } from '@/services/feedbackApi';
import { taskTitleWithNumber } from '../tasks/taskNumber';
import { useScreenshot, VersionPicker } from './FeedbackFields';

export const decisionLabels = {
  accept: '确认立项',
  need_info: '追问',
  reject: '暂不处理',
  passed: '复测通过',
  rejected: '打回',
};
export type Decision = keyof typeof decisionLabels;

interface DecisionValues {
  reason?: string;
  release?: FeedbackTarget;
  targetKind?: 'defect' | 'requirement';
}

export default function DecisionModal({
  workspaceId, task, decision, onClose, onSuccess,
}: {
  workspaceId: string;
  task: TaskDto;
  decision: Decision;
  onClose: () => void;
  onSuccess: () => void;
}) {
  const [form] = Form.useForm<DecisionValues>();
  const image = useScreenshot(workspaceId, onSuccess);
  const prompt = decision === 'need_info' ? '需要补充哪些信息？'
    : decision === 'reject' ? '暂不处理的原因' : '复测失败说明';
  const convert = decision === 'accept' && task.workItemKind === 'issue';

  const submit = (values: DecisionValues) => image.submit(
    async () => {
      const reason = values.reason?.trim() ?? '';
      const body = decision === 'accept'
        ? { action: decision, targetKind: convert ? values.targetKind : undefined }
        : decision === 'need_info' || decision === 'reject'
          ? { action: decision, reason }
          : decision === 'passed'
            ? { decision, fixedInReleaseId: values.release?.foundInReleaseId }
            : { decision, reason };
      await submitFeedbackDecision(workspaceId, task, body);
      return task;
    },
    '复测失败截图',
    () => decision === 'need_info' ? '已发送追问' : '已提交处理结果',
  );
  return (
    <ResponsiveModal
      open title={decisionLabels[decision]}
      onCancel={image.saved ? onSuccess : onClose}
      maskClosable={false} closable={!image.busy} keyboard={!image.busy}
      cancelText={image.saved ? '关闭' : '取消'}
      cancelButtonProps={{ disabled: image.busy }}
      confirmLoading={image.busy}
      okText={image.saved ? '重试上传' : '确认提交'}
      onOk={() => form.submit()}
    >
      <p style={{ overflowWrap: 'anywhere' }}>{taskTitleWithNumber(task)}</p>
      <Form<DecisionValues>
        form={form} layout="vertical" onFinish={submit}
        disabled={image.busy || !!image.saved}
        onPaste={decision === 'rejected' ? image.onPaste : undefined}
      >
        {convert && (
          <Form.Item label="立项类型" name="targetKind" rules={[{ required: true, message: '请选择立项类型' }]}>
            <Radio.Group options={[{ label: '转为缺陷', value: 'defect' }, { label: '转为需求', value: 'requirement' }]} />
          </Form.Item>
        )}
        {decision === 'passed' && (
          <Form.Item name="release" label="修复版本">
            <VersionPicker workspaceId={workspaceId} releaseOnly />
          </Form.Item>
        )}
        {decision !== 'accept' && decision !== 'passed' && (
          <Form.Item label={prompt} name="reason" rules={[{ required: true, whitespace: true, message: '请填写说明后再提交' }]}>
            <Input.TextArea rows={4} />
          </Form.Item>
        )}
        {decision === 'rejected' && <Form.Item>{image.field}</Form.Item>}
        {image.saveAlert}
      </Form>
    </ResponsiveModal>
  );
}
