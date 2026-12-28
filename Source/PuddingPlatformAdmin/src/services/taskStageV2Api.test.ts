import { request } from '@umijs/max';
import { taskStageV2Api, stageError, stageErrors } from './taskStageV2Api';

jest.mock('@umijs/max', () => ({ request: jest.fn() }));
const api = taskStageV2Api('w /');
const req = request as jest.Mock;
beforeEach(() => {
  req.mockClear();
});

it('uses encoded workspace and resource ids and the frozen methods for settings', async () => {
  const expectedVersion = 6;
  const template = { name: 'test', steps: [], isDefault: false };
  const pack = {
    name: 'verify',
    scope: 'user' as const,
    promptInstructions: '验证',
    isEnabled: true,
    checklistItems: [],
  };
  await api.templates.list();
  await api.templates.create(template);
  await api.templates.update('x/y', { ...template, expectedVersion });
  await api.templates.remove('x/y');
  await api.packs.list();
  await api.packs.create(pack);
  await api.packs.update('x/y', { ...pack, expectedVersion });
  await api.packs.remove('x/y');
  await api.throttling();
  await api.saveThrottling({
    enabled: true,
    autoResearchBacklogEnabled: false,
    maxConcurrentResearch: 2,
    maxConcurrentPlan: 0,
    maxConcurrentImplement: 1,
    maxConcurrentVerify: 3,
    maxConcurrentPerCliAgent: 1,
    priorityStrategy: 'priority_then_fifo',
    expectedRevision: 9,
  });
  const root = '/api/workspaces/w%20%2F/';
  expect(
    req.mock.calls.map(([url, config]) => config.method + ' ' + url),
  ).toEqual([
    ...['dispatch-policy-templates', 'verification-rule-packs'].flatMap(
      (name) => [
        'GET ' + root + name,
        'POST ' + root + name,
        'PUT ' + root + name + '/x%2Fy',
        'DELETE ' + root + name + '/x%2Fy',
      ],
    ),
    'GET ' + root + 'dispatch-throttling',
    'PUT ' + root + 'dispatch-throttling',
  ]);
  expect(req.mock.calls[2][1].data.expectedVersion).toBe(6);
  expect(req.mock.calls[6][1].data.expectedVersion).toBe(6);
  expect(req.mock.calls[9][1].data.expectedRevision).toBe(9);
});
it('routes stage changes, crew, task preferences and batch with their own version fields', async () => {
  const id = 'a/b',
    sid = 'c#d',
    expectedVersion = 3,
    expectedTaskVersion = 7;
  const items = [{ itemId: '1', checked: true, evidence: 'ok' }];
  await api.room(id);
  await api.applyTemplate(id, { templateId: 'std', expectedTaskVersion });
  await api.updateStage(id, sid, {
    expectedVersion,
    allowedPoolIds: ['pool_coding'],
    agentAcquisitionMode: 'reuse_then_spawn',
  });
  await api.dispatch(id, sid);
  await api.checklist(id, sid, items);
  await api.deliver(id, sid, { summary: 'ok' });
  await api.decide(id, sid, { decision: 'passed', expectedVersion, expectedTaskVersion });
  await api.rollback(id, sid, {
    targetStageKey: 'plan',
    reason: '范围过大',
    expectedTaskVersion,
    expectedVersion,
  });
  await api.addSlot(id, { role: 'lead', agentId: 'A' });
  await api.removeSlot(id, 'a/b');
  await api.patchTask(id, {
    expectedVersion,
    priority: 'p1',
    autoDispatchEnabled: false,
    dispatchPolicyTemplateId: 'std',
    verificationRulePackIds: ['x'],
    executionWindow: 'anytime',
    preferredAgentId: 'a',
  });
  await api.batchPolicy({ taskIds: [id], initializeStages: true });
  const base = '/api/workspaces/w%20%2F/tasks/',
    task = base + 'a%2Fb',
    stage = task + '/stages/c%23d';
  expect(
    req.mock.calls.map(([url, config]) => config.method + ' ' + url),
  ).toEqual([
    'GET ' + task + '/room',
    'POST ' + task + '/stages/apply-template',
    'PUT ' + stage,
    ...['dispatch', 'checklist', 'deliver', 'decide', 'rollback'].map(
      (action) => 'POST ' + stage + '/' + action,
    ),
    'POST ' + task + '/crew/slots',
    'DELETE ' + task + '/crew/slots/a%2Fb',
    'PATCH ' + task,
    'POST ' + base + 'batch-dispatch-policy',
  ]);
  expect(req.mock.calls[4][1].data).toEqual({ items });
  expect(req.mock.calls[6][1].data).toEqual({ decision: 'passed', expectedVersion, expectedTaskVersion });
  expect(req.mock.calls[7][1].data).toEqual({
    targetStageKey: 'plan',
    reason: '范围过大',
    expectedTaskVersion,
    expectedVersion,
  });
});
it.each(
  Object.keys(stageErrors),
)('translates %s without displaying server internals', (code) => {
  expect(stageError({ response: { data: { code } } })).toBe(stageErrors[code]);
  expect(stageError({ code })).not.toContain('stage.');
  if (code === 'stage.model_tier_forbidden')
    expect(stageError({ code })).toMatch(/flash.*编码.*规划.*验收/);
});
