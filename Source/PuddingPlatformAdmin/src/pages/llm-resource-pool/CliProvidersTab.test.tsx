import * as React from 'react';
import { App } from 'antd';
import {
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from '@testing-library/react';
import { request } from '@umijs/max';
import { CliProvidersTab } from './CliProvidersTab';

type CliProvider = import('@/services/modelPoolApi').CliProvider;

jest.mock('@umijs/max', () => ({ request: jest.fn() }));
const req = request as jest.Mock;

function buildProvider(): CliProvider {
  return {
    providerId: 'cli-antigravity-local',
    name: '反重力（本机）',
    driver: 'antigravity',
    executable: 'C:\\tools\\agy.exe',
    node: null,
    desktopAccount: true,
    isEnabled: true,
    maxConcurrent: 4,
    lastDiscoveredAtUtc: '2026-12-27T00:10:00Z',
    models: [
      {
        modelId: 'claude-sonnet-5-5',
        name: 'Claude Sonnet 5.5',
        enabled: false,
        source: 'discovered',
        capabilityTags: ['code', 'reasoning'],
        maxConcurrent: 2,
        defaultParameters: { reasoningEffort: 'high' },
        priceWindows: [],
      },
      {
        modelId: 'gemini-4-neon',
        name: 'Gemini 4 Neon',
        enabled: false,
        source: 'discovered',
        capabilityTags: ['text', 'vision'],
        maxConcurrent: 3,
        defaultParameters: { temperature: 0.3 },
        priceWindows: [],
      },
      {
        modelId: 'gemini-4-carbon',
        name: 'Gemini 4 Carbon',
        enabled: true,
        source: 'manual',
        capabilityTags: ['text'],
        maxConcurrent: 1,
        priceWindows: [],
      },
    ],
  };
}

function getDrawerTable() {
  const drawer = screen.getByRole('dialog');
  return within(drawer).getByRole('table');
}

function getHeaderSelectAllCheckbox() {
  const table = getDrawerTable();
  const header = table.querySelector('thead');
  if (!header) throw new Error('Expected table header');
  const checkbox = header.querySelector('input[type="checkbox"]');
  if (!checkbox) throw new Error('Expected select-all checkbox in header');
  return checkbox as HTMLInputElement;
}

beforeEach(() => {
  req.mockReset();
});

describe('CliProvidersTab model list batch operations', () => {
  it('supports multi-select batch enable in one PUT, select-all batch disable, and preserves state on reopen', async () => {
    let currentProvider = buildProvider();
    const putCalls: CliProvider[] = [];

    req.mockImplementation(
      async (url: string, opts?: { method?: string; data?: CliProvider }) => {
        if (url === '/api/llm/cli-providers' && opts?.method === 'GET') {
          return [currentProvider];
        }
        if (
          url === '/api/llm/cli-providers/cli-antigravity-local' &&
          opts?.method === 'PUT' &&
          opts.data
        ) {
          currentProvider = opts.data;
          putCalls.push(opts.data);
          return currentProvider;
        }
        return [];
      },
    );

    render(
      <App>
        <CliProvidersTab />
      </App>,
    );

    await screen.findByText('反重力（本机）');
    fireEvent.click(screen.getByRole('button', { name: /模型 \(3\)/ }));
    await screen.findByText('反重力（本机） — 模型清单管理');

    const batchEnableBtn = screen.getByRole('button', { name: /批量启用/ });
    const batchDisableBtn = screen.getByRole('button', { name: /批量禁用/ });

    expect(screen.getByText('已选 0 项 / 共 3 项')).toBeTruthy();
    expect((batchEnableBtn as HTMLButtonElement).disabled).toBe(true);
    expect((batchDisableBtn as HTMLButtonElement).disabled).toBe(true);

    // Select two disabled models
    fireEvent.click(screen.getByLabelText('选择模型 claude-sonnet-5-5'));
    fireEvent.click(screen.getByLabelText('选择模型 gemini-4-neon'));

    expect(screen.getByText('已选 2 项 / 共 3 项')).toBeTruthy();
    expect((batchEnableBtn as HTMLButtonElement).disabled).toBe(false);
    expect((batchDisableBtn as HTMLButtonElement).disabled).toBe(false);

    // Batch enable should send exactly ONE PUT with all other fields preserved
    fireEvent.click(batchEnableBtn);

    await waitFor(() => expect(putCalls).toHaveLength(1));
    expect(putCalls[0]).toMatchObject({
      providerId: 'cli-antigravity-local',
      name: '反重力（本机）',
      driver: 'antigravity',
      executable: 'C:\\tools\\agy.exe',
      desktopAccount: true,
      maxConcurrent: 4,
    });
    expect(putCalls[0].models).toEqual([
      expect.objectContaining({
        modelId: 'claude-sonnet-5-5',
        enabled: true,
        source: 'discovered',
        capabilityTags: ['code', 'reasoning'],
        maxConcurrent: 2,
        defaultParameters: { reasoningEffort: 'high' },
      }),
      expect.objectContaining({
        modelId: 'gemini-4-neon',
        enabled: true,
        source: 'discovered',
        capabilityTags: ['text', 'vision'],
        maxConcurrent: 3,
        defaultParameters: { temperature: 0.3 },
      }),
      expect.objectContaining({
        modelId: 'gemini-4-carbon',
        enabled: true,
        source: 'manual',
        maxConcurrent: 1,
      }),
    ]);

    await screen.findByText('已启用 2 个模型');
    await waitFor(() =>
      expect(screen.getByText('已选 0 项 / 共 3 项')).toBeTruthy(),
    );
    expect((batchEnableBtn as HTMLButtonElement).disabled).toBe(true);

    // Close and reopen drawer: persisted enabled state remains intact
    const closeBtn = within(screen.getByRole('dialog')).getByRole('button', {
      name: /Close/i,
    });
    fireEvent.click(closeBtn);
    fireEvent.click(screen.getByRole('button', { name: /模型 \(3\)/ }));
    await screen.findByText('反重力（本机） — 模型清单管理');

    expect(
      screen
        .getByRole('switch', { name: '启停模型 claude-sonnet-5-5' })
        .getAttribute('aria-checked'),
    ).toBe('true');
    expect(
      screen
        .getByRole('switch', { name: '启停模型 gemini-4-neon' })
        .getAttribute('aria-checked'),
    ).toBe('true');

    // Select all via header checkbox -> batch disable sends exactly ONE PUT
    fireEvent.click(getHeaderSelectAllCheckbox());
    expect(screen.getByText('已选 3 项 / 共 3 项')).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: /批量禁用/ }));
    await waitFor(() => expect(putCalls).toHaveLength(2));
    expect(putCalls[1].models.map((m) => [m.modelId, m.enabled])).toEqual([
      ['claude-sonnet-5-5', false],
      ['gemini-4-neon', false],
      ['gemini-4-carbon', false],
    ]);
    await screen.findByText('已禁用 3 个模型');
  }, 20000);

  it('shows loading during batch update and preserves selection when PUT fails', async () => {
    const currentProvider = buildProvider();
    const deferred: { reject?: (reason?: unknown) => void } = {};

    req.mockImplementation(
      async (url: string, opts?: { method?: string; data?: CliProvider }) => {
        if (url === '/api/llm/cli-providers' && opts?.method === 'GET') {
          return [currentProvider];
        }
        if (
          url === '/api/llm/cli-providers/cli-antigravity-local' &&
          opts?.method === 'PUT'
        ) {
          return new Promise<CliProvider>((_, reject) => {
            deferred.reject = reject;
          });
        }
        return [];
      },
    );

    render(
      <App>
        <CliProvidersTab />
      </App>,
    );

    await screen.findByText('反重力（本机）');
    fireEvent.click(screen.getByRole('button', { name: /模型 \(3\)/ }));
    await screen.findByText('反重力（本机） — 模型清单管理');

    fireEvent.click(screen.getByLabelText('选择模型 claude-sonnet-5-5'));
    fireEvent.click(screen.getByLabelText('选择模型 gemini-4-neon'));
    expect(screen.getByText('已选 2 项 / 共 3 项')).toBeTruthy();

    const batchEnableBtn = screen.getByRole('button', { name: /批量启用/ });
    const batchDisableBtn = screen.getByRole('button', { name: /批量禁用/ });
    fireEvent.click(batchEnableBtn);

    await waitFor(() => {
      expect(batchEnableBtn.className).toContain('ant-btn-loading');
      expect((batchDisableBtn as HTMLButtonElement).disabled).toBe(true);
    });

    deferred.reject?.({
      response: { status: 500, data: { error: '保存模型配置失败' } },
    });

    await waitFor(() =>
      expect(screen.getAllByText('保存模型配置失败').length).toBeGreaterThan(0),
    );
    await waitFor(() => {
      expect(batchEnableBtn.className).not.toContain('ant-btn-loading');
      expect((batchEnableBtn as HTMLButtonElement).disabled).toBe(false);
    });

    // Selection is preserved on failure
    expect(screen.getByText('已选 2 项 / 共 3 项')).toBeTruthy();
    expect(
      (
        screen.getByLabelText(
          '选择模型 claude-sonnet-5-5',
        ) as HTMLInputElement
      ).checked,
    ).toBe(true);
    expect(
      (screen.getByLabelText('选择模型 gemini-4-neon') as HTMLInputElement)
        .checked,
    ).toBe(true);
  }, 15000);

  it('supports status filter and preserves single-row toggle, edit, and delete', async () => {
    let currentProvider = buildProvider();
    const putCalls: CliProvider[] = [];

    req.mockImplementation(
      async (url: string, opts?: { method?: string; data?: CliProvider }) => {
        if (url === '/api/llm/cli-providers' && opts?.method === 'GET') {
          return [currentProvider];
        }
        if (
          url === '/api/llm/cli-providers/cli-antigravity-local' &&
          opts?.method === 'PUT' &&
          opts.data
        ) {
          currentProvider = opts.data;
          putCalls.push(opts.data);
          return currentProvider;
        }
        return [];
      },
    );

    render(
      <App>
        <CliProvidersTab />
      </App>,
    );

    await screen.findByText('反重力（本机）');
    fireEvent.click(screen.getByRole('button', { name: /模型 \(3\)/ }));
    await screen.findByText('反重力（本机） — 模型清单管理');

    // Filter to disabled only -> select all -> selects only the 2 disabled models
    fireEvent.click(screen.getByText('仅看未启用 (2)'));
    expect(screen.queryByText('gemini-4-carbon')).toBeNull();
    fireEvent.click(getHeaderSelectAllCheckbox());
    expect(screen.getByText('已选 2 项 / 当前 2 项（共 3 项）')).toBeTruthy();

    // Switch back to all
    fireEvent.click(screen.getByText('全部 (3)'));
    expect(screen.getByText('gemini-4-carbon')).toBeTruthy();

    // Single-row switch toggle
    fireEvent.click(
      screen.getByRole('switch', { name: '启停模型 gemini-4-carbon' }),
    );
    await waitFor(() => expect(putCalls).toHaveLength(1));
    expect(
      putCalls[0].models.find((m) => m.modelId === 'gemini-4-carbon')?.enabled,
    ).toBe(false);

    // Single-row edit
    fireEvent.click(
      screen.getByRole('button', { name: '编辑模型 claude-sonnet-5-5' }),
    );
    await screen.findByText('编辑 CLI 模型配置');
    fireEvent.change(screen.getByLabelText('显示名称'), {
      target: { value: 'Claude Sonnet 5.5 Pro' },
    });
    fireEvent.click(screen.getByRole('button', { name: /保存模型/ }));
    await waitFor(() => expect(putCalls).toHaveLength(2));
    expect(
      putCalls[1].models.find((m) => m.modelId === 'claude-sonnet-5-5')?.name,
    ).toBe('Claude Sonnet 5.5 Pro');

    // Single-row delete
    fireEvent.click(
      screen.getByRole('button', { name: '移除模型 gemini-4-carbon' }),
    );
    fireEvent.click(await screen.findByRole('button', { name: /^移\s*除$/ }));
    await waitFor(() => expect(putCalls).toHaveLength(3));
    expect(putCalls[2].models.map((m) => m.modelId)).toEqual([
      'claude-sonnet-5-5',
      'gemini-4-neon',
    ]);
  }, 20000);
});
