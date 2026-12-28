import {
  capabilityName,
  policyChanges,
  stagePoolOptions,
  validateSteps,
} from './stagePolicy';
import { defaultStep, stageKeys } from './stageShared';

jest.mock('@umijs/max', () => ({ request: jest.fn() }));

it('maps the four built-in capabilities while leaving custom pools selectable', () => {
  expect(
    [
      'pool_lightweight',
      'pool_reasoning',
      'pool_coding',
      'pool_reviewer',
      'ours',
    ].map(capabilityName),
  ).toEqual(['轻量处理', '深度推理', '编码', '独立验收', '自定义']);
  const pools = [
    { isEnabled: true, allowCodeWrite: false },
    { isEnabled: false, allowCodeWrite: true },
    { isEnabled: true, allowCodeWrite: true },
  ];
  expect(
    stagePoolOptions(pools, 'implement').map((pool) => pool.disabled),
  ).toEqual([true, true, false]);
  expect(
    stagePoolOptions(pools, 'verify').map((pool) => pool.disabled),
  ).toEqual([false, true, false]);
});

it('accepts the standard and research-only workflows and rejects inconsistent stage combinations', () => {
  const steps = stageKeys.map(defaultStep);
  expect(validateSteps(steps)).toBeUndefined();
  expect(steps[5].autoPush).toBe(false);
  expect(steps[3].gateMode).toBe('auto_gate');
  steps[2].enabled = false;
  expect(validateSteps(steps)).toMatch(/实施与测试验收/);
  steps[3].enabled = steps[4].enabled = false;
  expect(validateSteps(steps)).toMatch(/用户确认/);
  steps[1].enabled = false;
  expect(validateSteps(steps)).toBeUndefined();
});

it('requires a model pool and protects complex phases from flash', () => {
  const steps = stageKeys.map(defaultStep);
  steps[3].excludedModelPatterns = [];
  expect(validateSteps(steps)).toMatch(/测试验收.*flash/);
  steps[3].excludedModelPatterns = ['*Flash*'];
  steps[2].allowedPoolIds = [];
  expect(validateSteps(steps)).toMatch(/实施.*模型池/);
});

it('omits unchanged settings, while preserving an explicit removal of the last pack', () => {
  const task = {
    dispatchPolicyTemplateId: 'std',
    verificationRulePackIds: ['doc'],
  };
  expect(policyChanges(task, { ...task })).toEqual({});
  expect(policyChanges(task, { ...task, verificationRulePackIds: [] })).toEqual(
    { verificationRulePackIds: [] },
  );
  expect(
    policyChanges(task, { ...task, dispatchPolicyTemplateId: 'fast' }),
  ).toEqual({ dispatchPolicyTemplateId: 'fast' });
  expect(policyChanges({}, task)).toEqual(task);
});
