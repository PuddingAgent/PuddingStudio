import { request } from '@umijs/max';
import {
  createCliProvider,
  createGlobalModelPool,
  createWorkspaceModelPool,
  deleteCliProvider,
  deleteGlobalModelPool,
  deleteWorkspaceModelPool,
  getCliProvider,
  getGlobalModelPool,
  getWorkspaceModelPool,
  listCliProviders,
  listGlobalModelPools,
  listUnifiedModelCatalog,
  listWorkspaceModelPools,
  modelPoolError,
  previewWorkspaceModelPoolCandidates,
  refreshCliProvider,
  scanSystemCliTools,
  updateCliProvider,
  updateGlobalModelPool,
  updateWorkspaceModelPool,
} from './modelPoolApi';
type CliProvider = import('./modelPoolApi').CliProvider;
type ModelPool = import('./modelPoolApi').ModelPool;
import {
  formatFailoverReason,
  formatModelParametersSummary,
  makeCatalogModelKey,
  normalizeModelParameters,
  parseCatalogModelKey,
  parseExtraJson,
} from '@/components/model-pools/modelPoolMeta';

jest.mock('@umijs/max', () => ({ request: jest.fn() }));
const req = request as jest.Mock;

beforeEach(() => {
  req.mockReset();
});

const sampleCliProvider: CliProvider = {
  providerId: 'cli-codex/1',
  name: 'Codex CLI',
  driver: 'codex',
  desktopAccount: false,
  isEnabled: true,
  maxConcurrent: 2,
  models: [],
};

const samplePool: ModelPool = {
  poolId: 'pool/custom',
  scope: 'global',
  name: '自定义编码池',
  isSystem: false,
  isEnabled: true,
  allowCodeWrite: true,
  routingStrategy: 'priority_overflow',
  agentAcquisitionMode: 'reuse_then_spawn',
  maxConcurrent: 4,
  excludedModelPatterns: ['*flash*'],
  members: [],
  version: 0,
};

describe('modelPoolApi', () => {
  it('calls M1 catalog, cli-provider and global model-pool endpoints with encoded ids', async () => {
    await listUnifiedModelCatalog();
    await listCliProviders();
    await scanSystemCliTools();
    await getCliProvider('cli-codex/1');
    await createCliProvider(sampleCliProvider);
    await updateCliProvider('cli-codex/1', sampleCliProvider);
    await refreshCliProvider('cli-codex/1');
    await deleteCliProvider('cli-codex/1');
    await listGlobalModelPools();
    await getGlobalModelPool('pool/custom');
    await createGlobalModelPool(samplePool);
    await updateGlobalModelPool('pool/custom', samplePool);
    await deleteGlobalModelPool('pool/custom');

    expect(
      req.mock.calls.map(([url, opts]) => `${opts.method} ${url}`),
    ).toEqual([
      'GET /api/llm/model-catalog',
      'GET /api/llm/cli-providers',
      'POST /api/llm/cli-providers/scan',
      'GET /api/llm/cli-providers/cli-codex%2F1',
      'POST /api/llm/cli-providers',
      'PUT /api/llm/cli-providers/cli-codex%2F1',
      'POST /api/llm/cli-providers/cli-codex%2F1/refresh',
      'DELETE /api/llm/cli-providers/cli-codex%2F1',
      'GET /api/llm/model-pools',
      'GET /api/llm/model-pools/pool%2Fcustom',
      'POST /api/llm/model-pools',
      'PUT /api/llm/model-pools/pool%2Fcustom',
      'DELETE /api/llm/model-pools/pool%2Fcustom',
    ]);
  });

  it('calls workspace model-pool endpoints with expectedVersion on DELETE and candidate preview', async () => {
    const wsPool: ModelPool = { ...samplePool, scope: 'workspace', version: 2 };
    await listWorkspaceModelPools('w /');
    await getWorkspaceModelPool('w /', 'pool/custom');
    await createWorkspaceModelPool('w /', { ...wsPool, version: 0 });
    await updateWorkspaceModelPool('w /', 'pool/custom', wsPool);
    await deleteWorkspaceModelPool('w /', 'pool/custom', 2);
    await previewWorkspaceModelPoolCandidates('w /', 'pool/custom');

    const root = '/api/workspaces/w%20%2F/model-pools';
    expect(
      req.mock.calls.map(([url, opts]) => `${opts.method} ${url}`),
    ).toEqual([
      `GET ${root}`,
      `GET ${root}/pool%2Fcustom`,
      `POST ${root}`,
      `PUT ${root}/pool%2Fcustom`,
      `DELETE ${root}/pool%2Fcustom?expectedVersion=2`,
      `GET ${root}/pool%2Fcustom/candidates`,
    ]);
  });

  it('translates server {error} and HTTP status codes cleanly', () => {
    expect(
      modelPoolError({
        response: { status: 400, data: { error: '模型池标识不可修改。' } },
      }),
    ).toBe('模型池标识不可修改。');
    expect(modelPoolError({ response: { status: 403 } })).toContain('没有修改权限');
    expect(modelPoolError({ response: { status: 404 } })).toContain('找不到');
    expect(modelPoolError({ response: { status: 409 } })).toContain('刷新列表后重试');
    expect(modelPoolError({ response: { status: 502 } })).toContain('检查本机工具');
    expect(modelPoolError({ response: { status: 504 } })).toContain('超时');
  });
});

describe('modelPoolMeta helpers', () => {
  it('encodes and parses catalog model keys safely even with colons in modelId', () => {
    const key = makeCatalogModelKey('cli', 'cli-codex', 'org:model:v2');
    expect(parseCatalogModelKey(key)).toEqual({
      sourceKind: 'cli',
      providerId: 'cli-codex',
      modelId: 'org:model:v2',
    });
    expect(parseCatalogModelKey('invalid')).toBeNull();
  });

  it('normalizes model parameters and validates extra JSON objects', () => {
    expect(
      normalizeModelParameters({
        reasoningEffort: ' high ',
        thinkingMode: '  ',
        temperature: 0.3,
        maxOutputTokens: 8192,
        extra: { topP: 0.9 },
      }),
    ).toEqual({
      reasoningEffort: 'high',
      temperature: 0.3,
      maxOutputTokens: 8192,
      extra: { topP: 0.9 },
    });

    expect(parseExtraJson('{"topP": 0.95}')).toEqual({ value: { topP: 0.95 } });
    expect(parseExtraJson('[1, 2]').problem).toBeTruthy();
    expect(parseExtraJson('{bad').problem).toBeTruthy();
  });

  it('formats parameter summary and failover reason in user-facing Chinese', () => {
    expect(
      formatModelParametersSummary({
        reasoningEffort: 'high',
        thinkingMode: 'enabled',
        temperature: 0.2,
        maxOutputTokens: 4096,
      }),
    ).toBe('推理强度 high · 思考模式 enabled · 温度 0.2 · 输出上限 4096');
    expect(formatFailoverReason('rate_limited')).toBe('触发限流（429）');
    expect(formatFailoverReason('insufficient_balance')).toBe('余额不足');
    expect(formatFailoverReason('no_output_timeout')).toBe('无输出超时');
    expect(formatFailoverReason('unknown_code')).toBe('运行通道受限，已自动切模');
  });
});
