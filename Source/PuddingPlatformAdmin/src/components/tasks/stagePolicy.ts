import type {
  AgentCapabilityTier,
  DispatchPolicyStepConfigDto,
  StageHistory,
  StageKey,
  TaskRoomDto,
  TaskStageDto,
} from '@/services/taskStageV2Api';
import type { TaskDto } from '@/pages/workspace-tasks/types';

const poolTiers: Record<string, AgentCapabilityTier> = {
  pool_lightweight: 'lightweight',
  pool_reasoning: 'reasoning',
  pool_coding: 'coding_cli',
  pool_reviewer: 'reviewer_cli',
};
const tierNames: Record<AgentCapabilityTier, string> = {
  lightweight: '轻量处理',
  reasoning: '深度推理',
  coding_cli: '编码',
  reviewer_cli: '独立验收',
};

export function capabilityName(poolId: string) {
  return tierNames[poolTiers[poolId]] ?? '自定义';
}

export function needsWriteScope(room: TaskRoomDto, current: TaskStageDto) {
  // The hold reason persists after saving the scope until a separate decision.
  const scopes = room.task.writeScopes;
  if (scopes?.length && scopes.every((path) => path.trim())) return false;
  if (current.waitingReason === 'write_scope_required') return true;
  if (current.stageKey !== 'research' && current.stageKey !== 'plan') return false;

  // Ask at the last human review before implementation, using per-task overrides.
  const step = (key: StageKey) => ({
    ...room.policyTemplate?.steps.find((s) => s.stageKey === key),
    ...room.stages.find((s) => s.stageKey === key),
  });
  const implementation = step('implement');
  if (
    !implementation.stageKey ||
    implementation.enabled === false ||
    implementation.status === 'skipped'
  )
    return false;
  if (current.stageKey === 'plan') return true;
  const plan = step('plan');
  const humanPlan =
    plan.requireHumanApproval ||
    plan.gateMode === 'human_checkpoint' ||
    plan.gateMode === 'auto_then_human';
  return !plan.stageKey || plan.enabled === false || plan.status === 'skipped' || !humanPlan;
}

export function stagePoolOptions<
  T extends { isEnabled: boolean; allowCodeWrite: boolean },
>(options: T[], key: StageKey) {
  return options.map((pool) => ({
    ...pool,
    disabled: !pool.isEnabled || (key === 'implement' && !pool.allowCodeWrite),
  }));
}

// An explicit rule pack list rebuilds verification checks, even when the list is unchanged.
export function policyChanges(
  original: Pick<
    TaskDto,
    'dispatchPolicyTemplateId' | 'verificationRulePackIds'
  >,
  next: Pick<TaskDto, 'dispatchPolicyTemplateId' | 'verificationRulePackIds'>,
) {
  const before = original.verificationRulePackIds ?? [];
  const after = next.verificationRulePackIds ?? [];
  const changed =
    before.length !== after.length || before.some((id, i) => id !== after[i]);
  return {
    ...(next.dispatchPolicyTemplateId &&
    original.dispatchPolicyTemplateId !== next.dispatchPolicyTemplateId
      ? { dispatchPolicyTemplateId: next.dispatchPolicyTemplateId }
      : {}),
    ...(changed ? { verificationRulePackIds: after } : {}),
  };
}

export function stageHistory(events: StageHistory[], stage: TaskStageDto) {
  return events.flatMap((event) => {
    if (
      event.eventType !== 'task.stage.rolled_back' &&
      event.eventType !== 'task.stage.verdict'
    )
      return [];
    const snapshot = event.snapshot;
    const source = snapshot?.rejected ?? snapshot?.stage ?? event;
    const targetStageKey = snapshot?.targetStageKey ?? event.targetStageKey;
    if (
      source.stageId !== stage.stageId &&
      source.stageKey !== stage.stageKey &&
      targetStageKey !== stage.stageKey
    )
      return [];
    return [
      {
        ...event,
        stageKey: source.stageKey,
        targetStageKey,
        reason: snapshot?.reason ?? event.reason,
        decision: snapshot?.decision ?? event.decision,
        round: snapshot?.round ?? event.round,
      },
    ];
  });
}

export function validateSteps(steps: DispatchPolicyStepConfigDto[]) {
  const [research, plan, implement, verify, approve, archive] = steps;
  if (!research.enabled || !archive.enabled) return '请保留调研和归档阶段。';
  if (implement.enabled !== verify.enabled)
    return '实施与测试验收需要同时启用或停用。';
  if (
    !approve.enabled &&
    (implement.enabled || plan.enabled || !research.requireHumanApproval)
  )
    return '只有纯调研模板可以跳过用户确认。请启用用户确认，或仅保留调研和归档并在调研后人工确认。';
  for (const step of steps.slice(0, 4)) {
    if (!step.allowedPoolIds.length)
      return '请为“' + step.title + '”选择模型池。';
    if (
      ['plan', 'implement', 'verify'].includes(step.stageKey) &&
      step.enabled &&
      !step.excludedModelPatterns.some(
        (pattern) => pattern.toLowerCase() === '*flash*',
      )
    )
      return (
        '请在“' +
        step.title +
        '”的排除列表中保留 *flash*，避免把复杂工作派给轻量模型。'
      );
  }
  return undefined;
}
