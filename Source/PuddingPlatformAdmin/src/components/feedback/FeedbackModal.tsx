import { Form, Input, Radio, Select } from 'antd';
import React, { useState } from 'react';
import { ResponsiveModal } from '@/components/ResponsiveOverlay';
import type { CreateTaskRequest, TaskDefectSeverityWire } from '@/contracts/tasks';
import type { WorkspaceRole } from '@/contracts/workspaceRole';
import type { FeedbackTarget } from '@/services/artifactsApi';
import { createTask } from '@/services/domains/workspaces/tasks';
import { formatTaskDisplayKey } from '../tasks/taskNumber';
import { useScreenshot, VersionPicker } from './FeedbackFields';

interface FeedbackValues {
  title: string;
  kind: 'bug' | 'suggestion';
  severity: TaskDefectSeverityWire;
  description: string;
  target?: FeedbackTarget;
}

const severityLabels: Record<TaskDefectSeverityWire, string> = {
  blocker: 'S0 致命',
  critical: 'S1 严重',
  major: 'S2 一般',
  minor: 'S3 轻微',
};

export function feedbackRequest(
  workspaceRole: WorkspaceRole,
  values: FeedbackValues,
  clientRequestId: string,
): CreateTaskRequest {
  const { title, kind, severity, target, description } = values;
  const defect = workspaceRole === 'qa' && kind === 'bug';
  // 问题单没有专属严重度列，将报告人的分类和版本也保留在正文中，供分诊参考。
  return {
    clientRequestId,
    title: title.trim(),
    workItemKind: defect ? 'defect' : 'issue',
    ...(defect && { defectSeverity: severity }),
    description: [
      kind === 'bug' ? 'Bug 报告 · ' + severityLabels[severity] : '需求建议',
      target && '发现版本：' + target.label,
      target?.commitSha && '代码提交：' + target.commitSha,
      description.trim(),
    ].filter(Boolean).join('\n\n'),
    foundInReleaseId: target?.foundInReleaseId,
    foundInArtifactId: target?.foundInArtifactId,
    commitSha: target?.commitSha,
  };
}

export default function FeedbackModal({
  workspaceId, workspaceRole, target, onClose, onSuccess,
}: {
  workspaceId: string;
  workspaceRole: WorkspaceRole;
  target?: FeedbackTarget;
  onClose: () => void;
  onSuccess: () => void;
}) {
  const [form] = Form.useForm<FeedbackValues>();
  const bug = Form.useWatch('kind', form) !== 'suggestion';
  const image = useScreenshot(workspaceId, onSuccess);
  const [requestId] = useState(() => crypto.randomUUID?.() ?? crypto.getRandomValues(new Uint32Array(4)).join('-'));
  if (workspaceRole === 'viewer') return null;

  const submit = (values: FeedbackValues) => image.submit(
    () => createTask(workspaceId, feedbackRequest(workspaceRole, values, requestId)),
    '反馈截图',
    task => task.triageState === 'accepted'
      ? `已提交反馈 ${formatTaskDisplayKey(task)}`
      : `已进入待分诊池 ${formatTaskDisplayKey(task)}，开发审核立项后安排处理。`,
  );

  return (
    <ResponsiveModal
      open title="提交反馈 / Bug" width={560}
      onCancel={image.saved ? onSuccess : onClose}
      maskClosable={false} closable={!image.busy} keyboard={!image.busy}
      cancelText={image.saved ? '关闭' : '取消'}
      cancelButtonProps={{ disabled: image.busy }}
      confirmLoading={image.busy}
      okText={image.saved ? '重试上传' : '提交反馈'}
      onOk={() => form.submit()}
    >
      <Form<FeedbackValues>
        form={form}
        initialValues={{ kind: 'bug', severity: 'major', target }}
        layout="vertical"
        disabled={image.busy || !!image.saved}
        onFinish={submit}
        onPaste={image.onPaste}
      >
        <Form.Item label="标题" name="title" rules={[{ required: true, whitespace: true, message: '请概括遇到的问题或建议' }]}>
          <Input maxLength={180} placeholder="简要概括问题或建议" />
        </Form.Item>
        <Form.Item label="类型" name="kind">
          <Radio.Group options={[{ label: 'Bug 报告', value: 'bug' }, { label: '需求建议', value: 'suggestion' }]} />
        </Form.Item>
        <Form.Item label="发现版本" name="target">
          <VersionPicker workspaceId={workspaceId} />
        </Form.Item>
        {bug && <Form.Item label="严重度" name="severity">
          <Select options={Object.entries(severityLabels).map(([value, label]) => ({ value, label }))} />
        </Form.Item>}
        <Form.Item
          label={bug ? '复现步骤' : '建议说明'} name="description"
          rules={[{ required: true, whitespace: true, message: bug ? '请描述如何重现问题' : '请补充建议说明' }]}
        >
          <Input.TextArea rows={4} placeholder={bug ? '操作步骤、实际结果和预期结果，可粘贴截图' : '希望改善什么？'} />
        </Form.Item>
        <Form.Item>{image.field}</Form.Item>
        {image.saveAlert}
      </Form>
    </ResponsiveModal>
  );
}
