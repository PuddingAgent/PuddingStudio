import * as React from 'react';
import { App } from 'antd';
import { screen, fireEvent, waitFor } from '@testing-library/react';
import { renderTaskView as render } from '../../../tests/renderTaskView';
import { request } from '@umijs/max';
import { DispatchSettings } from './DispatchSettings';
import { defaultStep, stageKeys } from '@/components/tasks/stageShared';
type ModelPool = import('@/services/modelPoolApi').ModelPool;
type ModelPoolCandidatePreview =
  import('@/services/modelPoolApi').ModelPoolCandidatePreview;
type UnifiedModel = import('@/services/modelPoolApi').UnifiedModel;

jest.mock('@umijs/max', () => ({ request: jest.fn() }));
const req = request as jest.Mock;

const globalPoolsFixture: ModelPool[] = [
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
    excludedModelPatterns: ['*flash*'],
    members: [],
    version: 0,
  },
  {
    poolId: 'pool_reasoning',
    scope: 'global',
    name: '深度推理池',
    isSystem: true,
    isEnabled: true,
    allowCodeWrite: false,
    routingStrategy: 'priority_overflow',
    agentAcquisitionMode: 'reuse_then_spawn',
    maxConcurrent: 4,
    excludedModelPatterns: [],
    members: [
      {
        memberId: 'inherited-m',
        sourceKind: 'api',
        providerId: 'deepseek',
        modelId: 'deepseek-reasoner',
        priority: 1,
        weight: 1,
        maxConcurrent: 1,
        enabled: true,
      },
    ],
    version: 0,
  },
];

const workspacePoolsFixture: ModelPool[] = [
  {
    ...globalPoolsFixture[0],
    scope: 'workspace',
    isSystem: false,
    version: 3,
    name: '工作区覆盖编码池',
  },
  globalPoolsFixture[1],
  {
    poolId: 'ws-only-pool',
    scope: 'workspace',
    name: '工作区专属池',
    isSystem: false,
    isEnabled: true,
    allowCodeWrite: false,
    routingStrategy: 'cost_first',
    agentAcquisitionMode: 'reuse_resident_only',
    maxConcurrent: 2,
    excludedModelPatterns: [],
    members: [],
    version: 1,
  },
];

const catalogFixture: UnifiedModel[] = [
  {
    sourceKind: 'api',
    providerId: 'deepseek',
    modelId: 'deepseek-reasoner',
    providerName: 'DeepSeek',
    name: 'DeepSeek Reasoner',
    isAvailable: true,
    capabilityTags: ['reasoning'],
    providerMaxConcurrent: 10,
    maxConcurrent: 5,
    priceWindows: [],
  },
];

const candidatesFixture: ModelPoolCandidatePreview[] = [
  {
    memberId: 'm1',
    sourceKind: 'api',
    providerId: 'deepseek',
    modelId: 'deepseek-reasoner',
    maxConcurrent: 2,
  },
];

function mount(readOnly = false) {
  req.mockReset().mockImplementation(async (url: string, opts?: { method?: string; data?: unknown }) => {
    if (url.endsWith('/dispatch-policy-templates'))
      return {
        items: [
          {
            templateId: 'std',
            name: '标准研发',
            isSystem: true,
            version: 3,
            steps: stageKeys.map(defaultStep),
          },
        ],
      };
    if (url.endsWith('/dispatch-throttling'))
      return {
        revision: 8,
        enabled: true,
        autoResearchBacklogEnabled: true,
        maxConcurrentResearch: 2,
        maxConcurrentPlan: 2,
        maxConcurrentImplement: 3,
        maxConcurrentVerify: 4,
        activeCounts: { research: 1, plan: 0, implement: 2, verify: 0 },
      };
    if (url === '/api/workspaces/ws/model-pools' && opts?.method === 'GET')
      return workspacePoolsFixture;
    if (url === '/api/llm/model-pools' && opts?.method === 'GET')
      return globalPoolsFixture;
    if (url === '/api/llm/model-catalog' && opts?.method === 'GET')
      return catalogFixture;
    if (url.endsWith('/candidates') && opts?.method === 'GET')
      return candidatesFixture;
    if (opts?.method === 'POST' || opts?.method === 'PUT')
      return opts.data;
    return { items: [] };
  });
  render(
    <App>
      <DispatchSettings
        workspace="ws"
        readOnly={readOnly}
        revision={0}
        agents={[]}
        onClose={jest.fn()}
      />
    </App>,
  );
}
function posted(method: string) {
  return req.mock.calls.find(([, opts]) => opts.method === method)?.[1].data;
}
it('clones a system template as a new six-step policy with push disabled', async () => {
  mount();
  await screen.findByText('标准研发');
  expect(screen.queryByRole('button', { name: /删\s*除/ })).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: /克\s*隆/ }));
  await screen.findByText(/禁止将 flash/);
  fireEvent.click(screen.getByText('6 · 归档'));
  expect(
    screen.getByLabelText('归档时自动推送').getAttribute('aria-checked'),
  ).toBe('false');
  fireEvent.click(screen.getByRole('button', { name: /保\s*存/ }));
  await waitFor(() => expect(posted('POST')?.steps).toHaveLength(6));
  expect(posted('POST').steps[2]).toMatchObject({
    allowedPoolIds: ['pool_coding'],
    agentAcquisitionMode: 'inherit_pool',
    excludedModelPatterns: ['*flash*'],
  });
  expect(posted('POST').steps[5].autoPush).toBe(false);
  expect(posted('POST').templateId).toBeUndefined();
}, 15000);
it('previews static candidates and copies/overrides an inherited global pool', async () => {
  mount();
  fireEvent.click(await screen.findByText('工作区模型池'));
  await screen.findByText('工作区覆盖编码池');
  expect(screen.getByText('已覆盖全局')).toBeTruthy();
  expect(screen.getByText('继承全局')).toBeTruthy();
  expect(screen.getByText('工作区专属')).toBeTruthy();

  fireEvent.click(screen.getAllByRole('button', { name: /预览静态候选/ })[0]);
  await screen.findByText('deepseek / deepseek-reasoner');
  fireEvent.click(screen.getByRole('button', { name: /关\s*闭/ }));

  fireEvent.click(screen.getByRole('button', { name: /复制并覆盖全局池/ }));
  await screen.findByText('编辑全局模型池（保存为工作区覆盖）');
  const poolIdInput = screen.getByLabelText('模型池标识') as HTMLInputElement;
  expect(poolIdInput.disabled).toBe(true);
  expect(poolIdInput.value).toBe('pool_reasoning');
  fireEvent.click(screen.getByRole('button', { name: /保存模型池/ }));
  await waitFor(() =>
    expect(req).toHaveBeenCalledWith(
      '/api/workspaces/ws/model-pools',
      expect.objectContaining({
        method: 'POST',
        data: expect.objectContaining({
          poolId: 'pool_reasoning',
          scope: 'workspace',
          version: 0,
        }),
      }),
    ),
  );
}, 20000);
it('restores an overridden pool to global default with expectedVersion', async () => {
  mount();
  fireEvent.click(await screen.findByText('工作区模型池'));
  await screen.findByText('工作区覆盖编码池');
  fireEvent.click(screen.getByRole('button', { name: /恢复继承全局默认/ }));
  fireEvent.click(await screen.findByRole('button', { name: /恢复默认/ }));
  await waitFor(() =>
    expect(req).toHaveBeenCalledWith(
      '/api/workspaces/ws/model-pools/pool_coding?expectedVersion=3',
      expect.objectContaining({ method: 'DELETE' }),
    ),
  );
}, 15000);
it('adds and removes mandatory custom checks and saves the instructions', async () => {
  mount();
  fireEvent.click(await screen.findByText('自定义验收规则包'));
  fireEvent.click(await screen.findByText('新建规则包'));
  fireEvent.change(await screen.findByLabelText('规则包名称'), {
    target: { value: '文档检查' },
  });
  fireEvent.change(screen.getByLabelText('验证提示词'), {
    target: { value: '验证链接' },
  });
  fireEvent.click(screen.getByText('添加检查项'));
  fireEvent.click(screen.getByRole('button', { name: /移\s*除/ }));
  fireEvent.click(screen.getByText('添加检查项'));
  fireEvent.change(screen.getByLabelText('编号'), {
    target: { value: 'doc.link' },
  });
  fireEvent.change(screen.getByLabelText('检查内容'), {
    target: { value: '链接可用' },
  });
  fireEvent.click(screen.getByRole('button', { name: /保\s*存/ }));
  await waitFor(() =>
    expect(posted('POST')).toMatchObject({
      name: '文档检查',
      scope: 'workspace',
      promptInstructions: '验证链接',
      checklistItems: [{ code: 'doc.link', required: true, title: '链接可用' }],
    }),
  );
}, 10000);
it('submits a revision guarded limit, never submitting live counters', async () => {
  mount();
  fireEvent.click(await screen.findByText('自动调度节流设置'));
  expect(await screen.findByText('执行中 2')).toBeTruthy();
  fireEvent.change(screen.getByLabelText('规划并发上限'), {
    target: { value: '0' },
  });
  expect(screen.getByRole('slider', { name: '规划并发上限滑块' }).getAttribute('aria-valuenow')).toBe('0');
  fireEvent.click(screen.getByLabelText('自动调研积压任务'));
  fireEvent.click(screen.getByText('保存调度设置'));
  await waitFor(() =>
    expect(posted('PUT')).toMatchObject({
      expectedRevision: 8,
      maxConcurrentPlan: 0,
      maxConcurrentPerCliAgent: 1,
      autoResearchBacklogEnabled: false,
    }),
  );
  expect(posted('PUT')).not.toHaveProperty('activeCounts');
});
it('protects read-only settings', async () => {
  mount(true);
  await screen.findByText('标准研发');
  expect(screen.getByText('新建模板').closest('button')?.disabled).toBe(true);
  fireEvent.click(screen.getByText('自动调度节流设置'));
  expect(
    (await screen.findByText('保存调度设置')).closest('button')?.disabled,
  ).toBe(true);
});

it('disables inherited global pool edit in a read-only workspace', async () => {
  mount(true);
  fireEvent.click(await screen.findByText('工作区模型池'));
  await screen.findByText('工作区覆盖编码池');
  const inheritedEdit = screen.getByRole('button', {
    name: /复制并覆盖全局池/,
  }) as HTMLButtonElement;
  const workspaceEdits = screen.getAllByRole(
    'button',
    { name: /编辑工作区池/ },
  ) as HTMLButtonElement[];
  expect(inheritedEdit.disabled).toBe(true);
  expect(workspaceEdits.length).toBeGreaterThan(0);
  expect(workspaceEdits.every((button) => button.disabled)).toBe(true);
  expect(
    screen.getByText('新建工作区专属池').closest('button')?.disabled,
  ).toBe(true);
}, 15000);

it('prefills inherited global pool members and saves the override with edits', async () => {
  mount();
  fireEvent.click(await screen.findByText('工作区模型池'));
  await screen.findByText('工作区覆盖编码池');
  fireEvent.click(
    screen.getByRole('button', { name: /复制并覆盖全局池/ }),
  );
  await screen.findByText('编辑全局模型池（保存为工作区覆盖）');
  await waitFor(() => {
    expect(
      (document.getElementById('members_0_memberId') as HTMLInputElement)
        .value,
    ).toBe('inherited-m');
    expect(
      (document.getElementById('members_0_priority') as HTMLInputElement)
        .value,
    ).toBe('1');
  });
  fireEvent.change(document.getElementById('members_0_priority')!, {
    target: { value: '3' },
  });
  fireEvent.click(screen.getByRole('button', { name: /保存模型池/ }));
  await waitFor(() =>
    expect(posted('POST')).toMatchObject({
      poolId: 'pool_reasoning',
      scope: 'workspace',
      version: 0,
      members: [expect.objectContaining({ memberId: 'inherited-m', priority: 3 })],
    }),
  );
}, 20000);
