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
) {
  const stages = stageKeys.map((stageKey, i) => ({
    stageId: 's' + i,
    stageKey,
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
    task,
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
          evidence: 'src/extra.ts',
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
        onChanged={jest.fn()}
      />
    </App>,
  );
  return screen.findByRole('navigation', { name: '阶段进度' });
}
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
  expect(screen.getByText(/发现超出计划范围/)).toBeTruthy();
  expect(screen.getByText('规则包')).toBeTruthy();
  expect(screen.getByText('已核查').closest('details')?.open).toBe(false);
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
] as const)('rollback to %s requires a nonblank reason and task version', async (target) => {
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
        },
      }),
    ),
  );
});
it.each([
  'research',
  'plan',
] as const)('rejects %s in place with the stage version and a reason', async (key) => {
  await setup(key);
  fireEvent.click(screen.getByText(/否决 \/ 打回/));
  const ok = await screen.findByText('确认打回');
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
  expect(screen.getByText('feat/room')).toBeTruthy();
  expect(screen.getByText('b2885d5')).toBeTruthy();
  expect(screen.getByText('单元测试通过')).toBeTruthy();
  expect(screen.getByText(/请补充测试方案/)).toBeTruthy();
  fireEvent.click(nav.getByRole('button', { name: /调研/ }));
  expect(screen.queryByText(/请补充测试方案/)).toBeNull();
  fireEvent.click(nav.getByRole('button', { name: /规划/ }));
  expect(screen.getByText(/请补充测试方案/)).toBeTruthy();
});

it('decides with stage version even while inspecting another stage', async () => {
  const nav = within(await setup('plan'));
  fireEvent.click(nav.getByRole('button', { name: /实施/ }));
  await act(async () => {
    fireEvent.click(screen.getByText(/同意，进入下一步/));
  });
  expect(req).toHaveBeenCalledWith(
    '/api/workspaces/ws/tasks/t/stages/s1/decide',
    expect.objectContaining({
      data: { decision: 'passed', expectedVersion: 7, deliveryId: 'd1' },
    }),
  );
});
it('keeps read-only progress inspectable but blocks changes', async () => {
  await setup('research', true);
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
