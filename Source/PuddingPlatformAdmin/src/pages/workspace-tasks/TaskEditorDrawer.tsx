import { TaskDependencyEditor, validateDependencies } from '@/components/tasks/TaskDependencyEditor';
import { dependencyError, type TaskDependencyFields } from '@/services/taskDagApi';
import { policyChanges } from '@/components/tasks/stagePolicy';
import { PolicyFields } from '@/components/tasks/stageShared';
import { errorContent } from '@/components/RecoveryMessage';
import {
  App,
  AutoComplete,
  Button,
  Collapse,
  DatePicker,
  Drawer,
  Form,
  Input,
  InputNumber,
  Modal,
  Segmented,
  Select,
  Space,
  Switch,
  Typography,
} from 'antd';
import React, { useEffect, useState } from 'react';
import dayjs, { type Dayjs } from 'dayjs';
import {
  createTask,
  getTask,
  updateTask,
  type WorkspaceAgentDto,
} from '@/services/platform/api';
import { launchTask } from '@/services/platform/taskLaunch';
import { taskOrganization } from '@/services/platform/taskOrganizationApi';
import { planIntent, resolveScopes, taskDraft } from './taskIntent';
import { kindNames } from './workbench';
import { DEFECT_SEVERITY_OPTIONS } from '@/components/tasks/taskDisplay';
import { useTaskBoardStyles } from './styles';
import { TaskMarkdown } from './TaskMarkdown';
import {
  parseTaskError,
  TASK_EXECUTION_WINDOW_WIRES,
  TASK_EXECUTION_WINDOW_LABELS,
  TASK_PRIORITY_WIRES,
  TASK_PRIORITY_LABELS,
  type CreateTaskRequest,
  type PatchTaskRequest,
  type TaskDefectSeverityWire,
  type TaskDto,
  type TaskModule,
  type TaskExecutionWindowWire,
  type TaskPriorityWire,
} from './types';

const { TextArea } = Input;
const { Text } = Typography;
type CreationMode = 'staged' | 'launch' | 'scheduled' | 'todo';

interface TaskFormValues {
  dispatchPolicyTemplateId?: string | null;
  verificationRulePackIds?: string[];
  title: string;
  workItemKind?: CreateTaskRequest['workItemKind'];
  defectSeverity?: TaskDefectSeverityWire;
  description?: string;
  acceptanceCriteria?: string;
  repositoryId?: string;
  writeScopes?: string;
  worktree?: string;
  branch?: string;
  priority: TaskPriorityWire;
  executionWindow: TaskExecutionWindowWire;
  preferredAgentId?: string;
  taskType: string;
  requiredCapabilityIds?: string[];
  requiredProviderId?: string;
  requiredModelId?: string;
  allowAgentFallback: boolean;
  autoDispatchEnabled: boolean;
  notBeforeUtc?: Dayjs;
  dueAtUtc?: Dayjs;
  sortOrder?: number;
}

export interface TaskEditorDrawerProps {
  open: boolean;
  workspaceId: string;
  /** null = 新建模式；否则编辑模式 */
  task: TaskDto | null;
  defaults?: Pick<CreateTaskRequest, 'workItemKind' | 'moduleId' | 'milestoneId'>;
  /** 只在新建时解析消息，资源引用仍使用结构化预填。 */
  draftText?: string;
  prefill?: { title?: string; description?: string; acceptanceCriteria?: string };
  agents: WorkspaceAgentDto[];
  onClose: () => void;
  onSaved: (task: TaskDto) => void;
}

interface ConflictState {
  actualVersion: number;
}

function writeFields(task: TaskDto | null) {
  return {
    repositoryId: task?.repositoryId ?? '',
    writeScopes: task?.writeScopes?.join('\n') ?? '',
    worktree: task?.worktree ?? '',
    branch: task?.branch ?? '',
  };
}

function hasAdvancedValues(task: TaskDto | null): boolean {
  if (!task) return false;
  return Boolean(
    Object.values(writeFields(task)).some(Boolean) ||
      (task.requiredCapabilityIds?.length ?? 0) > 0 ||
      task.requiredProviderId ||
      task.requiredModelId ||
      task.notBeforeUtc ||
      task.dueAtUtc ||
      task.sortOrder !== 0 ||
      task.allowAgentFallback === false,
  );
}

/** 新建/编辑表单；PATCH CAS；409 冲突保留草稿（ST-08A.3）。 */
export const TaskEditorDrawer: React.FC<TaskEditorDrawerProps> = ({
  open,
  workspaceId,
  task,
  defaults,
  draftText,
  prefill,
  agents,
  onClose,
  onSaved,
}) => {
  const { message } = App.useApp();
  const { styles } = useTaskBoardStyles();
  const [form] = Form.useForm<TaskFormValues>();
  const [saving, setSaving] = useState(false);
  const [conflict, setConflict] = useState<ConflictState | null>(null);
  const [refreshedTask, setRefreshedTask] = useState<TaskDto>();
  const baseline = refreshedTask ?? task;
  const baselineVersion = baseline?.version ?? 0;
  const [descMode, setDescMode] = useState<'edit' | 'preview'>('edit');
  const [criteriaMode, setCriteriaMode] = useState<'edit' | 'preview'>('edit');
  const [advancedOpen, setAdvancedOpen] = useState<string[]>([]);

  const [dependencies, setDependencies] = useState<TaskDependencyFields>({});
  const watchedTitle = Form.useWatch('title', form);
  const watchedKind = Form.useWatch('workItemKind', form);
  const watchedDescription = Form.useWatch('description', form);
  const watchedCriteria = Form.useWatch('acceptanceCriteria', form);

  const isEdit = task !== null;
  const draft = React.useMemo(() => draftText ? taskDraft(draftText) : undefined, [draftText]);
  const initialKind = draft?.workItemKind ?? defaults?.workItemKind ?? 'task';
  const kind = isEdit ? task.workItemKind : watchedKind ?? initialKind;
  const isDefect = kind === 'defect';
  const canStage = kind === 'requirement' || isDefect;
  const [mode, setMode] = useState<CreationMode>('staged');
  const [modules, setModules] = useState<TaskModule[]>([]);
  const [selectedModule, setSelectedModule] = useState<string>();
  const [moduleError, setModuleError] = useState(false);
  const [refresh, reload] = React.useReducer(n => n + 1, 0);
  const [scopeText, setScopeText] = useState('');
  const providerId = Form.useWatch('requiredProviderId', form);
  // Only scheduler-specific settings prevent direct launch. Selecting a model or agent never changes modes.
  const hasPolicy = Form.useWatch((values: TaskFormValues) => Boolean(
    values.dispatchPolicyTemplateId || values.notBeforeUtc || values.sortOrder ||
    values.verificationRulePackIds?.length ||
    (values.executionWindow && values.executionWindow !== 'inherit')
  ), form);
  const configured = hasPolicy || !!dependencies.dependsOnTaskIds?.length || !!dependencies.parallelGroup?.trim();
  const scheduled = !isEdit && mode === 'scheduled';
  const staged = !isEdit && !configured && canStage && mode === 'staged';
  const launch = !isEdit && !configured && !scheduled && !staged && mode !== 'todo';
  const scopes = resolveScopes(scopeText, modules, selectedModule);
  const submitting = React.useRef(false);
  const submission = React.useRef<{ input: string; id: string } | null>(null);

  useEffect(() => {
    submission.current = null;
  }, [open, workspaceId, draftText]);

  useEffect(() => {
    if (!open || !staged) return;
    let live = true;
    setModules([]);
    setModuleError(false);
    void taskOrganization(workspaceId).modules.list().then(items => {
      if (live) setModules(Array.isArray(items) ? items : []);
    }).catch(() => {
      if (live) setModuleError(true);
    });
    return () => { live = false; };
  }, [open, staged, workspaceId, refresh]);

  useEffect(() => {
    setRefreshedTask(undefined);
    if (!open) return;
    setDependencies({});
    setMode('staged');
    setSelectedModule(defaults?.moduleId);
    setScopeText('');
    setDescMode('edit');
    setCriteriaMode('edit');
    setAdvancedOpen(hasAdvancedValues(task) ? ['advanced'] : []);
    if (task) {
      form.setFieldsValue({
        title: task.title,
        workItemKind: task.workItemKind,
        defectSeverity: task.defectSeverity,
        description: task.description,
        acceptanceCriteria: task.acceptanceCriteria,
        ...writeFields(task),
        priority: task.priority,
        executionWindow: task.executionWindow,
        preferredAgentId: task.preferredAgentId,
        taskType: task.taskType,
        requiredCapabilityIds: task.requiredCapabilityIds,
        requiredProviderId: task.requiredProviderId,
        requiredModelId: task.requiredModelId,
        allowAgentFallback: task.allowAgentFallback,
        dispatchPolicyTemplateId: task.dispatchPolicyTemplateId,
        verificationRulePackIds: task.verificationRulePackIds ?? [],
        autoDispatchEnabled: task.autoDispatchEnabled,
        notBeforeUtc: task.notBeforeUtc ? dayjs(task.notBeforeUtc) : undefined,
        dueAtUtc: task.dueAtUtc ? dayjs(task.dueAtUtc) : undefined,
        sortOrder: task.sortOrder,
      });
    } else {
      form.setFieldsValue({
        title: draft?.title ?? prefill?.title ?? '',
        workItemKind: initialKind,
        defectSeverity: initialKind === 'defect' ? 'major' : undefined,
        description: draft?.description ?? prefill?.description,
        acceptanceCriteria: prefill?.acceptanceCriteria,
        ...writeFields(null),
        priority: 'p3',
        executionWindow: 'inherit',
        preferredAgentId: undefined,
        taskType: 'general',
        requiredCapabilityIds: [],
        requiredProviderId: undefined,
        requiredModelId: undefined,
        allowAgentFallback: true,
        dispatchPolicyTemplateId: undefined,
        verificationRulePackIds: [],
        autoDispatchEnabled: false,
        notBeforeUtc: undefined,
        dueAtUtc: undefined,
        sortOrder: 0,
      });
    }
    setConflict(null);
  }, [open, task, form, defaults, draft, initialKind, prefill, workspaceId]);

  const buildBody = (values: TaskFormValues) => ({
    ...dependencies,
    parallelGroup: dependencies.parallelGroup === undefined ? undefined : dependencies.parallelGroup?.trim() || null,
    title: values.title.trim(),
    repositoryId: values.repositoryId?.trim() ?? '',
    worktree: values.worktree?.trim() ?? '',
    branch: values.branch?.trim() ?? '',
    writeScopes: (values.writeScopes ?? '').split(/\r?\n/).map(s => s.trim()).filter(Boolean),
    description: values.description?.trim() || undefined,
    acceptanceCriteria: values.acceptanceCriteria?.trim() || undefined,
    defectSeverity: isDefect ? values.defectSeverity : undefined,
    priority: values.priority,
    executionWindow: values.executionWindow,
    preferredAgentId: values.preferredAgentId || undefined,
    taskType: values.taskType?.trim().toLowerCase() || 'general',
    requiredCapabilityIds: Array.from(
      new Set(
        (values.requiredCapabilityIds ?? [])
          .map((value) => value.trim())
          .filter(Boolean),
      ),
    ),
    requiredProviderId: values.requiredProviderId?.trim() || undefined,
    requiredModelId: values.requiredModelId?.trim() || undefined,
    allowAgentFallback: values.allowAgentFallback,
    ...policyChanges(baseline ?? {}, values),
    autoDispatchEnabled: isEdit ? values.autoDispatchEnabled : scheduled,
    notBeforeUtc: values.notBeforeUtc?.toISOString(),
    dueAtUtc: values.dueAtUtc?.toISOString(),
    sortOrder: values.sortOrder ?? 0,
  });

  const doSave = async (values: TaskFormValues, expectedVersion: number) => {
    if (isEdit && task) {
      await validateDependencies(workspaceId, task.taskId, dependencies);
      const body: PatchTaskRequest = {
        expectedVersion,
        ...buildBody(values),
      };
      return await updateTask(workspaceId, task.taskId, body);
    }
    const body: CreateTaskRequest = { ...buildBody(values), ...defaults, workItemKind: values.workItemKind };
    if (!launch) {
      const payload = staged ? planIntent({
        title: body.title, description: body.description, acceptanceCriteria: body.acceptanceCriteria,
        workItemKind: body.workItemKind, defectSeverity: body.defectSeverity,
        priority: body.priority, moduleId: selectedModule, milestoneId: body.milestoneId,
        writeScopes: scopes,
      }) : body;
      // 比较最终提交内容，包含模块解析后的范围。失败时保留本次标识供原表单重试。
      const input = JSON.stringify(payload);
      if (submission.current?.input !== input) {
        const bytes = crypto.getRandomValues(new Uint8Array(16));
        submission.current = { input, id: Array.from(bytes, b => b.toString(16).padStart(2, '0')).join('') };
      }
      return createTask(workspaceId, { ...payload, clientRequestId: submission.current.id });
    }
    const { task: saved, sessionId, agentId, assignmentId, dispatchStatus } = await launchTask(workspaceId, body);
    if (dispatchStatus === 'dead') message.warning('单据已创建，派发失败。请在详情中联系负责人，无需重复创建。');
    else if (dispatchStatus === 'sent') message.success('单据已交给负责人');
    else message.info('单据已创建，正在等待派发。可在详情中查看进度。');
    return { ...saved, ownerChat: { sessionId, agentId, assignmentId } };
  };

  const handleSave = async () => {
    if (submitting.current) return;
    submitting.current = true;
    let values: TaskFormValues;
    try {
      values = await form.validateFields();
    } catch {
      submitting.current = false;
      return;
    }
    setSaving(true);
    try {
      const saved = await doSave(values, baselineVersion);
      if (!launch) message.success(isEdit ? '已保存' : staged ? '已创建任务，可在任务详情中查看调研进度' : '已创建');
      onSaved(saved);
      onClose();
    } catch (error) {
      const parsed = parseTaskError(error);
      if (parsed.body?.code === 'task.version_conflict') {
        const actualVersion =
          parsed.body.actualVersion ?? parsed.body.version ?? 0;
        setConflict({ actualVersion });
      } else {
        message.error(dependencyError(error) || errorContent(error, '保存失败'));
      }
    } finally {
      submitting.current = false;
      setSaving(false);
    }
  };

  const handleConflictUseServer = async () => {
    if (!task) return;
    try {
      const serverTask = await getTask(workspaceId, task.taskId);
      setDependencies({});
      setRefreshedTask(serverTask);
      form.setFieldsValue({
        title: serverTask.title,
        description: serverTask.description,
        acceptanceCriteria: serverTask.acceptanceCriteria,
        ...writeFields(serverTask),
        priority: serverTask.priority,
        executionWindow: serverTask.executionWindow,
        preferredAgentId: serverTask.preferredAgentId,
        taskType: serverTask.taskType,
        requiredCapabilityIds: serverTask.requiredCapabilityIds,
        requiredProviderId: serverTask.requiredProviderId,
        requiredModelId: serverTask.requiredModelId,
        allowAgentFallback: serverTask.allowAgentFallback,
        dispatchPolicyTemplateId: serverTask.dispatchPolicyTemplateId,
        verificationRulePackIds: serverTask.verificationRulePackIds ?? [],
        autoDispatchEnabled: serverTask.autoDispatchEnabled,
        notBeforeUtc: serverTask.notBeforeUtc
          ? dayjs(serverTask.notBeforeUtc)
          : undefined,
        dueAtUtc: serverTask.dueAtUtc ? dayjs(serverTask.dueAtUtc) : undefined,
        sortOrder: serverTask.sortOrder,
      });
      setConflict(null);
      message.info('已加载服务端最新版本，请检查后重新保存');
    } catch (error) {
      message.error(errorContent(error, '加载失败'));
    }
  };

  const handleConflictRetryWithMine = async () => {
    if (!conflict) return;
    let values: TaskFormValues;
    try {
      values = await form.validateFields();
    } catch {
      return;
    }
    setSaving(true);
    try {
      const saved = await doSave(values, conflict.actualVersion);
      message.success('已保存');
      onSaved(saved);
      setConflict(null);
      onClose();
    } catch (error) {
      const parsed = parseTaskError(error);
      if (parsed.body?.code === 'task.version_conflict') {
        setConflict({
          actualVersion: parsed.body.actualVersion ?? parsed.body.version ?? 0,
        });
      } else {
        message.error(dependencyError(error) || errorContent(error, '保存失败'));
      }
    } finally {
      setSaving(false);
    }
  };

  const priorityOptions = TASK_PRIORITY_WIRES.map((value) => ({
    value,
    label: TASK_PRIORITY_LABELS[value],
  }));
  const windowOptions = TASK_EXECUTION_WINDOW_WIRES.map((value) => ({
    value,
    label: TASK_EXECUTION_WINDOW_LABELS[value],
  }));
  const available = agents.filter(a => a.lifecycle !== 'TaskBound' && a.isEnabled !== false && !a.isFrozen);
  const choices = (values: (string | undefined)[]) =>
    Array.from(new Set(values.filter((id): id is string => !!id)), value => ({ value }));
  const agentOptions = available.map((agent) => ({
    value: agent.agentId,
    label: agent.displayName || agent.name || agent.agentId,
  }));

  return (
    <>
      <Drawer
        title={isEdit ? '编辑任务' : '新建任务'}
        open={open}
        onClose={() => { if (!saving) onClose(); }}
        width="min(640px, 92vw)"
        extra={
          <Space>
            <Button disabled={saving} onClick={onClose}>取消</Button>
            <Button type="primary" loading={saving} onClick={handleSave}>
              {isEdit ? '保存' : staged ? '创建并开始调研' : launch ? '创建并交由智能体处理' : scheduled || configured ? '按设置创建' : '仅创建待办'}
            </Button>
          </Space>
        }
      >
        <Form
          form={form}
          disabled={saving}
          layout="vertical"
          initialValues={{
            priority: 'p3',
            executionWindow: 'inherit',
            taskType: 'general',
            allowAgentFallback: true,
            autoDispatchEnabled: false,
            sortOrder: 0,
          }}
        >
          {!isEdit && <Form.Item label="启动方式" extra={configured
            ? '如需立即启动，请先清空前置依赖、并行组、调度策略和时间限制。'
            : scheduled ? '创建后由系统根据执行窗口和可用人选安排启动。' : undefined}>
            <Segmented value={staged ? 'staged' : launch ? 'launch' : scheduled ? 'scheduled' : 'todo'}
              style={{ maxWidth: '100%', overflowX: 'auto' }}
              onChange={value => setMode(value as CreationMode)}
              options={[
                ...(canStage ? [{ value: 'staged', label: '按阶段推进', disabled: !!configured }] : []),
                { value: 'launch', label: '立即启动', disabled: !!configured },
                { value: 'scheduled', label: '系统调度启动' },
                { value: 'todo', label: '仅创建待办' },
              ]} />
          </Form.Item>}
          {!isEdit && <Form.Item name="workItemKind" label="单据类型">
            <Segmented options={Object.entries(kindNames).map(([value, label]) => ({ value, label }))} />
          </Form.Item>}
          {isDefect && (
            <Form.Item name="defectSeverity" label="缺陷严重度">
              <Select
                allowClear
                placeholder="选择严重度（S0~S3）"
                options={DEFECT_SEVERITY_OPTIONS}
              />
            </Form.Item>
          )}
          <Form.Item
            name="title"
            label="标题"
            rules={[{ required: true, whitespace: true, message: '请输入标题' }]}
          >
            <Input autoFocus={!isEdit} placeholder="简洁明确地描述任务目标" size="large"
              onPressEnter={e => { if (!e.nativeEvent.isComposing && !saving) void handleSave(); }} />
          </Form.Item>

          {staged && (
            <Form.Item label="涉及的模块" extra={scopes.length
              ? '允许修改的范围：' + scopes.join('、')
              : '未指定修改范围，将先调研。请在开发前补充范围。'}>
              <Select aria-label="涉及的模块" allowClear value={selectedModule}
                onChange={id => { setSelectedModule(id); setScopeText(''); }}
                placeholder="可选，使用模块预设的修改范围"
                notFoundContent="暂无可用模块，可在下方指定修改范围"
                options={modules.map(m => ({ value: m.moduleId, label: m.name }))} />
              {moduleError && <Button type="link" onClick={reload}>模块加载失败，点击重试</Button>}
              <details>
                <summary>指定修改范围</summary>
                <TextArea value={scopeText} onChange={e => setScopeText(e.target.value)}
                  aria-label="指定修改范围" placeholder="每行一个项目内的相对路径，留空使用模块设置" />
              </details>
              <Text>{isDefect && scopes.length
                ? '快速修复会自动复现问题、修复并独立验收。合入前请你确认。'
                : '请先审阅调研结果和方案，再开始开发和独立验收。合入前请你确认。'}</Text>
            </Form.Item>
          )}
          {open && !staged && <TaskDependencyEditor key={(task?.taskId ?? 'new') + baselineVersion}
            workspace={workspaceId} taskId={task?.taskId} title={watchedTitle ?? ''}
            value={dependencies} onChange={setDependencies} disabled={saving} />}
          <div className={styles.editorGrid2} style={staged ? { display: 'none' } : undefined}>
            <PolicyFields key={workspaceId} workspace={workspaceId} eager={isEdit && open} hasTemplate={!!baseline?.dispatchPolicyTemplateId} />
            {isEdit && <Form.Item name="autoDispatchEnabled" label="自动推进" valuePropName="checked">
              <Switch checkedChildren="已开启" unCheckedChildren="已暂停" />
            </Form.Item>}
            <Form.Item name="priority" label="优先级">
              <Select options={priorityOptions} />
            </Form.Item>
            <Form.Item name="preferredAgentId" label={isEdit ? '偏好智能体' : '执行者'}
              extra={launch ? '使用所选执行者的配置，为本单创建独立负责人。' : undefined}>
              <Select
                allowClear
                showSearch
                optionFilterProp="label"
                options={agentOptions}
                placeholder={launch ? '默认使用通用助手' : '由系统选择'}
                notFoundContent="没有匹配的执行者，可清空选择使用默认设置"
              />
            </Form.Item>
            <Form.Item name="executionWindow" label="执行窗口">
              <Select options={windowOptions} />
            </Form.Item>
          </div>
          {!staged && <div className={styles.editorGrid2}>
            <Form.Item name="requiredProviderId" label="模型服务商">
              <AutoComplete allowClear placeholder="选择或输入服务商，留空沿用默认设置"
                options={choices(available.map(a => a.cliDriver || a.preferredProviderId))} />
            </Form.Item>
            <Form.Item name="requiredModelId" label="模型">
              <AutoComplete allowClear placeholder="选择或输入模型，留空沿用默认设置"
                options={choices(available.filter(a => !providerId || (a.cliDriver || a.preferredProviderId) === providerId)
                  .map(a => a.cliModelId || a.preferredModelId))} />
            </Form.Item>
          </div>}
          <Form.Item
            label={
              <div className={styles.editorFieldLabelRow}>
                <span>描述（支持 Markdown）</span>
                <Segmented
                  size="small"
                  value={descMode}
                  onChange={(value) => setDescMode(value as 'edit' | 'preview')}
                  options={[
                    { label: '编辑', value: 'edit' },
                    { label: '预览', value: 'preview' },
                  ]}
                />
              </div>
            }
          >
            <Form.Item name="description" noStyle>
              <TextArea
                autoSize={{ minRows: 5, maxRows: 14 }}
                placeholder="背景上下文、执行范围、关键约束（支持 Markdown 标题、列表与代码块）"
                style={{ display: descMode === 'edit' ? undefined : 'none' }}
              />
            </Form.Item>
            {descMode === 'preview' && (
              <div className={styles.editorPreviewBox}>
                <TaskMarkdown
                  content={watchedDescription}
                  emptyText="暂无描述内容"
                />
              </div>
            )}
          </Form.Item>

          <Form.Item
            label={
              <div className={styles.editorFieldLabelRow}>
                <span>验收标准（支持 Markdown）</span>
                <Segmented
                  size="small"
                  value={criteriaMode}
                  onChange={(value) =>
                    setCriteriaMode(value as 'edit' | 'preview')
                  }
                  options={[
                    { label: '编辑', value: 'edit' },
                    { label: '预览', value: 'preview' },
                  ]}
                />
              </div>
            }
          >
            <Form.Item name="acceptanceCriteria" noStyle>
              <TextArea
                autoSize={{ minRows: 3, maxRows: 10 }}
                placeholder="验收标准（Acceptance Criteria），例如可验证的测试或交付物清单"
                style={{
                  display: criteriaMode === 'edit' ? undefined : 'none',
                }}
              />
            </Form.Item>
            {criteriaMode === 'preview' && (
              <div className={styles.editorPreviewBox}>
                <TaskMarkdown
                  content={watchedCriteria}
                  emptyText="暂无验收标准"
                />
              </div>
            )}
          </Form.Item>

          {!staged && <>
          <div className={styles.editorGrid2}>
            <Form.Item
              name="taskType"
              label="任务类型"
              rules={[
                { required: true, message: '请输入任务类型' },
                { max: 64, message: '任务类型最多 64 个字符' },
              ]}
            >
              <AutoComplete
                options={[
                  { value: 'general', label: '通用 general' },
                  { value: 'implementation', label: '开发 implementation' },
                  { value: 'test', label: '测试 test' },
                  { value: 'review', label: '评审 review' },
                  { value: 'research', label: '研究 research' },
                  { value: 'documentation', label: '文档 documentation' },
                  { value: 'deployment', label: '部署 deployment' },
                  { value: 'operations', label: '运维 operations' },
                ]}
                placeholder="general 或自定义类型"
              />
            </Form.Item>
          </div>

          <Collapse
            size="small"
            className={styles.editorCollapse}
            activeKey={advancedOpen}
            onChange={(keys) =>
              setAdvancedOpen(Array.isArray(keys) ? keys.map(String) : [String(keys)])
            }
            items={[
              {
                key: 'advanced',
                label: '高级设置 · 并发检查、路由与时间',
                forceRender: true,
                children: (
                  <div>
                    <Form.Item name="repositoryId" label="仓库标识" extra="同一仓库请使用相同名称。留空时按工作区默认仓库检查。">
                      <Input placeholder="例如 PuddingAgent" maxLength={1024} />
                    </Form.Item>
                    <Form.Item name="writeScopes" label="计划修改的文件或目录"
                      extra="每行一个项目内的相对路径。允许修改所列文件和目录内的文件。">
                      <TextArea autoSize={{ minRows: 2, maxRows: 6 }} placeholder={'Source/App\nApp.slnx'} />
                    </Form.Item>
                    <Form.Item name="worktree" label="计划工作树">
                      <Input placeholder="例如 D:\work\feature" maxLength={1024} />
                    </Form.Item>
                    <Form.Item name="branch" label="计划分支">
                      <Input placeholder="例如 feat/design" maxLength={1024} />
                    </Form.Item>
                    {!launch && <Form.Item
                      name="allowAgentFallback"
                      label="首选执行者不可用时允许改派"
                      valuePropName="checked"
                    >
                      <Switch checkedChildren="允许" unCheckedChildren="禁止" />
                    </Form.Item>}
                    <Form.Item
                      name="requiredCapabilityIds"
                      label="所需能力"
                      extra="选择所需能力或输入名称后按回车。执行者须具备全部所选能力。"
                    >
                      <Select
                        mode="tags"
                        options={choices(available.flatMap(a => a.selectedCapabilityIds ?? []))}
                        tokenSeparators={[',', ' ']}
                        placeholder="例如 cap-file-write、cap-shell"
                      />
                    </Form.Item>
                    <div className={styles.editorGrid2}>
                      {!launch && <Form.Item name="notBeforeUtc" label="最早可执行">
                        <DatePicker showTime style={{ width: '100%' }} />
                      </Form.Item>}
                      <Form.Item name="dueAtUtc" label="截止时间">
                        <DatePicker showTime style={{ width: '100%' }} />
                      </Form.Item>
                    </div>
                    {!launch && <Form.Item
                      name="sortOrder"
                      label="排序序号（小值在前）"
                      style={{ marginBottom: 0 }}
                    >
                      <InputNumber style={{ width: 160 }} />
                    </Form.Item>}
                  </div>
                ),
              },
            ]}
          />
          </>}
        </Form>
      </Drawer>

      <Modal
        title="版本冲突"
        open={conflict !== null}
        onCancel={() => setConflict(null)}
        footer={[
          <Button key="keep" onClick={() => setConflict(null)}>
            保留我的草稿
          </Button>,
          <Button key="server" onClick={handleConflictUseServer}>
            加载服务端版本
          </Button>,
          <Button
            key="retry"
            type="primary"
            onClick={handleConflictRetryWithMine}
          >
            以服务端版本为基底重试
          </Button>,
        ]}
      >
        <p>
          该任务已被其他操作更新（当前版本 {conflict?.actualVersion ?? '?'}
          ）。你的草稿已保留，请选择处理方式。
        </p>
      </Modal>
    </>
  );
};

export default TaskEditorDrawer;
