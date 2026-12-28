import * as React from 'react';
import { App } from 'antd';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { request } from '@umijs/max';
import { CliProvidersTab } from './CliProvidersTab';
import { GlobalModelPoolsTab } from './GlobalModelPoolsTab';
import { ModelPoolEditorDrawer } from '@/components/model-pools/ModelPoolEditorDrawer';
type CliProvider = import('@/services/modelPoolApi').CliProvider;
type ModelPool = import('@/services/modelPoolApi').ModelPool;
type SystemCliTool = import('@/services/modelPoolApi').SystemCliTool;
type UnifiedModel = import('@/services/modelPoolApi').UnifiedModel;

jest.mock('@umijs/max', () => ({ request: jest.fn() }));
const req = request as jest.Mock;

const sampleCatalog: UnifiedModel[] = [
  {
    sourceKind: 'cli',
    providerId: 'cli-codex-default',
    modelId: 'gpt-6.3-astra',
    providerName: 'Codex 本机 CLI',
    name: 'GPT-6.3 Astra',
    isAvailable: true,
    capabilityTags: ['code', 'reasoning'],
    providerMaxConcurrent: 3,
    maxConcurrent: 2,
    priceWindows: [],
  },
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

const sampleCliProvider: CliProvider = {
  providerId: 'cli-codex-default',
  name: 'Codex 本机 CLI',
  driver: 'codex',
  executable: 'C:\\tools\\codex.cmd',
  desktopAccount: false,
  isEnabled: true,
  maxConcurrent: 2,
  models: [
    {
      modelId: 'gpt-6.3-astra',
      name: 'GPT-6.3 Astra',
      enabled: true,
      source: 'discovered',
      capabilityTags: ['code'],
      maxConcurrent: 2,
      priceWindows: [],
    },
  ],
  lastDiscoveredAtUtc: '2026-12-26T08:00:00Z',
};

const sampleGlobalPools: ModelPool[] = [
  {
    poolId: 'pool_coding',
    scope: 'global',
    name: '主力编码池',
    description: '默认编码池',
    isSystem: true,
    isEnabled: true,
    allowCodeWrite: true,
    routingStrategy: 'priority_overflow',
    agentAcquisitionMode: 'reuse_then_spawn',
    maxConcurrent: 4,
    excludedModelPatterns: ['*flash*'],
    members: [
      {
        memberId: 'm1',
        sourceKind: 'cli',
        providerId: 'cli-codex-default',
        modelId: 'gpt-6.3-astra',
        priority: 1,
        weight: 100,
        maxConcurrent: 2,
        enabled: true,
        parameters: { reasoningEffort: 'high' },
      },
    ],
    version: 0,
  },
  {
    poolId: 'custom-fast',
    scope: 'global',
    name: '自定义调研池',
    isSystem: false,
    isEnabled: true,
    allowCodeWrite: false,
    routingStrategy: 'cost_first',
    agentAcquisitionMode: 'reuse_resident_only',
    maxConcurrent: 3,
    excludedModelPatterns: [],
    members: [],
    version: 0,
  },
];

beforeEach(() => {
  req.mockReset();
});

describe('CliProvidersTab', () => {
  it('scans local CLI tools, refreshes models, and manually adds a model with default parameters', async () => {
    const tools: SystemCliTool[] = [
      {
        driver: 'codex',
        name: 'Codex CLI',
        supported: true,
        executable: 'C:\\tools\\codex.cmd',
      },
      {
        driver: 'claude',
        name: 'Claude Code CLI',
        supported: false,
        executable: null,
      },
    ];
    let currentProvider = sampleCliProvider;

    req.mockImplementation(async (url: string, opts?: { method?: string; data?: CliProvider }) => {
      if (url === '/api/llm/cli-providers' && opts?.method === 'GET') {
        return [currentProvider];
      }
      if (url === '/api/llm/cli-providers/scan' && opts?.method === 'POST') {
        return tools;
      }
      if (url === '/api/llm/cli-providers/cli-codex-default/refresh' && opts?.method === 'POST') {
        return currentProvider;
      }
      if (url === '/api/llm/cli-providers/cli-codex-default' && opts?.method === 'PUT') {
        currentProvider = opts.data!;
        return currentProvider;
      }
      return [];
    });

    render(
      <App>
        <CliProvidersTab />
      </App>,
    );

    await screen.findByText('Codex 本机 CLI');

    fireEvent.click(screen.getByRole('button', { name: /扫描本机 CLI/ }));
    await screen.findByText('本机 CLI 扫描结果（仅扫描不自动授权）');
    expect(screen.getByText('仅展示，暂不支持自动接入')).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: /刷新探测/ }));
    await waitFor(() =>
      expect(req).toHaveBeenCalledWith(
        '/api/llm/cli-providers/cli-codex-default/refresh',
        expect.objectContaining({ method: 'POST' }),
      ),
    );

    fireEvent.click(screen.getByRole('button', { name: /模型 \(1\)/ }));
    await screen.findByText('Codex 本机 CLI — 模型清单管理');

    fireEvent.click(screen.getByRole('button', { name: /手工补录模型/ }));
    fireEvent.change(await screen.findByLabelText('模型标识'), {
      target: { value: 'custom-cli-v1' },
    });
    fireEvent.change(screen.getByLabelText('显示名称'), {
      target: { value: '自定义模型' },
    });
    fireEvent.change(screen.getByLabelText('默认温度（0 至 2）'), {
      target: { value: '0.4' },
    });
    fireEvent.click(screen.getByRole('button', { name: /保存模型/ }));

    await waitFor(() => {
      const putCall = req.mock.calls.find(
        ([url, opts]) =>
          url === '/api/llm/cli-providers/cli-codex-default' &&
          opts.method === 'PUT',
      );
      expect(putCall).toBeTruthy();
      expect(putCall[1].data.models).toEqual(
        expect.arrayContaining([
          expect.objectContaining({
            modelId: 'custom-cli-v1',
            name: '自定义模型',
            source: 'manual',
            defaultParameters: { temperature: 0.4 },
          }),
        ]),
      );
    });
  }, 15000);
});

describe('GlobalModelPoolsTab', () => {
  it('protects system pools from deletion and creates a global pool with cross API/CLI members', async () => {
    req.mockImplementation(async (url: string, opts?: { method?: string; data?: ModelPool }) => {
      if (url === '/api/llm/model-pools' && opts?.method === 'GET') {
        return sampleGlobalPools;
      }
      if (url === '/api/llm/model-catalog' && opts?.method === 'GET') {
        return sampleCatalog;
      }
      if (url === '/api/llm/model-pools' && opts?.method === 'POST') {
        return opts.data;
      }
      return [];
    });

    render(
      <App>
        <GlobalModelPoolsTab />
      </App>,
    );

    await screen.findByText('主力编码池');
    expect(screen.getByText('系统默认池')).toBeTruthy();
    expect(screen.getByText('推理强度 high')).toBeTruthy();

    const deleteButtons = screen.getAllByRole('button', { name: /删\s*除/ });
    expect((deleteButtons[0] as HTMLButtonElement).disabled).toBe(true);
    expect((deleteButtons[1] as HTMLButtonElement).disabled).toBe(false);

    fireEvent.click(screen.getByRole('button', { name: /新建全局模型池/ }));
    fireEvent.change(await screen.findByLabelText('模型池标识'), {
      target: { value: 'hybrid-pool' },
    });
    fireEvent.change(screen.getByLabelText('展示名称'), {
      target: { value: '混合调度池' },
    });
    fireEvent.click(screen.getByLabelText('允许代码写入'));
    fireEvent.click(screen.getByRole('button', { name: /添加模型成员/ }));
    fireEvent.click(screen.getByRole('button', { name: /保存模型池/ }));

    await waitFor(() => {
      const postCall = req.mock.calls.find(
        ([url, opts]) =>
          url === '/api/llm/model-pools' && opts.method === 'POST',
      );
      expect(postCall).toBeTruthy();
      expect(postCall[1].data).toMatchObject({
        poolId: 'hybrid-pool',
        scope: 'global',
        name: '混合调度池',
        allowCodeWrite: true,
        routingStrategy: 'priority_overflow',
        agentAcquisitionMode: 'reuse_then_spawn',
        members: [
          expect.objectContaining({
            memberId: 'm1',
            sourceKind: 'cli',
            providerId: 'cli-codex-default',
            modelId: 'gpt-6.3-astra',
            priority: 1,
          }),
        ],
      });
    });
  }, 15000);

  it('edits an existing system pool, changes member priority and removes the member', async () => {
    const putPayloads: ModelPool[] = [];
    req.mockImplementation(async (url: string, opts?: { method?: string; data?: ModelPool }) => {
      if (url === '/api/llm/model-pools' && opts?.method === 'GET') {
        return sampleGlobalPools;
      }
      if (url === '/api/llm/model-catalog' && opts?.method === 'GET') {
        return sampleCatalog;
      }
      if (url === '/api/llm/model-pools/pool_coding' && opts?.method === 'PUT') {
        putPayloads.push(opts.data!);
        return opts.data;
      }
      return [];
    });

    render(
      <App>
        <GlobalModelPoolsTab />
      </App>,
    );

    await screen.findByText('主力编码池');
    fireEvent.click(screen.getAllByRole('button', { name: /编\s*辑/ })[0]);
    await screen.findByText('编辑全局模型池');
    await waitFor(() => {
      expect(
        (document.getElementById('members_0_memberId') as HTMLInputElement).value,
      ).toBe('m1');
    });

    fireEvent.change(document.getElementById('members_0_priority')!, {
      target: { value: '2' },
    });
    fireEvent.click(screen.getByRole('button', { name: /保存模型池/ }));
    await waitFor(() => expect(putPayloads).toHaveLength(1));
    expect(putPayloads[0].poolId).toBe('pool_coding');
    expect(putPayloads[0].members[0]).toMatchObject({
      memberId: 'm1',
      priority: 2,
    });

    fireEvent.click(screen.getAllByRole('button', { name: /编\s*辑/ })[0]);
    await screen.findByText('编辑全局模型池');
    await screen.findByText('成员 1');
    fireEvent.click(screen.getByRole('button', { name: /移\s*除/ }));
    fireEvent.click(screen.getByRole('button', { name: /保存模型池/ }));
    await waitFor(() => expect(putPayloads).toHaveLength(2));
    expect(putPayloads[1].members).toEqual([]);
  }, 20000);
});

describe('ModelPoolEditorDrawer availability handling', () => {
  const catalogWithUnavailableCli: UnifiedModel[] = [
    {
      sourceKind: 'cli',
      providerId: 'cli-codex-default',
      modelId: 'gpt-6.2-astra',
      providerName: 'Codex 本机 CLI',
      name: 'GPT-6.2 Astra',
      isAvailable: false,
      capabilityTags: ['code'],
      providerMaxConcurrent: 3,
      maxConcurrent: 2,
      priceWindows: [],
    },
    ...sampleCatalog,
  ];

  it('disables unavailable CLI models, sorts available models first, and blocks selecting disabled options', async () => {
    const onSave = jest.fn();

    render(
      <App>
        <ModelPoolEditorDrawer
          open
          mode="create-global"
          catalog={catalogWithUnavailableCli}
          onCancel={jest.fn()}
          onSave={onSave}
        />
      </App>,
    );

    fireEvent.change(await screen.findByLabelText('模型池标识'), {
      target: { value: 'codex-only-enabled' },
    });
    fireEvent.change(screen.getByLabelText('展示名称'), {
      target: { value: 'Codex 可用测试池' },
    });

    fireEvent.click(screen.getByRole('button', { name: /添加模型成员/ }));

    // Prefills the first available model rather than the disabled CLI item placed first in catalog
    expect(
      await screen.findByText(
        '[本机 CLI] Codex 本机 CLI · GPT-6.3 Astra (gpt-6.3-astra)',
      ),
    ).toBeTruthy();

    const modelSelectInput = document.getElementById('members_0_modelKey')!;
    fireEvent.mouseDown(modelSelectInput);

    await waitFor(() => {
      const options = Array.from(
        document.querySelectorAll<HTMLElement>('.ant-select-item-option'),
      );
      expect(options).toHaveLength(3);
      // Available models come first, unavailable CLI model is last and disabled
      expect(options[0].textContent).toContain('GPT-6.3 Astra');
      expect(options[0].className).not.toContain(
        'ant-select-item-option-disabled',
      );
      expect(options[1].textContent).toContain('DeepSeek Reasoner');
      expect(options[1].className).not.toContain(
        'ant-select-item-option-disabled',
      );
      expect(options[2].textContent).toContain('GPT-6.2 Astra');
      expect(options[2].textContent).toContain('不可用');
      expect(options[2].textContent).toContain(
        '该模型在 CLI 提供方中未启用，请先到 CLI 提供方启用',
      );
      expect(options[2].className).toContain('ant-select-item-option-disabled');
    });

    // Clicking disabled option must not select it
    const disabledOption = Array.from(
      document.querySelectorAll<HTMLElement>('.ant-select-item-option'),
    ).find((el) => el.textContent?.includes('GPT-6.2 Astra'))!;
    fireEvent.click(disabledOption);

    const selectedItemAfterDisabledClick = modelSelectInput
      .closest('.ant-select')
      ?.querySelector<HTMLElement>('.ant-select-selection-item');
    expect(selectedItemAfterDisabledClick?.textContent).toContain(
      'GPT-6.3 Astra',
    );
    expect(selectedItemAfterDisabledClick?.textContent).not.toContain(
      'GPT-6.2 Astra',
    );

    // Clicking an available option selects it and submits cleanly
    const availableApiOption = Array.from(
      document.querySelectorAll<HTMLElement>('.ant-select-item-option'),
    ).find((el) => el.textContent?.includes('DeepSeek Reasoner'))!;
    fireEvent.click(availableApiOption);

    fireEvent.click(screen.getByRole('button', { name: /保存模型池/ }));

    await waitFor(() => expect(onSave).toHaveBeenCalledTimes(1));
    expect(onSave.mock.calls[0][0].members).toEqual([
      expect.objectContaining({
        memberId: 'm1',
        sourceKind: 'api',
        providerId: 'deepseek',
        modelId: 'deepseek-reasoner',
      }),
    ]);
  }, 15000);

  it('echoes saved unavailable CLI members without mislabeling them as missing from catalog', async () => {
    const onSave = jest.fn();
    const existingPool: ModelPool = {
      ...sampleGlobalPools[0],
      members: [
        {
          memberId: 'm1',
          sourceKind: 'cli',
          providerId: 'cli-codex-default',
          modelId: 'gpt-6.2-astra',
          priority: 1,
          weight: 100,
          maxConcurrent: 2,
          enabled: true,
        },
        {
          memberId: 'm2',
          sourceKind: 'cli',
          providerId: 'cli-codex-default',
          modelId: 'retired-model',
          priority: 2,
          weight: 100,
          maxConcurrent: 1,
          enabled: true,
        },
      ],
    };

    render(
      <App>
        <ModelPoolEditorDrawer
          open
          mode="edit-global"
          initialPool={existingPool}
          catalog={catalogWithUnavailableCli}
          onCancel={jest.fn()}
          onSave={onSave}
        />
      </App>,
    );

    const unavailableLabel = await screen.findByText(
      '[不可用] [本机 CLI] Codex 本机 CLI · GPT-6.2 Astra (gpt-6.2-astra)',
    );
    expect(unavailableLabel).toBeTruthy();
    expect(unavailableLabel.textContent).not.toContain('目录未收录');
    expect(
      screen.getByText('该模型在 CLI 提供方中未启用，请先到 CLI 提供方启用'),
    ).toBeTruthy();

    expect(
      screen.getByText(
        '[目录未收录] [本机 CLI] cli-codex-default / retired-model',
      ),
    ).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: /保存模型池/ }));
    await waitFor(() => expect(onSave).toHaveBeenCalledTimes(1));
    expect(onSave.mock.calls[0][0].members).toEqual([
      expect.objectContaining({
        memberId: 'm1',
        sourceKind: 'cli',
        providerId: 'cli-codex-default',
        modelId: 'gpt-6.2-astra',
      }),
      expect.objectContaining({
        memberId: 'm2',
        sourceKind: 'cli',
        providerId: 'cli-codex-default',
        modelId: 'retired-model',
      }),
    ]);
  }, 15000);

  it('does not prefill a disabled model when all catalog models are unavailable', async () => {
    const onSave = jest.fn();

    render(
      <App>
        <ModelPoolEditorDrawer
          open
          mode="create-global"
          catalog={[catalogWithUnavailableCli[0]]}
          onCancel={jest.fn()}
          onSave={onSave}
        />
      </App>,
    );

    fireEvent.change(await screen.findByLabelText('模型池标识'), {
      target: { value: 'no-available-pool' },
    });
    fireEvent.change(screen.getByLabelText('展示名称'), {
      target: { value: '无可用模型池' },
    });

    fireEvent.click(screen.getByRole('button', { name: /添加模型成员/ }));
    fireEvent.click(screen.getByRole('button', { name: /保存模型池/ }));

    expect(await screen.findByText('请选择模型')).toBeTruthy();
    expect(onSave).not.toHaveBeenCalled();
  }, 15000);
});
