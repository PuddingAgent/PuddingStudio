import * as React from 'react';
import { App } from 'antd';
import {
  act,
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from '@testing-library/react';
import { request } from '@umijs/max';
type TaskDto = import('@/pages/workspace-tasks/types').TaskDto;
import { closeTask } from '@/services/platform/api';
import { TaskStageRoom } from './TaskStageRoom';
import { stageKeys, stageNames } from './stageShared';
type StageKey = import('@/services/taskStageV2Api').StageKey;

jest.mock('@umijs/max', () => ({ request: jest.fn() }));
jest.mock('@/services/platform/api', () => ({
  cancelTask: jest.fn(),
  closeTask: jest.fn(),
}));
const req = request as jest.Mock;
const task = {
  workspaceId: 'ws',
  taskId: 't',
  status: 'InProgress',
  version: 18,
} as TaskDto;
function setup(
  at: StageKey = 'approve',
  readOnly = false,
  status = 'waiting_human',
  review?: import('./useTaskInbox').InboxReview,
  waitingReason?: string,
) {
  const stages = stageKeys.map((stageKey, i) => ({
    stageId: 's' + i,
    stageKey,
    waitingReason: stageKey === at ? waitingReason : undefined,
    deliveryId: stageKey === 'plan' ? 'd1' : undefined,
    delivery:
      stageKey === 'implement' && at === 'approve'
        ? {
            branch: 'feat/room',
            headCommit: 'b2885d5',
            changedFilesSummary: '修改项目室',
            executedChecks: ['单元测试通过'],
          }
        : undefined,
    round: 2,
    version: 7,
    status:
      stageKey === at
        ? status
        : i < stageKeys.indexOf(at)
          ? 'passed'
          : 'pending',
  }));
  const checks = (n: number) =>
    Array.from({ length: n }, (_, i) => ({
      itemId: 'i' + i,
      title: '检查' + i,
      code: 'c' + i,
      source: 'builtin',
      checked: false,
      required: true,
    }));
  const room = {
    task: { ...task, writeScopes: ['src'] },
    stages,
    recentTimeline: [
      {
        eventType: 'task.stage.rolled_back',
        snapshot: {
          rejected: { stageId: 's4', stageKey: 'approve' },
          targetStageKey: 'plan',
          round: 2,
          reason: '请补充测试方案',
        },
      },
    ],
    checklistsByStageId: {
      s0: checks(5),
      s3: [
        ...checks(8),
        {
          itemId: 'scope',
          code: 'verify.no_out_of_scope_diff',
          title: '核对范围',
          source: 'builtin',
          required: true,
          checked: false,
          evidence: 'docs/extra.md',
        },
        {
          itemId: 'pack',
          title: '额外验收',
          source: 'rule_pack',
          required: true,
          evidence: '已核查',
          checked: true,
        },
      ],
    },
  };
  req
    .mockReset()
    .mockImplementation(async (url: string) =>
      url.endsWith('/room') ? room : { items: [] },
    );
  render(
    <App>
      <TaskStageRoom
        workspace="ws"
        task={task}
        agents={[]}
        readOnly={readOnly}
        review={review}
        onChanged={jest.fn()}
      />
    </App>,
  );
  return screen.findByRole('navigation', { name: '阶段进度' });
}
it.each([
  ['ready', 'waiting_for_matching_tier_agent', /强模型.*验收.*等待.*智能体空闲/],
  ['ready', 'waiting_for_matching_pool', /检查所选模型池/],
  ['ready', 'stage_limit', /阶段的并发上限/],
  ['ready', 'waiting_dependency', /等待前置任务完成/],
  ['ready', 'dependency_broken', /前置任务未能完成/],
  ['ready', 'write_scope_conflict', /其他任务正在修改/],
  ['ready', 'stage.agent_busy', /智能体正在忙/],
  ['blocked', 'stage.timeout', /阶段执行超时/],
  ['blocked', 'stage.execution_failed', /阶段执行失败/],
  ['blocked', 'stage.model_unavailable', /所选模型已不可用/],
  ['blocked', 'stage.operator_unavailable', /执行账号无法修改/],
  ['blocked', 'stage.project_unavailable', /无法打开项目/],
  ['blocked', 'stage.reclaim_failed', /未能释放任务智能体/],
  ['blocked', 'stage.worktree_changed', /工作目录.*变动/],
  ['blocked', 'stage.write_scope_conflict', /核对允许修改的范围/],
  ['blocked', 'stage.evidence_incomplete', /交付证据不完整/],
  ['blocked', 'rate_limited', /请求过于频繁/],
  ['blocked', 'insufficient_balance', /余额不足/],
  ['blocked', 'circuit_open', /模型服务暂时不可用/],
  ['blocked', 'cli_start_failed', /命令行工具启动失败/],
  ['blocked', 'no_output_timeout', /未在规定时间内返回/],
  ['blocked', 'stage.unknown', /刷新后重试/],
] as const)('%s 阶段显示 %s 的中文原因', async (status, reason, message) => {
  await setup('implement', false, status, undefined, reason);
  expect(screen.getByText(message).closest('[role="alert"]')).toBeTruthy();
  expect(screen.queryByText(reason)).toBeNull();
});

it('shows six stages, five research checks, nine verification checks and folded rule evidence', async () => {
  const nav = within(await setup('research'));
  expect(nav.getAllByRole('button')).toHaveLength(6);
  expect(nav.getByText('调研完成 ✅')).toBeTruthy();
  expect(screen.getAllByRole('checkbox')).toHaveLength(5);
  expect(
    screen.getByRole<HTMLInputElement>('checkbox', { name: '检查0' }).disabled,
  ).toBe(true);
  expect(screen.queryByText('调整阶段')).toBeNull();
  fireEvent.click(nav.getByRole('button', { name: /测试验收/ }));
  expect(screen.getAllByRole('checkbox')).toHaveLength(10);
  const warning = within(screen.getByRole('alert'));
  expect(warning.getByText(/是否超出计划范围/)).toBeTruthy();
  expect(warning.getByText('docs/extra.md')).toBeTruthy();
  expect(screen.getByText('规则包')).toBeTruthy();
  expect(screen.getByText('已核查').closest('details')?.open).toBe(false);
});
it.each([
  ['builtin', true, '已核对'],
  ['builtin', false, '   '],
  ['rule_pack', false, '其他规则的说明'],
] as const)('范围检查不误报（%s，已勾选 %s，证据 %s）', async (source, checked, evidence) => {
  const room = {
    task,
    stages: [{ stageId: 'v', stageKey: 'verify', status: 'running', round: 1, version: 3 }],
    checklistsByStageId: {
      v: [{ itemId: 'scope', code: 'verify.no_out_of_scope_diff', title: '核对范围',
        required: true, source, checked, evidence }],
    },
  };
  req.mockReset().mockImplementation(async (url: string) => url.endsWith('/room') ? room : { items: [] });
  render(<App><TaskStageRoom workspace="ws" task={task} agents={[]} onChanged={jest.fn()} /></App>);
  await screen.findByRole('checkbox', { name: '核对范围' });
  expect(screen.queryByText(/超出计划范围/)).toBeNull();
});
it('requires evidence for mandatory checks and updates only the chosen item', async () => {
  await setup('research', false, 'running');
  fireEvent.click(screen.getByRole('checkbox', { name: '检查0' }));
  const submit = await screen.findByText('保存检查结果');
  expect(submit.closest('button')?.disabled).toBe(true);
  fireEvent.change(screen.getByLabelText('检查证据'), {
    target: { value: ' 调研记录 ' },
  });
  fireEvent.click(submit);
  await waitFor(() =>
    expect(req).toHaveBeenCalledWith(
      '/api/workspaces/ws/tasks/t/stages/s0/checklist',
      expect.objectContaining({
        data: {
          expectedVersion: 7,
          items: [{ itemId: 'i0', checked: true, evidence: '调研记录' }],
        },
      }),
    ),
  );
});
it.each([
  'research',
  'plan',
  'implement',
] as const)('rollback to %s requires a nonblank reason and both versions', async (target) => {
  await setup();
  fireEvent.click(screen.getByText(/否决 \/ 打回/));
  const ok = await screen.findByText('确认打回');
  fireEvent.change(screen.getByLabelText('打回原因'), {
    target: { value: '   ' },
  });
  expect(ok.closest('button')?.disabled).toBe(true);
  fireEvent.mouseDown(screen.getByRole('combobox', { name: '打回至' }));
  expect(screen.queryByText('打回至归档')).toBeNull();
  expect(screen.queryByText('重做本阶段')).toBeNull();
  if (target !== 'implement')
    fireEvent.click(await screen.findByText('打回至' + stageNames[target]));
  fireEvent.change(screen.getByLabelText('打回原因'), {
    target: { value: ' 请重做 ' },
  });
  fireEvent.click(ok);
  await waitFor(() =>
    expect(req).toHaveBeenCalledWith(
      '/api/workspaces/ws/tasks/t/stages/s4/rollback',
      expect.objectContaining({
        data: {
          targetStageKey: target,
          reason: '请重做',
          expectedTaskVersion: 18,
          expectedVersion: 7,
        },
      }),
    ),
  );
});
it.each([
  'research',
  'plan',
  'implement',
] as const)('rejects %s in place with the stage version and a reason', async (key) => {
  await setup(key);
  fireEvent.click(screen.getByText(/否决 \/ 打回/));
  const ok = await screen.findByText('确认打回');
  expect(screen.getByText('重做本阶段（' + stageNames[key] + '）')).toBeTruthy();
  expect(ok.closest('button')?.disabled).toBe(true);
  fireEvent.change(screen.getByLabelText('打回原因'), {
    target: { value: ' 补充范围 ' },
  });
  fireEvent.click(ok);
  await waitFor(() =>
    expect(req).toHaveBeenCalledWith(
      '/api/workspaces/ws/tasks/t/stages/s' +
        stageKeys.indexOf(key) +
        '/decide',
      expect.objectContaining({
        data: {
          decision: 'rejected',
          reason: '补充范围',
          expectedTaskVersion: 18,
          expectedVersion: 7,
          deliveryId: key === 'plan' ? 'd1' : undefined,
        },
      }),
    ),
  );
  expect(req.mock.calls.some(([url]) => url.endsWith('/rollback'))).toBe(false);
});

it('shows submitted evidence at approval and limits rollback records to affected stages', async () => {
  const nav = within(await setup());
  expect(screen.getByText(/不自动推送/)).toBeTruthy();
  expect(screen.getByText('feat/room')).toBeTruthy();
  expect(screen.getByText('b2885d5')).toBeTruthy();
  expect(screen.getByText('单元测试通过')).toBeTruthy();
  expect(screen.getByText(/请补充测试方案/)).toBeTruthy();
  fireEvent.click(nav.getByRole('button', { name: /调研/ }));
  expect(screen.queryByText(/请补充测试方案/)).toBeNull();
  fireEvent.click(nav.getByRole('button', { name: /规划/ }));
  expect(screen.getByText(/请补充测试方案/)).toBeTruthy();
});

it('最终确认没有自身交付时展示已通过阶段的证据和归档推送设置', async () => {
  const room = {
    task, checklistsByStageId: {}, stages: [
      { stageId: 's0', stageKey: 'research', status: 'passed', round: 2,
        delivery: { summary: '本轮调研结论' } },
      { stageId: 's1', stageKey: 'plan', status: 'skipped', round: 1,
        delivery: { summary: '跳过的规划' } },
      { stageId: 's4', stageKey: 'approve', status: 'ready', version: 7, round: 2 },
      { stageId: 's5', stageKey: 'archive', status: 'pending', autoPush: true },
    ],
  };
  req.mockReset().mockImplementation(async (url: string) => url.endsWith('/room') ? room : { items: [] });
  render(<App><TaskStageRoom workspace="ws" task={task} agents={[]} onChanged={jest.fn()}
    review={{ kind: 'stage', workspace: 'ws', reason: '', sinceUtc: '', version: 18,
      stageKey: 'approve', stageId: 's4', stageVersion: 7, round: 2 }} /></App>);
  await screen.findByText(/按当前设置推送到远端/);
  expect(screen.getByText('本轮调研结论')).toBeTruthy();
  expect(screen.queryByText('跳过的规划')).toBeNull();
  expect(screen.queryByText('重新加载证据')).toBeNull();
  expect(screen.getByText(/同意，进入下一步/).closest('button')?.disabled).toBe(false);
});

it('只允许在待审阶段决定，返回后使用原交付与两个版本', async () => {
  const nav = within(await setup('plan'));
  fireEvent.click(nav.getByRole('button', { name: /实施/ }));
  expect(screen.queryAllByText(/同意，进入下一步|否决 \/ 打回/)).toHaveLength(0);
  fireEvent.click(screen.getByText(/返回待审阶段 · 规划/));
  await act(async () => {
    fireEvent.click(screen.getByText(/同意，进入下一步/));
  });
  expect(req).toHaveBeenCalledWith(
    '/api/workspaces/ws/tasks/t/stages/s1/decide',
    expect.objectContaining({
      data: { decision: 'passed', expectedTaskVersion: 18, expectedVersion: 7, deliveryId: 'd1' },
    }),
  );
});
it('待审交付缺少证据时可以重新读取，不自动提交决定', async () => {
  await setup('plan');
  const newer = { task, checklistsByStageId: {}, stages: [{
    stageId: 's1', stageKey: 'plan', round: 3, version: 8, status: 'waiting_human',
    deliveryId: 'd2', delivery: { summary: '补齐验收步骤' },
  }] };
  req.mockImplementation(async (url: string) => url.endsWith('/room') ? newer : { items: [] });
  fireEvent.click(screen.getByText('重新加载证据'));
  expect(await screen.findByText('补齐验收步骤')).toBeTruthy();
  expect(screen.queryByText('重新加载证据')).toBeNull();
  expect(req.mock.calls.some(([url]) => url.endsWith('/decide'))).toBe(false);
});

it('验收时打回默认指向实施，并使用跨阶段接口', async () => {
  await setup('verify');
  expect(screen.getByText(/必选检查项还没完成/)).toBeTruthy();
  expect(screen.getByText(/同意，进入下一步/).closest('button')?.disabled).toBe(true);
  fireEvent.click(screen.getByText(/否决 \/ 打回/));
  expect(await screen.findByText('打回至实施')).toBeTruthy();
  expect(screen.queryByText(/重做本阶段/)).toBeNull();
  fireEvent.change(screen.getByLabelText('打回原因'), { target: { value: ' 缺少回归记录 ' } });
  fireEvent.click(screen.getByText('确认打回'));
  await waitFor(() => expect(req).toHaveBeenCalledWith('/api/workspaces/ws/tasks/t/stages/s3/rollback',
    expect.objectContaining({ data: { targetStageKey: 'implement', reason: '缺少回归记录',
      expectedTaskVersion: 18, expectedVersion: 7 } })));
  expect(req.mock.calls.some(([url]) => url.endsWith('/decide'))).toBe(false);
});
it.each([
  { version: 17 }, { workspace: 'another' }, { stageId: 'old' }, { stageKey: 'plan' },
  { stageVersion: 6 }, { round: 1 }, { deliveryId: 'old' },
])('原提醒有一项变化时不能决定 %j', async (difference) => {
  await setup('approve', false, 'ready', {
    kind: 'stage', workspace: 'ws', reason: '', sinceUtc: '', version: 18,
    stageKey: 'approve', stageId: 's4', stageVersion: 7, round: 2, ...difference,
  });
  expect(screen.getByText('查看最新交付')).toBeTruthy();
  expect(screen.queryAllByText(/同意，进入下一步|否决 \/ 打回/)).toHaveLength(0);
});

it.each([
  ['自动规划', { gateMode: 'auto_gate' }, true, true],
  ['跳过规划', { status: 'skipped' }, true, true],
  ['人工规划', { requireHumanApproval: true }, true, false],
  ['自动后人工确认', { gateMode: 'auto_then_human' }, true, false],
  ['沿用模板人工规划', {}, true, false],
  ['纯调研', { enabled: false }, false, false],
] as const)('%s按本卡实际阶段判断调研审阅是否需要补录范围', async (_, plan, enabled, required) => {
  const room = {
    task, checklistsByStageId: {},
    policyTemplate: { steps: [{ stageKey: 'plan', gateMode: 'human_checkpoint' }] },
    stages: [
      { stageKey: 'research', stageId: 'r', version: 7, round: 1, status: 'waiting_human' },
      { stageKey: 'plan', stageId: 'p', status: 'pending', ...plan },
      { stageKey: 'implement', stageId: 'i', status: 'pending', enabled },
    ],
  };
  req.mockReset().mockImplementation(async (url: string) => url.endsWith('/room') ? room : { items: [] });
  render(<App><TaskStageRoom workspace="ws" task={task} agents={[]} onChanged={jest.fn()} /></App>);
  await screen.findByText(/调研 · 等待审批/);
  expect(!!screen.queryByLabelText('允许修改的范围')).toBe(required);
  expect(!!screen.queryByText(/同意，进入下一步/)).toBe(!required);
});

it.each([
  ['自动规划转为人工确认', 'auto_gate', 'write_scope_required'],
  ['人工规划', 'human_checkpoint', undefined],
])('%s时，保存范围后按新任务版本单独审批', async (_, gateMode, waitingReason) => {
  const stage = { stageKey: 'plan', stageId: 'p', version: 8, round: 2, gateMode,
    status: 'waiting_human', waitingReason, deliveryId: 'd2' };
  let saved = false;
  req.mockReset().mockImplementation(async (url: string, options: { method: string }) => {
    if (options.method === 'PATCH') saved = true;
    if (url.endsWith('/room')) return {
      task: saved ? { ...task, version: 19, writeScopes: ['src/ui', 'tests'] } : task,
      stages: waitingReason ? [stage] : [stage, { stageKey: 'implement', stageId: 'i', status: 'pending' }],
      checklistsByStageId: {},
    };
    return { items: [] };
  });
  render(<App><TaskStageRoom workspace="ws" task={task} agents={[]} onChanged={jest.fn()} /></App>);
  await screen.findByText(/规划 · 等待审批/);
  expect(screen.getByText('实施前，请先填写允许修改的文件或目录')).toBeTruthy();
  expect(screen.queryByText(/同意，进入下一步/)).toBeNull();
  const save = screen.getByText('保存范围，继续审阅');
  expect(save.closest('button')?.disabled).toBe(true);
  fireEvent.change(screen.getByLabelText('允许修改的范围'), { target: { value: ' src/ui \n tests ' } });
  fireEvent.click(save);
  const pass = await screen.findByText(/同意，进入下一步/);
  expect(screen.queryByText('实施前，请先填写允许修改的文件或目录')).toBeNull();
  expect(req).toHaveBeenCalledWith('/api/workspaces/ws/tasks/t',
    expect.objectContaining({ method: 'PATCH', data: { expectedVersion: 18, writeScopes: ['src/ui', 'tests'] } }));
  expect(req.mock.calls.some(([url]) => url.endsWith('/decide'))).toBe(false);
  await act(async () => { fireEvent.click(pass); });
  expect(req).toHaveBeenCalledWith('/api/workspaces/ws/tasks/t/stages/p/decide',
    expect.objectContaining({ data: { expectedTaskVersion: 19, expectedVersion: 8, decision: 'passed', deliveryId: 'd2' } }));
});

it('keeps read-only progress inspectable but blocks changes', async () => {
  await setup('research', true);
  expect(screen.getByText(/否决 \/ 打回/).closest('button')?.disabled).toBe(true);
  expect(screen.getByText(/同意，进入下一步/).closest('button')?.disabled).toBe(
    true,
  );
  expect(screen.getByText(/只能查看/)).toBeTruthy();
  expect(
    screen.getByRole<HTMLInputElement>('checkbox', { name: '检查0' }).disabled,
  ).toBe(true);
});
it('requires a reason for closing and sends the task version', async () => {
  await setup();
  fireEvent.click(screen.getByText('关闭任务'));
  const confirm = await screen.findByText('确认关闭');
  expect(confirm.closest('button')?.disabled).toBe(true);
  fireEvent.change(screen.getByLabelText('关闭原因'), {
    target: { value: ' 需求取消 ' },
  });
  fireEvent.click(confirm);
  await waitFor(() =>
    expect(closeTask).toHaveBeenCalledWith('ws', 't', {
      reason: '需求取消',
      expectedVersion: 18,
    }),
  );
});

it('displays hit model pool, actual execution model, runtime parameters, failover timeline, and saves pool updates', async () => {
  const room = {
    task,
    stages: stageKeys.map((stageKey, i) => ({
      stageId: 's' + i,
      stageKey,
      round: 1,
      version: 4,
      status:
        stageKey === 'implement' ? 'blocked' : i < 2 ? 'passed' : 'pending',
      ...(stageKey === 'implement'
        ? {
            allowedPoolIds: ['pool_coding'],
            agentAcquisitionMode: 'reuse_then_spawn' as const,
            poolId: 'pool_coding',
            sourceKind: 'cli' as const,
            providerId: 'cli-codex-default',
            modelId: 'gpt-6.3-astra',
            modelParameters: { reasoningEffort: 'high', temperature: 0.2 },
          }
        : {}),
    })),
    checklistsByStageId: {},
    recentTimeline: [
      {
        event: 'stage.model_failover',
        stageId: 's2',
        stageKey: 'implement',
        poolId: 'pool_coding',
        fromSourceKind: 'cli',
        fromProviderId: 'cli-codex-default',
        fromModelId: 'gpt-6.3-astra',
        reasonCode: 'rate_limited',
        toSourceKind: 'api',
        toProviderId: 'deepseek',
        toModelId: 'deepseek-reasoner',
        occurredAtUtc: '2026-12-26T08:30:00Z',
      },
    ],
  };

  req.mockReset().mockImplementation(async (url: string) => {
    if (url.endsWith('/room')) return room;
    if (url === '/api/workspaces/ws/model-pools') {
      return [
        {
          poolId: 'pool_coding',
          scope: 'global',
          name: '主力编码池',
          isSystem: true,
          isEnabled: true,
          allowCodeWrite: true,
          routingStrategy: 'priority_overflow',
          agentAcquisitionMode: 'reuse_then_spawn',
          maxConcurrent: 4,
          excludedModelPatterns: [],
          members: [],
          version: 0,
        },
      ];
    }
    return { items: [] };
  });

  render(
    <App>
      <TaskStageRoom
        workspace="ws"
        task={task}
        agents={[]}
        onChanged={jest.fn()}
      />
    </App>,
  );

  await screen.findByText('命中池 · 主力编码池');
  expect(screen.getByText(/模型能力 · 编码/)).toBeTruthy();
  expect(
    screen.getByText(
      /执行模型 · \[本机 CLI\] cli-codex-default \/ gpt-6\.3-astra/,
    ),
  ).toBeTruthy();
  expect(screen.getByText(/推理强度 high · 温度 0\.2/)).toBeTruthy();
  expect(screen.getByText('自动切模记录（1）')).toBeTruthy();
  expect(screen.getByText('触发限流（429）')).toBeTruthy();
  expect(
    screen.getByText(/\[HTTP API\] deepseek \/ deepseek-reasoner/),
  ).toBeTruthy();

  fireEvent.click(screen.getByRole('button', { name: '调整阶段' }));
  await screen.findByText('调整实施');
  expect(screen.getByText(/允许代码写入/)).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: '保存阶段设置' }));

  await waitFor(() =>
    expect(req).toHaveBeenCalledWith(
      '/api/workspaces/ws/tasks/t/stages/s2',
      expect.objectContaining({
        method: 'PUT',
        data: expect.objectContaining({
          expectedVersion: 4,
          allowedPoolIds: ['pool_coding'],
          agentAcquisitionMode: 'reuse_then_spawn',
        }),
      }),
    ),
  );
}, 15000);
