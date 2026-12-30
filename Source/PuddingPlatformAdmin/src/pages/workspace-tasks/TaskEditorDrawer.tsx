import { editorLayers } from '@/components/ThemeMode/tokens';
import { ResponsiveDrawer as Drawer, ResponsiveModal as Modal } from '@/components/ResponsiveOverlay';
import { TaskDependencyEditor, validateDependencies } from '@/components/tasks/TaskDependencyEditor';
import { dependencyError, type TaskDependencyFields } from '@/services/taskDagApi';
import { policyChanges } from '@/components/tasks/stagePolicy';
import { PolicyFields } from '@/components/tasks/stageShared';
import { errorContent } from '@/components/RecoveryMessage';
import {
  Alert,
  App,
  AutoComplete,
  Button,
  Collapse,
  DatePicker,
  Form,
  Input,
  InputNumber,
  type InputRef,
  Segmented,
  Select,
  Space,
  Switch,
  Typography,
} from 'antd';
import React, { useCallback, useEffect, useState } from 'react';
import dayjs, { type Dayjs } from 'dayjs';
import {
  createTask,
  getTask,
  updateTask,
  type WorkspaceAgentDto,
} from '@/services/platform/api';
import { launchTask } from '@/services/platform/taskLaunch';
import { taskOrganization } from '@/services/platform/taskOrganizationApi';
import { TASK_PRIORITY_OPTIONS } from '@/services/platform/taskStatus';
import { type CreationMode, creationRoute, inferTaskType, planIntent, resolveScopes, taskDraft } from './taskIntent';
import { kindNames, taskTypeNames } from './workbench';
import { DEFECT_SEVERITY_OPTIONS } from '@/components/tasks/taskDisplay';
import { useTaskBoardStyles } from './styles';
import { TaskPictureField, usePictureQueue } from '@/components/tasks/taskPictures';
import { TaskMarkdown } from './TaskMarkdown';
import {
  parseTaskError,
  TASK_EXECUTION_WINDOW_WIRES,
  TASK_EXECUTION_WINDOW_LABELS,
  type CreateTaskRequest,
  type PatchTaskRequest,
  type TaskDefectSeverityWire,
  type TaskDto,
  type TaskModule,
  type TaskMilestone,
  type TaskExecutionWindowWire,
  type TaskPriorityWire,
} from './types';

const { TextArea } = Input;
const { Text } = Typography;
const taskTypes = Object.entries(taskTypeNames);
const typeOptions = taskTypes.map(([, name]) => ({ value: name }));
const creationOptions = [
  { value: 'todo', label: '保存待办', hint: '只记录，不派发' },
  { value: 'assign', label: '指派任务', hint: '等待手动启动' },
  { value: 'run', label: '立即执行', hint: '自动开始处理' },
].map(({ value, label, hint }) => ({
  value,
  label: (
    <div style={{ lineHeight: 1.45, paddingBlock: 4 }}>
      <div>{label}</div>
      <div style={{ fontSize: 12 }}>{hint}</div>
    </div>
  ),
}));

const DRAFT_STORAGE_PREFIX = 'pudding:task-editor-draft:';

export function taskEditorDraftKey(workspaceId: string, taskId?: string | null): string {
  return `${DRAFT_STORAGE_PREFIX}${workspaceId}:${taskId ?? 'new'}`;
}

export function clearTaskEditorDrafts(): void {
  try {
    const keys: string[] = [];
    for (let i = 0; i < sessionStorage.length; i += 1) {
      const key = sessionStorage.key(i);
      if (key?.startsWith(DRAFT_STORAGE_PREFIX)) keys.push(key);
    }
    for (const key of keys) sessionStorage.removeItem(key);
  } catch {
    // Ignore storage access errors in restricted environments.
  }
}

interface StoredTaskDraft {
  v: 1;
  savedAt: number;
  baseVersion?: number;
  mode?: CreationMode;
  selectedModule?: string | null;
  scopeText?: string;
  dependencies?: TaskDependencyFields;
  values: Omit<Partial<TaskFormValues>, 'notBeforeUtc' | 'dueAtUtc'> & {
    notBeforeUtc?: string;
    dueAtUtc?: string;
  };
}

function readDraft(key: string): StoredTaskDraft | null {
  try {
    const raw = sessionStorage.getItem(key);
    if (!raw) return null;
    const parsed = JSON.parse(raw) as StoredTaskDraft;
    if (!parsed || parsed.v !== 1 || typeof parsed.values !== 'object' || parsed.values === null) {
      return null;
    }
    return parsed;
  } catch {
    return null;
  }
}

function writeDraft(key: string, draft: StoredTaskDraft): void {
  try {
    sessionStorage.setItem(key, JSON.stringify(draft));
  } catch {
    // Ignore quota/security errors.
  }
}

function removeDraft(key: string): void {
  try {
    sessionStorage.removeItem(key);
  } catch {
    // Ignore storage access errors.
  }
}

function parseDraftDate(value?: string): Dayjs | undefined {
  if (!value) return undefined;
  const parsed = dayjs(value);
  return parsed.isValid() ? parsed : undefined;
}

function serializeSnapshot(
  values: Partial<TaskFormValues>,
  extra: {
    isEdit: boolean;
    mode: CreationMode;
    selectedModule?: string;
    scopeText: string;
    dependencies: TaskDependencyFields;
  },
): string {
  return JSON.stringify({
    title: values.title ?? '',
    workItemKind: values.workItemKind ?? 'task',
    defectSeverity: values.defectSeverity ?? null,
    description: values.description ?? '',
    acceptanceCriteria: values.acceptanceCriteria ?? '',
    repositoryId: values.repositoryId ?? '',
    writeScopes: values.writeScopes ?? '',
    worktree: values.worktree ?? '',
    branch: values.branch ?? '',
    priority: values.priority ?? 'p3',
    executionWindow: values.executionWindow ?? 'inherit',
    preferredAgentId: values.preferredAgentId ?? null,
    taskType: values.taskType || null,
    milestoneId: values.milestoneId ?? null,
    requiredCapabilityIds: values.requiredCapabilityIds ?? [],
    requiredProviderId: values.requiredProviderId ?? null,
    requiredModelId: values.requiredModelId ?? null,
    allowAgentFallback: values.allowAgentFallback ?? true,
    dispatchPolicyTemplateId: values.dispatchPolicyTemplateId ?? null,
    verificationRulePackIds: values.verificationRulePackIds ?? [],
    autoDispatchEnabled: values.autoDispatchEnabled ?? false,
    notBeforeUtc:
      values.notBeforeUtc && dayjs.isDayjs(values.notBeforeUtc) && values.notBeforeUtc.isValid()
        ? values.notBeforeUtc.toISOString()
        : null,
    dueAtUtc:
      values.dueAtUtc && dayjs.isDayjs(values.dueAtUtc) && values.dueAtUtc.isValid()
        ? values.dueAtUtc.toISOString()
        : null,
    sortOrder: values.sortOrder ?? 0,
    ...(extra.isEdit
      ? {}
      : {
          mode: extra.mode,
          selectedModule: extra.selectedModule ?? null,
          scopeText: extra.scopeText,
        }),
    dependencies: {
      dependsOnTaskIds: extra.dependencies.dependsOnTaskIds ?? null,
      allowEarlyResearch: extra.dependencies.allowEarlyResearch ?? null,
      parallelGroup: extra.dependencies.parallelGroup ?? null,
    },
  });
}

function hasAdvancedDraftValues(values: Partial<TaskFormValues>): boolean {
  return Boolean(
    values.repositoryId ||
      values.writeScopes ||
      values.worktree ||
      values.branch ||
      (values.requiredCapabilityIds?.length ?? 0) > 0 ||
      values.requiredProviderId ||
      values.requiredModelId ||
      values.notBeforeUtc ||
      (values.sortOrder ?? 0) !== 0 ||
      values.allowAgentFallback === false,
  );
}

function isElementVisible(el: Element): boolean {
  if (!(el instanceof HTMLElement)) return false;
  if (el.hidden) return false;
  if (el.style.display === 'none' || el.style.visibility === 'hidden') return false;
  if (el.getAttribute('aria-hidden') === 'true') return false;
  return true;
}

function hasOpenPopupOverlay(): boolean {
  if (typeof document === 'undefined') return false;
  const popupSelectors = [
    '.ant-picker-dropdown:not(.ant-picker-dropdown-hidden)',
    '.ant-select-dropdown:not(.ant-select-dropdown-hidden)',
    '.ant-cascader-dropdown:not(.ant-cascader-dropdown-hidden)',
    '.ant-dropdown:not(.ant-dropdown-hidden)',
    '.ant-popover:not(.ant-popover-hidden)',
    'input[role="combobox"][aria-expanded="true"]',
  ];
  if (Array.from(document.querySelectorAll(popupSelectors.join(','))).some(isElementVisible)) {
    return true;
  }
  return Array.from(document.querySelectorAll('.ant-modal-root .ant-modal-wrap')).some((el) => {
    if (!isElementVisible(el)) return false;
    const zIndexRaw = el instanceof HTMLElement ? el.style.zIndex : '';
    const zIndex = zIndexRaw ? Number.parseInt(zIndexRaw, 10) : 0;
    return Number.isFinite(zIndex) && zIndex >= editorLayers.drawer;
  });
}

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
  taskType?: string;
  milestoneId?: string | null;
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
  const titleInputRef = React.useRef<InputRef>(null);
  const pictures = usePictureQueue();
  const [saving, setSaving] = useState(false);
  const [conflict, setConflict] = useState<ConflictState | null>(null);
  const [refreshedTask, setRefreshedTask] = useState<TaskDto>();
  const baseline = refreshedTask ?? task;
  const baselineVersion = baseline?.version ?? 0;
  const [descMode, setDescMode] = useState<'edit' | 'preview'>('edit');
  const [criteriaMode, setCriteriaMode] = useState<'edit' | 'preview'>('edit');
  const [advancedOpen, setAdvancedOpen] = useState<string[]>([]);
  const [discardConfirmOpen, setDiscardConfirmOpen] = useState(false);
  const [restoredDraft, setRestoredDraft] = useState(false);

  const [dependencies, setDependencies] = useState<TaskDependencyFields>({});
  const watchedTitle = Form.useWatch('title', form);
  const watchedKind = Form.useWatch('workItemKind', form);
  const watchedDescription = Form.useWatch('description', form);
  const watchedCriteria = Form.useWatch('acceptanceCriteria', form);

  const isEdit = task !== null;
  const draftKey = taskEditorDraftKey(workspaceId, task?.taskId);
  const draft = React.useMemo(() => draftText ? taskDraft(draftText) : undefined, [draftText]);
  const canRestoreDraft = isEdit || (!draftText && !prefill);
  const initialKind = draft?.workItemKind ?? defaults?.workItemKind ?? 'task';
  const kind = isEdit ? task.workItemKind : watchedKind ?? initialKind;
  const creatingIssue = !isEdit && kind === 'issue';
  const isDefect = kind === 'defect';
  const canStage = kind === 'requirement' || isDefect;
  const [mode, setMode] = useState<CreationMode>('todo');
  const [modules, setModules] = useState<TaskModule[]>([]);
  const [selectedModule, setSelectedModule] = useState<string>();
  const [milestones, setMilestones] = useState<TaskMilestone[]>([]);
  const [organizationError, setOrganizationError] = useState(false);
  const [refresh, reload] = React.useReducer(n => n + 1, 0);
  const [scopeText, setScopeText] = useState('');
  const preferredAgentId = Form.useWatch('preferredAgentId', form);
  const providerId = Form.useWatch('requiredProviderId', form);
  const baselineValuesRef = React.useRef<TaskFormValues | null>(null);
  const baselineSnapshotRef = React.useRef<string>('');
  const hydratedRef = React.useRef(false);
  // Selecting a model or agent never changes the creation mode.
  const hasPolicy = Form.useWatch((values: TaskFormValues) => Boolean(
    values.dispatchPolicyTemplateId || values.notBeforeUtc || values.sortOrder ||
    values.verificationRulePackIds?.length ||
    (values.executionWindow && values.executionWindow !== 'inherit')
  ), form);
  const configured = hasPolicy || !!dependencies.dependsOnTaskIds?.length || !!dependencies.parallelGroup?.trim();
  const route = isEdit ? undefined : creationRoute(mode, kind, !!configured);
  const staged = route === 'staged';
  const launch = route === 'launch';
  const scheduled = route === 'scheduled';
  const running = launch || staged || scheduled;
  const showClassification = advancedOpen.includes('classification');
  const scopes = resolveScopes(scopeText, modules, selectedModule);
  const submitting = React.useRef(false);
  const submission = React.useRef<{ input: string; id: string } | null>(null);

  useEffect(() => {
    submission.current = null;
  }, [open, workspaceId, draftText]);

  // 首次展开分类再加载目录。阶段任务若继承模块，需提前解析修改范围。
  const needsOrganization = showClassification || (staged && !!selectedModule);
  useEffect(() => {
    if (!open || isEdit || !needsOrganization) return;
    let live = true;
    setOrganizationError(false);
    const organization = taskOrganization(workspaceId);
    const failed = () => { if (live) setOrganizationError(true); };
    void organization.modules.list().then(items => {
      if (live) setModules(Array.isArray(items) ? items : []);
    }).catch(failed);
    void organization.milestones.list().then(items => {
      if (live) setMilestones(Array.isArray(items) ? items : []);
    }).catch(failed);
    return () => { live = false; };
  }, [open, isEdit, needsOrganization, workspaceId, refresh]);

  const buildBaselineValues = useCallback((): TaskFormValues => {
    if (task) {
      return {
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
      };
    }
    return {
      title: draft?.title ?? prefill?.title ?? '',
      workItemKind: initialKind,
      defectSeverity: initialKind === 'defect' ? 'major' : undefined,
      description: draft?.description ?? prefill?.description,
      acceptanceCriteria: prefill?.acceptanceCriteria,
      ...writeFields(null),
      priority: 'p3',
      executionWindow: 'inherit',
      preferredAgentId: undefined,
      taskType: undefined,
      milestoneId: defaults?.milestoneId,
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
    };
  }, [task, draft, prefill, initialKind, defaults?.milestoneId]);

  const toDraftPayload = useCallback(
    (
      values: Partial<TaskFormValues>,
      extra: { mode: CreationMode; selectedModule?: string; scopeText: string; dependencies: TaskDependencyFields },
    ): StoredTaskDraft => ({
      v: 1,
      savedAt: Date.now(),
      baseVersion: isEdit ? task?.version : undefined,
      mode: isEdit ? undefined : extra.mode,
      selectedModule: isEdit ? undefined : extra.selectedModule ?? null,
      scopeText: isEdit ? undefined : extra.scopeText,
      dependencies: extra.dependencies,
      values: {
        ...values,
        milestoneId: values.milestoneId ?? null,
        notBeforeUtc:
          values.notBeforeUtc && dayjs.isDayjs(values.notBeforeUtc) && values.notBeforeUtc.isValid()
            ? values.notBeforeUtc.toISOString()
            : undefined,
        dueAtUtc:
          values.dueAtUtc && dayjs.isDayjs(values.dueAtUtc) && values.dueAtUtc.isValid()
            ? values.dueAtUtc.toISOString()
            : undefined,
      },
    }),
    [isEdit, task?.version],
  );

  const isSnapshotDirty = useCallback(
    (
      values: Partial<TaskFormValues>,
      extra: { mode: CreationMode; selectedModule?: string; scopeText: string; dependencies: TaskDependencyFields },
    ) => {
      if (!hydratedRef.current) return false;
      const current = serializeSnapshot(values, { isEdit, ...extra });
      return current !== baselineSnapshotRef.current;
    },
    [isEdit],
  );

  const persistDraftState = useCallback(
    (overrides?: Partial<{ mode: CreationMode; selectedModule?: string; scopeText: string; dependencies: TaskDependencyFields }>) => {
      if (!open || !hydratedRef.current) return;
      const values = form.getFieldsValue(true) as Partial<TaskFormValues>;
      const extra = {
        mode: overrides?.mode ?? mode,
        selectedModule: overrides && 'selectedModule' in overrides ? overrides.selectedModule : selectedModule,
        scopeText: overrides?.scopeText ?? scopeText,
        dependencies: overrides?.dependencies ?? dependencies,
      };
      if (isSnapshotDirty(values, extra)) {
        writeDraft(draftKey, toDraftPayload(values, extra));
      } else {
        removeDraft(draftKey);
      }
    },
    [open, form, mode, selectedModule, scopeText, dependencies, isSnapshotDirty, draftKey, toDraftPayload],
  );

  const isFormDirty = useCallback(
    () => isSnapshotDirty(form.getFieldsValue(true) as Partial<TaskFormValues>, { mode, selectedModule, scopeText, dependencies }),
    [form, isSnapshotDirty, mode, selectedModule, scopeText, dependencies],
  );

  const requestClose = useCallback(() => {
    if (saving) return;
    if (isFormDirty()) {
      setDiscardConfirmOpen(true);
      return;
    }
    onClose();
  }, [saving, isFormDirty, onClose]);

  const handleKeepDraftAndClose = useCallback(() => {
    if (isFormDirty()) {
      writeDraft(
        draftKey,
        toDraftPayload(form.getFieldsValue(true) as Partial<TaskFormValues>, {
          mode,
          selectedModule,
          scopeText,
          dependencies,
        }),
      );
    }
    setDiscardConfirmOpen(false);
    onClose();
  }, [isFormDirty, draftKey, toDraftPayload, form, mode, selectedModule, scopeText, dependencies, onClose]);

  const handleDiscardAndClose = useCallback(() => {
    removeDraft(draftKey);
    setRestoredDraft(false);
    setDiscardConfirmOpen(false);
    if (baselineValuesRef.current) {
      form.setFieldsValue(baselineValuesRef.current);
    }
    onClose();
  }, [draftKey, form, onClose]);

  const handleClearRestoredDraft = useCallback(() => {
    removeDraft(draftKey);
    setRestoredDraft(false);
    const baselineVals = buildBaselineValues();
    baselineValuesRef.current = baselineVals;
    const defaultModule = defaults?.moduleId;
    setDependencies({});
    setMode('todo');
    setSelectedModule(defaultModule);
    setScopeText('');
    setAdvancedOpen(hasAdvancedValues(task) ? ['advanced'] : []);
    form.setFieldsValue(baselineVals);
    baselineSnapshotRef.current = serializeSnapshot(baselineVals, {
      isEdit,
      mode: 'todo',
      selectedModule: defaultModule,
      scopeText: '',
      dependencies: {},
    });
    message.info('已清空草稿');
  }, [draftKey, buildBaselineValues, defaults?.moduleId, task, form, isEdit, message]);

  useEffect(() => {
    setRefreshedTask(undefined);
    setModules([]);
    setMilestones([]);
    setDiscardConfirmOpen(false);
    if (!open) {
      hydratedRef.current = false;
      setRestoredDraft(false);
      return;
    }
    const baselineVals = buildBaselineValues();
    baselineValuesRef.current = baselineVals;
    const defaultModule = defaults?.moduleId;
    const cleanSnapshot = serializeSnapshot(baselineVals, {
      isEdit,
      mode: 'todo',
      selectedModule: defaultModule,
      scopeText: '',
      dependencies: {},
    });
    baselineSnapshotRef.current = cleanSnapshot;

    const stored = canRestoreDraft ? readDraft(draftKey) : null;
    if (stored) {
      const mergedValues: TaskFormValues = {
        ...baselineVals,
        ...stored.values,
        notBeforeUtc:
          'notBeforeUtc' in stored.values
            ? parseDraftDate(stored.values.notBeforeUtc)
            : baselineVals.notBeforeUtc,
        dueAtUtc:
          'dueAtUtc' in stored.values
            ? parseDraftDate(stored.values.dueAtUtc)
            : baselineVals.dueAtUtc,
      };
      const restoredMode = !isEdit && stored.mode ? stored.mode : 'todo';
      const restoredModule = !isEdit && 'selectedModule' in stored ? stored.selectedModule ?? undefined : defaultModule;
      const restoredScopeText = !isEdit ? stored.scopeText ?? '' : '';
      const restoredDeps = stored.dependencies ?? {};
      const restoredSnapshot = serializeSnapshot(mergedValues, {
        isEdit,
        mode: restoredMode,
        selectedModule: restoredModule,
        scopeText: restoredScopeText,
        dependencies: restoredDeps,
      });
      if (restoredSnapshot !== cleanSnapshot) {
        setDependencies(restoredDeps);
        setMode(restoredMode);
        setSelectedModule(restoredModule);
        setScopeText(restoredScopeText);
        setDescMode('edit');
        setCriteriaMode('edit');
        setAdvancedOpen(
          hasAdvancedValues(task) || hasAdvancedDraftValues(mergedValues) ? ['advanced'] : [],
        );
        form.setFieldsValue(mergedValues);
        setRestoredDraft(true);
        setConflict(null);
        hydratedRef.current = true;
        return;
      }
      removeDraft(draftKey);
    }

    setDependencies({});
    setMode('todo');
    setSelectedModule(defaultModule);
    setScopeText('');
    setDescMode('edit');
    setCriteriaMode('edit');
    setAdvancedOpen(hasAdvancedValues(task) ? ['advanced'] : []);
    form.setFieldsValue(baselineVals);
    setRestoredDraft(false);
    setConflict(null);
    hydratedRef.current = true;
  }, [open, task, form, defaults, draftKey, canRestoreDraft, buildBaselineValues, isEdit]);

  // Controlled Escape: let nested popups (DatePicker/Select/Popover/Modal) close first.
  useEffect(() => {
    if (!open) return;
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key !== 'Escape' || event.isComposing) return;
      if (conflict !== null || discardConfirmOpen) return;
      if (hasOpenPopupOverlay()) return;
      event.preventDefault();
      event.stopPropagation();
      if (!saving) requestClose();
    };
    window.addEventListener('keydown', onKeyDown, true);
    return () => window.removeEventListener('keydown', onKeyDown, true);
  }, [open, conflict, discardConfirmOpen, saving, requestClose]);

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
    preferredAgentId: route === 'todo' ? undefined : values.preferredAgentId || undefined,
    taskType: values.taskType?.trim().toLowerCase() || inferTaskType(kind),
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
    ...(!creatingIssue && policyChanges(baseline ?? {}, values)),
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
    const body: CreateTaskRequest = {
      ...buildBody(values),
      workItemKind: values.workItemKind,
      moduleId: selectedModule,
      milestoneId: values.milestoneId ?? undefined,
    };
    if (!launch) {
      const payload = staged ? planIntent({ ...body, writeScopes: scopes }) : body;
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
    if (pictures.uploading || submitting.current) return;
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
      removeDraft(draftKey);
      setRestoredDraft(false);
      if (!launch) {
        if (isEdit) message.success('已保存');
        else if (route === 'todo') message.success('已保存待办');
        else if (route === 'assign') message.success('任务已创建，等待手动启动');
        else message.success('任务已创建，可在详情中查看执行进度');
      }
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
      removeDraft(draftKey);
      setRestoredDraft(false);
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

  const executor = agentOptions.find(option => option.value === preferredAgentId)?.label;
  const preview = launch
    ? `将使用${executor || '通用助手'}的配置，由专属负责人直接开始处理。`
    : (executor ? `优先由${executor}处理` : '由系统自动匹配执行者') +
      (scheduled ? '，满足调度条件后自动启动。' : isDefect && scopes.length ? '，先复现问题。' : '，先调研。');
  const changeMode = (nextMode: CreationMode) => {
    setMode(nextMode);
    persistDraftState({ mode: nextMode });
  };

  const classificationFields = (
    <>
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
      {!isEdit && (
        <>
          <div className={styles.editorGrid2}>
            <Form.Item label="涉及的模块">
              <Select
                aria-label="涉及的模块"
                allowClear
                value={selectedModule}
                placeholder="选择模块"
                onChange={id => {
                  setSelectedModule(id);
                  setScopeText('');
                  persistDraftState({ selectedModule: id, scopeText: '' });
                }}
                notFoundContent={<Button type="link" onClick={reload}>暂无模块，重新加载</Button>}
                options={modules.map(m => ({ value: m.moduleId, label: m.name }))}
              />
            </Form.Item>
            <Form.Item name="milestoneId" label="排期">
              <Select
                allowClear
                placeholder="选择排期"
                notFoundContent={<Button type="link" onClick={reload}>暂无排期，重新加载</Button>}
                options={milestones.filter(m => m.status === 'active' || m.milestoneId === defaults?.milestoneId)
                  .map(m => ({ value: m.milestoneId, label: m.title }))}
              />
            </Form.Item>
          </div>
          {organizationError && <Button type="link" onClick={reload}>模块或排期加载失败，点击重试</Button>}
        </>
      )}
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
          <TaskPictureField key={draftKey} workspaceId={workspaceId} pending={pictures.pending} disabled={saving}
            autoSize={{ minRows: 3, maxRows: 10 }}
            placeholder="例如可验证的测试或交付物清单"
            style={{
              display: criteriaMode === 'edit' ? undefined : 'none',
            }}
          />
        </Form.Item>
        {(criteriaMode === 'preview' || watchedCriteria?.includes('/vision-artifacts/')) && (
          <div className={styles.editorPreviewBox}>
            <TaskMarkdown workspaceId={workspaceId}
              content={watchedCriteria}
              emptyText="暂无验收标准"
            />
          </div>
        )}
      </Form.Item>
    </>
  );

  const schedulingFields = (
    <>
      {open && <TaskDependencyEditor key={(task?.taskId ?? 'new') + baselineVersion}
        workspace={workspaceId} taskId={task?.taskId} title={watchedTitle ?? ''}
        value={dependencies} onChange={nextDeps => {
          setDependencies(nextDeps);
          persistDraftState({ dependencies: nextDeps });
        }} disabled={saving} />}
      <div className={styles.editorGrid2}>
        <PolicyFields key={workspaceId} workspace={workspaceId} eager={isEdit && open} hasTemplate={!!baseline?.dispatchPolicyTemplateId} />
        {isEdit && <Form.Item name="autoDispatchEnabled" label="自动推进" valuePropName="checked">
          <Switch checkedChildren="已开启" unCheckedChildren="已暂停" />
        </Form.Item>}
        <Form.Item name="executionWindow" label="执行窗口">
          <Select options={windowOptions} />
        </Form.Item>
      </div>
      <div className={styles.editorGrid2}>
        <Form.Item name="requiredProviderId" label="模型服务商">
          <AutoComplete allowClear placeholder="选择或输入服务商，留空沿用默认设置"
            options={choices(available.map(a => a.cliDriver || a.preferredProviderId))} />
        </Form.Item>
        <Form.Item name="requiredModelId" label="模型">
          <AutoComplete allowClear placeholder="选择或输入模型，留空沿用默认设置"
            options={choices(available.filter(a => !providerId || (a.cliDriver || a.preferredProviderId) === providerId)
              .map(a => a.cliModelId || a.preferredModelId))} />
        </Form.Item>
      </div>
    </>
  );

  return (
      <Drawer
        title={isEdit ? '编辑任务' : '新建任务'}
        open={open}
        afterOpenChange={(opened) => {
          // Drawer 打开时先聚焦容器，等展开完成再把焦点交给新建标题。
          if (opened && !isEdit) titleInputRef.current?.focus();
        }}
        zIndex={editorLayers.drawer}
        keyboard={false}
        onClose={requestClose}
        width="min(640px, 92vw)"
        extra={
          <Space>
            <Button disabled={saving} onClick={requestClose}>取消</Button>
            <Button type="primary" loading={saving} disabled={pictures.uploading} onClick={handleSave}>
              {isEdit ? '保存' : running ? '创建并立即执行' : route === 'assign' ? '创建并指派' : '保存待办'}
            </Button>
          </Space>
        }
      >
        {restoredDraft && (
          <Alert
            type="info"
            showIcon
            message="已恢复未提交草稿"
            style={{ marginBottom: 12 }}
            action={
              <Button size="small" type="link" onClick={handleClearRestoredDraft}>
                清空
              </Button>
            }
          />
        )}
        <Form
          form={form}
          disabled={saving}
          layout="vertical"
          onValuesChange={() => persistDraftState()}
          initialValues={{
            priority: 'p3',
            executionWindow: 'inherit',
            allowAgentFallback: true,
            autoDispatchEnabled: false,
            sortOrder: 0,
          }}
        >
          <Form.Item
            name="title"
            label="标题"
            rules={[{ required: true, whitespace: true, message: '请输入标题' }]}
          >
            <Input ref={titleInputRef} placeholder="简洁明确地描述任务目标" size="large"
              onPressEnter={e => { if (!e.nativeEvent.isComposing && !saving) void handleSave(); }} />
          </Form.Item>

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
              <TaskPictureField key={draftKey} workspaceId={workspaceId} pending={pictures.pending} disabled={saving}
                autoSize={{ minRows: isEdit ? 5 : 3, maxRows: 14 }}
                placeholder="背景上下文、执行范围、关键约束（支持 Markdown 标题、列表与代码块）"
                style={{ display: descMode === 'edit' ? undefined : 'none' }}
              />
            </Form.Item>
            {(descMode === 'preview' || watchedDescription?.includes('/vision-artifacts/')) && (
              <div className={styles.editorPreviewBox}>
                <TaskMarkdown workspaceId={workspaceId}
                  content={watchedDescription}
                  emptyText="暂无描述内容"
                />
              </div>
            )}
          </Form.Item>

          {creatingIssue && (
            <Alert type="info" showIcon message="问题先保存为待办。开发者分诊并转为缺陷或需求后，才能指派或执行。" />
          )}
          {!isEdit && !creatingIssue && (
            <Form.Item label="启动方式" extra={running ? preview : undefined}>
              <Segmented
                block
                value={running ? 'run' : mode}
                onChange={value => changeMode(value === 'run' ? 'staged' : value === 'assign' ? 'assign' : 'todo')}
                options={creationOptions}
              />
            </Form.Item>
          )}
          <Form.Item
            name="preferredAgentId"
            label={isEdit ? '偏好智能体' : '执行者'}
            hidden={route === 'todo'}
          >
            <Select
              allowClear
              showSearch
              optionFilterProp="label"
              options={agentOptions}
              placeholder={launch ? '默认使用通用助手' : '由系统自动匹配'}
              notFoundContent="没有匹配的执行者，可清空选择使用默认设置"
            />
          </Form.Item>
          <div className={styles.editorGrid2}>
            <Form.Item name="priority" label="优先级">
              <Select options={TASK_PRIORITY_OPTIONS} />
            </Form.Item>
            <Form.Item name="dueAtUtc" label="截止时间">
              <DatePicker showTime style={{ width: '100%' }} placeholder="可选，选择日期和时间" />
            </Form.Item>
          </div>
          {isEdit && classificationFields}
          {isEdit && schedulingFields}
          <Collapse
            size="small"
            className={styles.editorCollapse}
            activeKey={advancedOpen}
            onChange={(keys) =>
              setAdvancedOpen(Array.isArray(keys) ? keys.map(String) : [String(keys)])
            }
            items={[
              ...(!isEdit ? [{
                key: 'classification',
                label: '分类与验收标准',
                forceRender: true,
                children: classificationFields,
              }] : []),
              {
                key: 'advanced',
                label: '研发与调度高级设置',
                forceRender: true,
                children: (
                  <div>
                    {running && !configured && (
                      <Form.Item label="执行流程">
                        <Select
                          aria-label="执行流程"
                          value={route}
                          onChange={changeMode}
                          options={[
                            ...(canStage ? [{ value: 'staged', label: '按阶段推进' }] : []),
                            { value: 'launch', label: '由专属负责人直接处理' },
                            { value: 'scheduled', label: '由系统调度启动' },
                          ]}
                        />
                      </Form.Item>
                    )}
                    {!isEdit && !creatingIssue && schedulingFields}
                    <Form.Item
                      name="taskType"
                      label="任务类型"
                      getValueProps={value => ({ value: taskTypes.find(([id]) => id === value)?.[1] ?? value })}
                      normalize={value => taskTypes.find(([, name]) => name === value)?.[0] ?? value}
                    >
                      <AutoComplete
                        allowClear
                        maxLength={64}
                        options={typeOptions}
                        placeholder={`自动判断（${taskTypeNames[inferTaskType(kind)]}），可选择或输入其他类型`}
                      />
                    </Form.Item>
                    <Form.Item name="repositoryId" label="仓库标识" extra="同一仓库请使用相同名称。留空时按工作区默认仓库检查。">
                      <Input placeholder="例如 PuddingAgent" maxLength={1024} />
                    </Form.Item>
                    {staged ? (
                      <Form.Item label="指定修改范围" extra={scopes.length
                        ? `允许修改的范围：${scopes.join('、')}`
                        : '未指定修改范围，将先调研。请在开发前补充范围。'}>
                        <TextArea
                          value={scopeText}
                          onChange={e => {
                            const nextText = e.target.value;
                            setScopeText(nextText);
                            persistDraftState({ scopeText: nextText });
                          }}
                          aria-label="指定修改范围"
                          placeholder="每行一个项目内的相对路径，留空使用模块设置"
                        />
                        <Text>{isDefect && scopes.length
                          ? '快速修复会自动复现问题、修复并独立验收。合入前请你确认。'
                          : '请先审阅调研结果和方案，再开始开发和独立验收。合入前请你确认。'}</Text>
                      </Form.Item>
                    ) : (
                      <Form.Item name="writeScopes" label="计划修改的文件或目录"
                        extra="每行一个项目内的相对路径。允许修改所列文件和目录内的文件。">
                        <TextArea autoSize={{ minRows: 2, maxRows: 6 }} placeholder={'Source/App\nApp.slnx'} />
                      </Form.Item>
                    )}
                    <Form.Item name="worktree" label="计划工作树">
                      <Input placeholder="例如 D:\work\feature" maxLength={1024} />
                    </Form.Item>
                    <Form.Item name="branch" label="计划分支">
                      <Input placeholder="例如 feat/design" maxLength={1024} />
                    </Form.Item>
                    {!launch && !creatingIssue && <Form.Item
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
                      <Form.Item name="notBeforeUtc" label="最早可执行">
                        <DatePicker showTime style={{ width: '100%' }} />
                      </Form.Item>
                      <Form.Item name="sortOrder" label="排序序号（小值在前）">
                        <InputNumber style={{ width: '100%' }} />
                      </Form.Item>
                    </div>
                  </div>
                ),
              },
            ]}
          />
        </Form>

        <Modal
          title="有未保存的内容"
          open={discardConfirmOpen}
          zIndex={editorLayers.confirm}
          onCancel={() => setDiscardConfirmOpen(false)}
          footer={[
            <Button key="continue" onClick={() => setDiscardConfirmOpen(false)}>
              继续编辑
            </Button>,
            <Button key="discard" danger onClick={handleDiscardAndClose}>
              放弃修改
            </Button>,
            <Button key="keep" type="primary" onClick={handleKeepDraftAndClose}>
              保留草稿
            </Button>,
          ]}
        >
          <p>是否保留当前编辑的草稿？保留后下次打开可自动恢复。</p>
        </Modal>

        <Modal
          title="版本冲突"
          open={conflict !== null}
          zIndex={editorLayers.confirm}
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
      </Drawer>
  );
};

export default TaskEditorDrawer;
