import { request } from '@umijs/max';
import type { TaskDependencies } from '@/pages/workspace-tasks/types';

export type DagNodeState =
  | 'ready'
  | 'running'
  | 'waiting_dependency'
  | 'waiting_resource'
  | 'waiting_human'
  | 'dependency_broken'
  | 'completed'
  | 'terminal_other';

export interface TaskDagNodeDto {
  taskId: string;
  taskNumber?: number;
  subtaskNumber?: number | null;
  displayKey?: string;
  parentTaskId?: string | null;
  title: string;
  status: string;
  priority: 'p0' | 'p1' | 'p2' | 'p3';
  taskType: string;
  workItemKind?: 'requirement' | 'defect' | 'issue' | 'task';
  defectSeverity?: 'blocker' | 'critical' | 'major' | 'minor';
  isContainer: boolean;
  isExternalAnchor: boolean;       // 聚焦母卡时，跨母卡的外部前置以只读锚点呈现
  parallelGroup?: string | null;
  waveIndex: number;               // 拓扑波次（0, 1, 2...）
  dagState: DagNodeState;
  currentStageKey?: string | null;
  currentStageStatus?: string | null;
  waitingReason?: string | null;
  preferredAgentId?: string | null;
  writeScopes: string[];
  predecessorIds: string[];
  successorIds: string[];
  waitingOnTaskIds: string[];
  brokenByTaskIds: string[];
  onCriticalPath: boolean;
  version: number;
}

export interface TaskDagEdgeDto {
  dependencyId: string;
  predecessorTaskId: string;       // 先决条件（箭头起点）
  successorTaskId: string;         // 后续任务（箭头终点）
  kind: 'finish_to_start';
  condition: string;               // 默认 "on_completed"
  allowEarlyResearch: boolean;
  satisfied: boolean;
  broken: boolean;
}

export interface TaskDagForkJoinDto {
  scopeType: 'workspace' | 'parent_task';
  parentTaskId?: string | null;
  entryTaskIds: string[];          // 挂在 Fork 之后的零入度起点
  terminalTaskIds: string[];       // 汇入 Join 的零出度终叶
  allJoined: boolean;
  completedLeafCount: number;
  totalLeafCount: number;
}

export interface TaskDagResponseDto {
  workspaceId: string;
  parentTaskId?: string | null;
  nodes: TaskDagNodeDto[];
  edges: TaskDagEdgeDto[];
  waves: Array<{ waveIndex: number; taskIds: string[] }>;
  readyFrontier: string[];
  criticalPath: string[];
  forkJoin: TaskDagForkJoinDto;
  summary: {
    totalNodes: number;
    readyCount: number;
    runningCount: number;
    waitingDependencyCount: number;
    brokenCount: number;
    completedCount: number;
  };
}

export interface TaskDependencyFields {
  dependsOnTaskIds?: string[];
  replaceDependencies?: boolean;
  parallelGroup?: string | null;
  allowEarlyResearch?: boolean;
}

interface DependencyIssue {
  code: string;
  cyclePath?: string[];
  message: string;
}

export interface DependencyValidation {
  valid: boolean;
  invalidItems: (DependencyIssue & { taskId: string })[];
}

const errors: Record<string, string> = {
  'task.dependency_cycle': '这些任务会形成循环依赖，请更换前置任务。',
  'task.dependency_self_reference': '任务不能依赖自身，请选择其他任务。',
  'task.dependency_task_not_found': '找不到关联任务，请刷新后重新选择。',
  'stage.waiting_dependency': '还有前置任务未完成，请先完成前置任务。',
  'stage.dependency_broken': '前置任务已中断，请重新打开前置任务或修改依赖。',
};

export function dependencyError(error: unknown, names?: Map<string, TaskDagNodeDto>) {
  const e = error as DependencyIssue & { data?: DependencyIssue; response?: { data?: DependencyIssue } };
  const issue = e?.response?.data ?? e?.data ?? e;
  if (issue?.code === 'task.dependency_cycle' && issue.cyclePath?.length) {
    const path = issue.cyclePath.map(id => names?.get(id)?.title || id).join(' → ');
    return '循环依赖：' + path + '。请更换前置任务。';
  }
  return errors[issue?.code];
}

const enc = encodeURIComponent;
export function taskDagApi(workspace: string) {
  const root = '/api/workspaces/' + enc(workspace);
  const dependencies = (id: string) => root + '/tasks/' + enc(id) + '/dependencies';
  const options = { skipErrorHandler: true };
  return {
    graph: (params: { parentTaskId?: string; includeTerminal?: boolean; includeExternalAnchors?: boolean } = {}) =>
      request<TaskDagResponseDto>(root + '/tasks/dag', { ...options, method: 'GET', params }),
    replace: (id: string, data: { dependsOnTaskIds: string[]; expectedVersion?: number; allowEarlyResearch?: boolean }) =>
      request<TaskDependencies & {
        taskId: string; version: number; dependencies: TaskDagEdgeDto[]; unlockedTaskIds: string[];
      }>(dependencies(id), { ...options, method: 'PUT', data }),
    validate: (id: string, candidatePredecessorIds: string[]) =>
      request<DependencyValidation>(dependencies(id) + '/validate', {
        ...options, method: 'POST', data: { candidatePredecessorIds },
      }),
    add: (data: { predecessorTaskId: string; successorTaskId: string; allowEarlyResearch?: boolean }) =>
      request<TaskDagEdgeDto>(root + '/dependencies', { ...options, method: 'POST', data }),
    remove: (id: string) =>
      request<void>(root + '/dependencies/' + enc(id), { ...options, method: 'DELETE' }),
  };
}
