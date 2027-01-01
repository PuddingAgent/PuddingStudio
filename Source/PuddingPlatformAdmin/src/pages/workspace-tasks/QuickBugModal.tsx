import { MarkdownFormField } from '@/components/markdown/PuddingMarkdownEditor';
import type { TaskEditorSeed } from '@/components/tasks/TaskEditorWorkspace';
import { useTaskBoardStyles } from './styles';
import { ResponsiveModal as Modal } from '@/components/ResponsiveOverlay';
import React, { useEffect, useMemo, useState } from 'react';
import { BugOutlined } from '@ant-design/icons';
import { App, Button, Form, Input, Radio, Select, Space } from 'antd';
import { errorContent } from '@/components/RecoveryMessage';
import { createTask, type WorkspaceAgentDto } from '@/services/platform/api';
import {
  DEFECT_SEVERITY_META,
  DEFECT_SEVERITY_OPTIONS,
  formatTaskDisplayKey,
  taskTitleWithNumber,
} from '@/components/tasks/taskDisplay';
import {
  TASK_PRIORITY_LABELS,
  TASK_PRIORITY_WIRES,
  type TaskDefectSeverityWire,
  type TaskDto,
  type TaskModule,
  type TaskPriorityWire,
} from './types';



export const BUG_REPRO_TEMPLATE = [
  '### 复现步骤',
  '1. ',
  '2. ',
  '',
  '### 实际结果',
  '',
  '### 预期结果',
  '',
].join('\n');

interface QuickBugFormValues {
  title: string;
  defectSeverity: TaskDefectSeverityWire;
  priority: TaskPriorityWire;
  moduleId?: string;
  parentTaskId?: string;
  preferredAgentId?: string;
  description?: string;
}

export interface QuickBugModalProps {
  open: boolean;
  workspaceId: string;
  agents: WorkspaceAgentDto[];
  modules: TaskModule[];
  parentCandidates: TaskDto[];
  defaultSeverity?: TaskDefectSeverityWire;
  onClose: () => void;
  onExpand: (seed: TaskEditorSeed) => void;
  onCreated: (task: TaskDto) => void;
}

/** 快速提 Bug 弹窗：预选缺陷单、严重度 S0~S3、复现步骤模板、模块与关联父任务。 */
export const QuickBugModal: React.FC<QuickBugModalProps> = ({
  open,
  workspaceId,
  agents,
  modules,
  parentCandidates,
  defaultSeverity = 'major',
  onClose,
  onCreated,
  onExpand,
}) => {
  const { styles } = useTaskBoardStyles();
  const { message } = App.useApp();
  const [form] = Form.useForm<QuickBugFormValues>();
  const [pending, setPending] = useState(0);
  const [saving, setSaving] = useState(false);
  const [priorityTouched, setPriorityTouched] = useState(false);

  useEffect(() => {
    if (!open) return;
    setPriorityTouched(false);
    form.setFieldsValue({
      title: '',
      defectSeverity: defaultSeverity,
      priority: DEFECT_SEVERITY_META[defaultSeverity].defaultPriority,
      moduleId: undefined,
      parentTaskId: undefined,
      preferredAgentId: undefined,
      description: BUG_REPRO_TEMPLATE,
    });
  }, [open, defaultSeverity, form]);

  const moduleOptions = useMemo(
    () => modules.map((m) => ({ value: m.moduleId, label: m.name })),
    [modules],
  );
  const parentOptions = useMemo(
    () =>
      parentCandidates
        .filter((t) => !t.parentTaskId)
        .map((t) => ({
          value: t.taskId,
          label: taskTitleWithNumber(t),
        })),
    [parentCandidates],
  );
  const agentOptions = useMemo(
    () =>
      agents
        .filter((a) => a.isEnabled !== false && a.isFrozen !== true)
        .map((a) => ({
          value: a.agentId,
          label: a.displayName || a.name || a.agentId,
        })),
    [agents],
  );
  const priorityOptions = useMemo(
    () =>
      TASK_PRIORITY_WIRES.map((value) => ({
        value,
        label: TASK_PRIORITY_LABELS[value],
      })),
    [],
  );

  const handleSeverityChange = (severity: TaskDefectSeverityWire) => {
    if (!priorityTouched) {
      form.setFieldValue('priority', DEFECT_SEVERITY_META[severity].defaultPriority);
    }
  };

  const handleSubmit = async () => {
    if (saving || pending) return;
    let values: QuickBugFormValues;
    try {
      values = await form.validateFields();
    } catch {
      return;
    }
    setSaving(true);
    try {
      const saved = await createTask(workspaceId, {
        title: values.title.trim(),
        workItemKind: 'defect',
        defectSeverity: values.defectSeverity,
        priority: values.priority,
        moduleId: values.moduleId || undefined,
        parentTaskId: values.parentTaskId || undefined,
        preferredAgentId: values.preferredAgentId || undefined,
        description: values.description?.trim() || undefined,
        taskType: 'general',
        autoDispatchEnabled: false,
      });
      message.success(['已创建缺陷', formatTaskDisplayKey(saved)].filter(Boolean).join(' '));
      onCreated(saved);
      onClose();
    } catch (error) {
      message.error(errorContent(error, '创建缺陷失败，请重试'));
    } finally {
      setSaving(false);
    }
  };

  return (
    <Modal
      open={open}
      title={
        <Space wrap size={8} style={{ width: "100%", paddingRight: 24, justifyContent: "space-between" }}>
          <Space>
          <BugOutlined style={{ color: '#cf1322' }} />
          <span>快速提 Bug</span>
          </Space>
          <Button type="link" disabled={saving || !!pending} onClick={() => {
            const { moduleId, ...prefill } = form.getFieldsValue(true) as QuickBugFormValues;
            onExpand({ defaults: { workItemKind: 'defect', moduleId }, prefill, parentOptions });
            onClose();
          }}>
            在新标签页展开完整编辑
          </Button>
        </Space>
      }
      onCancel={() => {
        if (!saving) onClose();
      }}
      width="min(620px, 94vw)"
      destroyOnHidden
      footer={
        <Space>
          <Button disabled={saving} onClick={onClose}>
            取消
          </Button>
          <Button
            type="primary"
            danger
            loading={saving}
            disabled={!!pending}
            onClick={handleSubmit}
            data-testid="quick-bug-submit"
          >
            提交 Bug
          </Button>
        </Space>
      }
    >
      <Form
        form={form}
        layout="vertical"
        disabled={saving}
        onValuesChange={(changed: Partial<QuickBugFormValues>) => {
          if (changed.priority !== undefined) setPriorityTouched(true);
          if (changed.defectSeverity !== undefined) {
            handleSeverityChange(changed.defectSeverity);
          }
        }}
      >
        <Form.Item
          name="title"
          label="Bug 标题"
          rules={[{ required: true, whitespace: true, message: '请输入 Bug 标题' }]}
        >
          <Input
            autoFocus
            maxLength={160}
            placeholder="简洁描述问题现象，例如：任务列表展开后前置依赖未刷新"
          />
        </Form.Item>

        <Form.Item name="defectSeverity" label="严重度" rules={[{ required: true }]}>
          <Radio.Group
            optionType="button"
            buttonStyle="solid"
            options={DEFECT_SEVERITY_OPTIONS}
          />
        </Form.Item>

        <div className={styles.editorGrid2}>
          <Form.Item name="priority" label="优先级">
            <Select options={priorityOptions} />
          </Form.Item>
          <Form.Item name="preferredAgentId" label="指派给">
            <Select
              allowClear
              showSearch
              optionFilterProp="label"
              placeholder="可选，选择负责排查的智能体"
              options={agentOptions}
            />
          </Form.Item>
          <Form.Item name="moduleId" label="所属模块">
            <Select
              allowClear
              showSearch
              optionFilterProp="label"
              placeholder="可选，归类到具体模块"
              options={moduleOptions}
            />
          </Form.Item>
          <Form.Item name="parentTaskId" label="关联父任务">
            <Select
              allowClear
              showSearch
              optionFilterProp="label"
              placeholder="可选，关联到对应需求或任务"
              options={parentOptions}
            />
          </Form.Item>
        </div>

        <Form.Item name="description" label="复现步骤与预期说明" style={{ marginBottom: 4 }}>
          <MarkdownFormField workspaceId={workspaceId} variant="compact"
            label="复现步骤与预期说明" placeholder="描述复现步骤、实际现象与预期行为" disabled={saving} onPendingUploadsChange={setPending} />
        </Form.Item>
      </Form>
    </Modal>
  );
};

export default QuickBugModal;
