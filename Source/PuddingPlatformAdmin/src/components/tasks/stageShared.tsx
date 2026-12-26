import React, {
  useCallback,
  useEffect,
  useMemo,
  useRef,
  useState,
} from 'react';
import { Alert, Button, Form, Select, Spin } from 'antd';
import {
  taskStageV2Api,
  stageError,
  type StageKey,
  type StageStatus,
  type AgentCapabilityTier,
  type DispatchPolicyStepConfigDto,
} from '@/services/taskStageV2Api';
import type { WorkspaceAgentDto } from '@/services/platform/api';

export const stageKeys: StageKey[] = [
  'research',
  'plan',
  'implement',
  'verify',
  'approve',
  'archive',
];
export const stageNames: Record<StageKey, string> = {
  research: '调研',
  plan: '规划',
  implement: '实施',
  verify: '测试验收',
  approve: '用户确认',
  archive: '归档',
};
export const statuses: Record<StageStatus, string> = {
  pending: '等待上一步',
  ready: '待派单',
  running: '进行中',
  verifying: '验收中',
  waiting_human: '等待审批',
  rejected: '已打回',
  passed: '已完成',
  blocked: '受阻',
  skipped: '已跳过',
};
export const tiers: Record<AgentCapabilityTier, string> = {
  lightweight: '轻量处理',
  reasoning: '深度推理',
  coding_cli: '本机编码',
  reviewer_cli: '独立验收',
};
export const tierOptions = Object.entries(tiers).map(([value, label]) => ({
  value,
  label,
}));
export const flashHint =
  '默认排除 *flash*。禁止将 flash 模型用于编码、复杂规划和验收。验收须由其他智能体完成。';
export const readOnlyHint =
  '你在此工作区只能查看。如需修改，请联系管理员开通编辑权限。';
export const grid: React.CSSProperties = {
  display: 'grid',
  gridTemplateColumns: 'repeat(auto-fit,minmax(min(100%,210px),1fr))',
  columnGap: 14,
};
export function defaultStep(stageKey: StageKey): DispatchPolicyStepConfigDto {
  const human = ['research', 'plan', 'approve'].includes(stageKey);
  return {
    stageKey,
    title: stageNames[stageKey],
    enabled: true,
    requireHumanApproval: human,
    gateMode:
      stageKey === 'approve'
        ? 'human_checkpoint'
        : human
          ? 'auto_then_human'
          : stageKey === 'verify'
            ? 'agent_review'
            : 'auto_gate',
    allowedTiers:
      stageKey === 'approve'
        ? []
        : stageKey === 'verify'
          ? ['coding_cli', 'reviewer_cli']
          : ['implement', 'archive'].includes(stageKey)
            ? ['coding_cli']
            : ['reasoning', 'coding_cli'],
    excludedModelPatterns: stageKey === 'approve' ? [] : ['*flash*'],
    preferredAgentIds: [],
    promptTemplate: '',
    rulePackIds: [],
    maxRounds: 3,
    timeoutSeconds: 1800,
    ...(stageKey === 'archive' ? { autoPush: false } : {}),
  };
}
export function agentOptions(agents: WorkspaceAgentDto[]) {
  return agents
    .filter((a) => a.isEnabled !== false && !a.isFrozen)
    .map((a) => ({
      value: a.agentId,
      label: a.displayName || a.name || a.agentId,
    }));
}

// Ignore stale responses when changing workspace/task. Keep the last snapshot visible on event refresh.
export function useSnapshot<T>(
  load: () => Promise<T>,
  revision: unknown = 0,
  enabled = true,
) {
  const latest = useRef(0);
  const [result, set] = useState<{
    source: typeof load;
    data?: T;
    error?: string;
  }>();
  const retry = useCallback(async () => {
    const requestId = ++latest.current;
    try {
      const data = await load();
      if (requestId === latest.current) {
        set({ source: load, data });
        return data;
      }
    } catch (error) {
      if (requestId === latest.current)
        set((old) => ({
          source: load,
          data: old?.source === load ? old.data : undefined,
          error: stageError(error),
        }));
    }
    return undefined;
  }, [load]);
  useEffect(() => {
    if (enabled) void retry();
    return () => {
      latest.current += 1;
    };
  }, [retry, revision, enabled]);
  const current = result?.source === load ? result : undefined;
  const feedback = current?.error ? (
    <Alert
      type="warning"
      message={current.error}
      action={
        <Button size="small" onClick={retry}>
          重试
        </Button>
      }
    />
  ) : enabled && !current ? (
    <Spin size="small" />
  ) : null;
  return { data: current?.data, error: current?.error, retry, feedback };
}
export function usePolicies(workspace: string, enabled = true) {
  const api = useMemo(() => taskStageV2Api(workspace), [workspace]);
  const templates = useSnapshot(api.templates.list, 0, enabled);
  const packs = useSnapshot(api.packs.list, 0, enabled);
  return {
    api,
    templates,
    packs,
    templateOptions:
      templates.data?.items?.map((t) => ({
        value: t.templateId,
        label: t.name,
      })) ?? [],
    packOptions:
      packs.data?.items
        ?.filter((p) => p.isEnabled)
        .map((p) => ({ value: p.packId, label: p.name })) ?? [],
  };
}
export function PolicyFields({
  workspace,
  eager = false,
  batch = false,
}: {
  workspace: string;
  eager?: boolean;
  batch?: boolean;
}) {
  const [active, activate] = useState(false);
  const { templateOptions, packOptions, templates, packs } = usePolicies(
    workspace,
    eager || active,
  );
  const props = {
    allowClear: true,
    showSearch: true,
    optionFilterProp: 'label',
    onFocus: () => activate(true),
    onOpenChange: (open: boolean) => open && activate(true),
  };
  return (
    <>
      <Form.Item
        name="dispatchPolicyTemplateId"
        label="调度策略模板"
        extra={templates.feedback}
      >
        <Select
          {...props}
          options={templateOptions}
          placeholder={batch ? '不更改模板' : '可选，按阶段推进'}
          notFoundContent={
            <Button onClick={templates.retry}>暂无模板，重新加载</Button>
          }
        />
      </Form.Item>
      <Form.Item
        name="verificationRulePackIds"
        label="附加验收规则包"
        extra={packs.feedback}
      >
        <Select
          {...props}
          mode="multiple"
          options={packOptions}
          placeholder={batch ? '不更改规则包' : '可多选'}
          notFoundContent={
            <Button onClick={packs.retry}>暂无可用规则包，重新加载</Button>
          }
        />
      </Form.Item>
    </>
  );
}
