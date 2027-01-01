import type { CreateTaskRequest, TaskDefectSeverityWire, TaskDto, TaskExecutionWindowWire, TaskPriorityWire } from '@/contracts/tasks';
import type { TaskDependencyFields } from '@/services/taskDagApi';
import dayjs, { type Dayjs } from 'dayjs';
import type { CreationMode } from './taskIntent';

export interface TaskFormValues {
  status?: TaskDto['status'];
  parentTaskId?: string;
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

export interface StoredTaskDraft {
  v: 1;
  savedAt: number;
  baseVersion?: number;
  parent?: { value: string; label: string } | null;
  mode?: CreationMode;
  selectedModule?: string | null;
  scopeText?: string;
  dependencies?: TaskDependencyFields;
  values: Omit<Partial<TaskFormValues>, 'notBeforeUtc' | 'dueAtUtc'> & {
    notBeforeUtc?: string;
    dueAtUtc?: string;
  };
}

export function readDraft(key: string): StoredTaskDraft | null {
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

export function writeDraft(key: string, draft: StoredTaskDraft): number | null {
  try {
    sessionStorage.setItem(key, JSON.stringify(draft));
    return draft.savedAt;
  } catch {
    return null;
  }
}

export function removeDraft(key: string): void {
  try {
    sessionStorage.removeItem(key);
  } catch {
    // Ignore storage access errors.
  }
}

export function parseDraftDate(value?: string): Dayjs | undefined {
  if (!value) return undefined;
  const parsed = dayjs(value);
  return parsed.isValid() ? parsed : undefined;
}

export function serializeSnapshot(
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
    status: values.status,
    parentTaskId: values.parentTaskId,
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

export function hasAdvancedDraftValues(values: Partial<TaskFormValues>): boolean {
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

// The deck itself is not persisted. Recover new drafts by ID without storing
// task snapshots, agent lists or GitHub account data in the navigation state.
export function recentTaskDrafts(workspace: string) {
  const prefix = taskEditorDraftKey(workspace, 'new:');
  const items: { draftId: string; title: string; savedAt: number }[] = [];
  try {
    for (let i = 0; i < sessionStorage.length; ++i) {
      const key = sessionStorage.key(i);
      if (!key?.startsWith(prefix)) continue;
      const draft = readDraft(key);
      if (draft && typeof draft.values.title === 'string') {
        items.push({ draftId: key.slice(prefix.length), title: draft.values.title, savedAt: draft.savedAt });
      }
    }
  } catch {
    // Browsers may disable session storage.
  }
  return items.sort((a, b) => b.savedAt - a.savedAt);
}
