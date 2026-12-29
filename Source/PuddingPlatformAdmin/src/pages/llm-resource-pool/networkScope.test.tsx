import { App, message } from 'antd';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import * as React from 'react';
import LlmResourcePoolPage from './index';
import {
  analyzeProviderBaseUrl,
  getNetworkScopeMeta,
  normalizeNetworkScope,
  validateProviderBaseUrl,
} from './networkScope';

type LlmProviderDto = import('@/services/platform/api').LlmProviderDto;
type UpsertLlmProviderRequest =
  import('@/services/platform/api').UpsertLlmProviderRequest;

const mockListLlmProviders = jest.fn();
const mockCreateLlmProvider = jest.fn();
const mockUpdateLlmProvider = jest.fn();

jest.mock('@/services/platform/api', () => ({
  listLlmProviders: () => mockListLlmProviders(),
  getLlmProvider: jest.fn(),
  createLlmProvider: (data: UpsertLlmProviderRequest) => mockCreateLlmProvider(data),
  updateLlmProvider: (providerId: string, data: UpsertLlmProviderRequest) =>
    mockUpdateLlmProvider(providerId, data),
  deleteLlmProvider: jest.fn(),
  updateLlmProviderQuota: jest.fn(),
  resetDailyQuota: jest.fn(),
  createLlmModel: jest.fn(),
  updateLlmModel: jest.fn(),
  deleteLlmModel: jest.fn(),
}));

jest.mock('./CliProvidersTab', () => ({
  CliProvidersTab: () => <div data-testid="cli-providers-stub" />,
}));

jest.mock('./GlobalModelPoolsTab', () => ({
  GlobalModelPoolsTab: () => <div data-testid="global-model-pools-stub" />,
}));

const sampleProviders: LlmProviderDto[] = [
  {
    id: 1,
    providerId: 'deepseek',
    name: 'DeepSeek',
    baseUrl: 'https://api.deepseek.com',
    hasApiKey: true,
    isEnabled: true,
    createdAt: '2026-12-29T00:00:00Z',
    updatedAt: '2026-12-29T00:00:00Z',
  },
  {
    id: 2,
    providerId: 'lan-vllm',
    name: '内网 vLLM',
    baseUrl: 'http://192.168.1.20:8000/v1',
    hasApiKey: false,
    isEnabled: true,
    networkScope: 'private',
    createdAt: '2026-12-29T00:00:00Z',
    updatedAt: '2026-12-29T00:00:00Z',
  },
  {
    id: 3,
    providerId: 'ollama-local',
    name: '本机 Ollama',
    baseUrl: 'http://127.0.0.1:11434/v1',
    hasApiKey: false,
    isEnabled: true,
    networkScope: 'local',
    createdAt: '2026-12-29T00:00:00Z',
    updatedAt: '2026-12-29T00:00:00Z',
  },
];

describe('networkScope helpers', () => {
  it('defaults missing or unknown values to public', () => {
    expect(normalizeNetworkScope(undefined)).toBe('public');
    expect(normalizeNetworkScope(null)).toBe('public');
    expect(normalizeNetworkScope('unknown')).toBe('public');
    expect(normalizeNetworkScope('PRIVATE')).toBe('private');
    expect(normalizeNetworkScope('local')).toBe('local');
  });

  it('returns clear Chinese copy for all three scopes', () => {
    expect(getNetworkScopeMeta('public').hint).toContain('https://');
    expect(getNetworkScopeMeta('private').hint).toContain('不经过系统代理');
    expect(getNetworkScopeMeta('local').hint).toContain('不走系统代理');
    expect(getNetworkScopeMeta('local').hint).toContain('管理端口');
  });

  it('guides loopback and LAN URLs to matching scopes while enforcing hard guardrails', async () => {
    const loopbackOnPublic = analyzeProviderBaseUrl('http://127.0.0.1:11434/v1', 'public');
    expect(loopbackOnPublic.validationError).toContain('本机模型');
    expect(loopbackOnPublic.suggestedScope).toBe('local');

    const lanOnPublic = analyzeProviderBaseUrl('http://192.168.1.20:8000/v1', 'public');
    expect(lanOnPublic.validationError).toContain('局域网自建服务');
    expect(lanOnPublic.suggestedScope).toBe('private');

    const publicHttp = analyzeProviderBaseUrl('http://api.moonshot.cn/v1', 'public');
    expect(publicHttp.validationError).toContain('https://');
    expect(publicHttp.suggestedHttpsUrl).toBe('https://api.moonshot.cn/v1');

    await expect(validateProviderBaseUrl('https://api.moonshot.cn/v1', 'public')).resolves.toBeUndefined();
    await expect(validateProviderBaseUrl('http://192.168.1.20:8000/v1', 'private')).resolves.toBeUndefined();
    await expect(validateProviderBaseUrl('http://127.0.0.1:11434/v1', 'local')).resolves.toBeUndefined();

    await expect(validateProviderBaseUrl('http://127.0.0.1:8200/v1', 'local')).rejects.toThrow('管理端口');
    await expect(validateProviderBaseUrl('http://169.254.169.254/latest', 'local')).rejects.toThrow('元数据');
    await expect(validateProviderBaseUrl('http://100.100.100.200/latest', 'private')).rejects.toThrow('元数据');
    await expect(validateProviderBaseUrl('https://198.18.1.44/v1', 'public')).rejects.toThrow('虚拟地址');
    await expect(validateProviderBaseUrl('https://user:pass@api.moonshot.cn/v1', 'public')).rejects.toThrow('账号或密码');
  });
});

describe('LlmResourcePoolPage networkScope UI', () => {
  beforeEach(() => {
    jest.clearAllMocks();
    jest.spyOn(message, 'success').mockImplementation(() => ({}) as never);
    mockListLlmProviders.mockResolvedValue(sampleProviders);
    mockCreateLlmProvider.mockImplementation(async (data) => ({
      id: 99,
      providerId: data.providerId,
      name: data.name,
      baseUrl: data.baseUrl,
      hasApiKey: Boolean(data.apiKey),
      isEnabled: data.isEnabled,
      networkScope: data.networkScope ?? 'public',
      createdAt: '2026-12-29T00:00:00Z',
      updatedAt: '2026-12-29T00:00:00Z',
    }));
    mockUpdateLlmProvider.mockImplementation(async (providerId, data) => ({
      id: 2,
      providerId,
      name: data.name,
      baseUrl: data.baseUrl,
      hasApiKey: Boolean(data.apiKey),
      isEnabled: data.isEnabled,
      networkScope: data.networkScope ?? 'public',
      createdAt: '2026-12-29T00:00:00Z',
      updatedAt: '2026-12-29T00:00:00Z',
    }));
  });

  afterEach(() => {
    jest.restoreAllMocks();
  });

  it('switches networkScope options, updates hints, applies smart local suggestion, and submits networkScope', async () => {
    render(
      <App>
        <LlmResourcePoolPage />
      </App>,
    );

    await screen.findByText('DeepSeek');
    expect(screen.getByText('公网云服务')).toBeTruthy();
    expect(screen.getByText('局域网服务')).toBeTruthy();
    expect(screen.getByText('本机模型')).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: /添加服务商/ }));
    const hint = await screen.findByTestId('network-scope-hint');
    const drawer = within(screen.getByRole('dialog', { name: '添加服务商' }));
    const scope = (label: string) => drawer.getByLabelText<HTMLInputElement>(label, { selector: 'input[type="radio"]' });
    expect(hint.textContent).toContain('公网模型接口');

    fireEvent.click(scope('局域网自建服务'));
    expect(screen.getByTestId('network-scope-hint').textContent).toContain('内网地址');

    fireEvent.click(scope('本机模型'));
    expect(screen.getByTestId('network-scope-hint').textContent).toContain('不走系统代理');

    fireEvent.click(scope('公网云服务'));

    fireEvent.change(screen.getByLabelText('服务商标识 (ID)'), {
      target: { value: 'ollama-home' },
    });
    fireEvent.change(screen.getByLabelText('名称'), {
      target: { value: '本机 Ollama' },
    });
    fireEvent.change(screen.getByLabelText('API 基础地址'), {
      target: { value: 'http://127.0.0.1:11434/v1' },
    });

    expect(
      await screen.findByText(/检测到本机模型地址，建议切换为「本机模型」/),
    ).toBeTruthy();

    fireEvent.click(drawer.getByRole('button', { name: '切换为本机模型' }));
    await waitFor(() => {
      expect(scope('本机模型').checked).toBe(true);
    });
    expect(screen.getByText(/当前使用未加密的 HTTP 连接/)).toBeTruthy();

    fireEvent.click(drawer.getByRole('button', { name: /保\s*存/ }));

    await waitFor(() => {
      expect(mockCreateLlmProvider).toHaveBeenCalledWith(
        expect.objectContaining({
          providerId: 'ollama-home',
          name: '本机 Ollama',
          baseUrl: 'http://127.0.0.1:11434/v1',
          networkScope: 'local',
        }),
      );
    });
  }, 30000);

  it('blocks saving Pudding management port even when local scope is selected', async () => {
    render(
      <App>
        <LlmResourcePoolPage />
      </App>,
    );

    await screen.findByText('DeepSeek');
    fireEvent.click(screen.getByRole('button', { name: /添加服务商/ }));
    await screen.findByTestId('network-scope-hint');

    fireEvent.click(screen.getByRole('radio', { name: '本机模型' }));
    fireEvent.change(screen.getByLabelText('服务商标识 (ID)'), {
      target: { value: 'bad-local' },
    });
    fireEvent.change(screen.getByLabelText('名称'), {
      target: { value: '误填管理端口' },
    });
    fireEvent.change(screen.getByLabelText('API 基础地址'), {
      target: { value: 'http://127.0.0.1:8200/v1' },
    });

    fireEvent.click(screen.getByRole('button', { name: /保\s*存/ }));

    expect(
      await screen.findByText(/属于 Pudding 内部管理端口/),
    ).toBeTruthy();
    expect(mockCreateLlmProvider).not.toHaveBeenCalled();
  }, 30000);

  it('loads and preserves existing private networkScope when editing a provider', async () => {
    render(
      <App>
        <LlmResourcePoolPage />
      </App>,
    );

    await screen.findByText('内网 vLLM');
    const editButtons = document.querySelectorAll('.anticon-edit');
    fireEvent.click(editButtons[1]);

    await screen.findByText('编辑服务商');
    await waitFor(() => {
      expect(
        (screen.getByRole('radio', { name: '局域网自建服务' }) as HTMLInputElement).checked,
      ).toBe(true);
    });

    fireEvent.click(screen.getByRole('button', { name: /保\s*存/ }));
    await waitFor(() => {
      expect(mockUpdateLlmProvider).toHaveBeenCalledWith(
        'lan-vllm',
        expect.objectContaining({
          providerId: 'lan-vllm',
          networkScope: 'private',
        }),
      );
    });
  }, 30000);
});
