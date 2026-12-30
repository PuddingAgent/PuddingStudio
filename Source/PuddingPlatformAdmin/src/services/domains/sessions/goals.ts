import { request } from '@umijs/max';

// ── ADR-074 Goal 持久控制面（G1：持久 Goal + 多端命令，不自动续行）──────

export interface GoalSnapshot {
  goalRunId: string;
  conversationId: string;
  agentInstanceId: string;
  objective: string;
  objectiveVersion: number;
  phase:
    | 'active'
    | 'paused'
    | 'blocked'
    | 'budget_exhausted'
    | 'completed'
    | 'cancelled'
    | 'failed';
  blockedCode?: string | null;
  statusReason?: string | null;
  maxIterations: number;
  iterationsStarted: number;
  iterationsSettled: number;
  activationEpoch: number;
  aggregateVersion: number;
  lastNextAction?: string | null;
  createdAtUtc: string;
  updatedAtUtc: string;
  terminalAtUtc?: string | null;
}

export interface GoalCommandResponse {
  success: boolean;
  errorCode?: string | null;
  message: string;
  goal?: GoalSnapshot | null;
}

export type GoalAction =
  | 'status'
  | 'set'
  | 'edit'
  | 'replace'
  | 'pause'
  | 'resume'
  | 'cancel'
  | 'clear'
  | 'extend';

/** Goal 步骤进度汇总（W2 冻结契约，只读消费）。 */
export interface GoalStepProgress {
  stepsTotal: number;
  stepsPassed: number;
  stepsFailed: number;
  stepsInProgress: number;
  currentStepId?: string | null;
}

/** Goal 计划中的单个步骤。 */
export interface GoalStepItem {
  nodeId: string;
  sequenceNo: number;
  kind: string;
  title: string;
  status: string;
  startedAtUtc?: string | null;
  completedAtUtc?: string | null;
  blockerCode?: string | null;
  evidenceRefs: string[];
}

/** 目标级校验结果（非逐步校验）。 */
export interface GoalCheckItem {
  checkId: string;
  criterionId: string;
  status: string;
  exitCode?: number | null;
  summary?: string | null;
  evidenceRefs: string[];
}

/** GET /api/v1/goals/{goalId}/steps 的响应快照。 */
export interface GoalStepsSnapshot {
  goalRunId: string;
  phase: string;
  planVersion: number;
  hasPlan: boolean;
  progress: GoalStepProgress;
  steps: GoalStepItem[];
  checks: GoalCheckItem[];
}

/** Goal 拆解 TODO 单项（与 todo_read 工具同一视图，只读消费；TD-2）。 */
export interface GoalTodoItem {
  slug: string;
  title: string;
  /** pending | in_progress | completed | blocked（未知值中性降级）。 */
  status: string;
  note?: string | null;
  evidenceRef?: string | null;
  blockedReason?: string | null;
  orderIndex: number;
  startedAtUtc?: string | null;
  completedAtUtc?: string | null;
}

/** 拆解进度汇总（Agent 自述，不代表目标达成；与验收进度分列，设计 §6.3）。 */
export interface GoalTodoSummary {
  total: number;
  pending: number;
  inProgress: number;
  completed: number;
  blocked: number;
  currentSlug?: string | null;
  blockedSlugs: string[];
}

/** GET /api/v1/goals/{goalId}/todo 的响应快照。found=false = Agent 尚未写拆解（非错误）。 */
export interface GoalTodoSnapshot {
  goalRunId: string;
  found: boolean;
  listId?: string | null;
  title?: string | null;
  revision: number;
  items: GoalTodoItem[];
  summary?: GoalTodoSummary | null;
}

/** 读取会话当前 Goal（优先活动 Goal，无则返回最近终态 Goal 供回执展示）。 */
export async function getConversationGoal(
  workspaceId: string,
  conversationId: string,
): Promise<{ goal: GoalSnapshot | null }> {
  return request(
    `/api/v1/conversations/${encodeURIComponent(conversationId)}/goal`,
    {
      method: 'GET',
      headers: { 'X-Workspace-Id': workspaceId },
    },
  );
}

/** 结构化 Goal 命令（与 /goal slash 文本共用同一服务端语义与幂等键）。 */
export async function executeGoalCommand(
  workspaceId: string,
  conversationId: string,
  req: {
    agentId: string;
    clientRequestId: string;
    action: GoalAction;
    objective?: string;
    rounds?: number;
    reason?: string;
    expectedVersion?: number;
  },
): Promise<GoalCommandResponse> {
  return request(
    `/api/v1/conversations/${encodeURIComponent(conversationId)}/goals/commands`,
    {
      method: 'POST',
      data: req,
      headers: { 'X-Workspace-Id': workspaceId },
    },
  );
}

/** 读取 Goal 计划步骤（只读端点，不需要 X-Workspace-Id；404 = goal_not_found 或端点未部署）。 */
export async function getGoalSteps(goalId: string): Promise<GoalStepsSnapshot> {
  return request(`/api/v1/goals/${encodeURIComponent(goalId)}/steps`, {
    method: 'GET',
    skipErrorHandler: true,
  });
}

/** 读取 Goal 归属 Agent 的拆解 TODO（只读；归属 Agent 由服务端从 goal 解析，不传 agent）。 */
export async function getGoalTodo(goalId: string): Promise<GoalTodoSnapshot> {
  return request(`/api/v1/goals/${encodeURIComponent(goalId)}/todo`, {
    method: 'GET',
    skipErrorHandler: true,
  });
}
