import type {
  CliDriver,
  CliModelSource,
  ModelParameters,
  ModelRoutingStrategy,
  ModelSourceKind,
  PoolAgentAcquisitionMode,
  StageAgentAcquisitionMode,
  UnifiedModel,
} from '@/services/modelPoolApi';

export const MODEL_CONFIG_ID_PATTERN = /^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$/;

export const SYSTEM_POOL_IDS = [
  'pool_lightweight',
  'pool_reasoning',
  'pool_coding',
  'pool_reviewer',
] as const;

export const SYSTEM_POOL_LABELS: Record<string, string> = {
  pool_lightweight: '轻量处理池',
  pool_reasoning: '深度推理池',
  pool_coding: '主力编码池',
  pool_reviewer: '独立验收池',
};

export const ROUTING_STRATEGY_LABELS: Record<ModelRoutingStrategy, string> = {
  priority_overflow: '按优先级溢流',
  weighted_rr: '加权轮询',
  least_busy: '最少并发优先',
  cost_first: '低成本优先',
};

export const ROUTING_STRATEGY_OPTIONS = (
  Object.entries(ROUTING_STRATEGY_LABELS) as [ModelRoutingStrategy, string][]
).map(([value, label]) => ({ value, label }));

export const POOL_ACQUISITION_LABELS: Record<PoolAgentAcquisitionMode, string> = {
  reuse_then_spawn: '复用常驻优先，不足自动扩容',
  always_spawn_task_bound: '始终新建任务专属智能体',
  reuse_resident_only: '仅复用常驻智能体',
};

export const POOL_ACQUISITION_OPTIONS = (
  Object.entries(POOL_ACQUISITION_LABELS) as [PoolAgentAcquisitionMode, string][]
).map(([value, label]) => ({ value, label }));

export const STAGE_ACQUISITION_LABELS: Record<StageAgentAcquisitionMode, string> = {
  inherit_pool: '继承模型池默认策略',
  ...POOL_ACQUISITION_LABELS,
};

export const STAGE_ACQUISITION_OPTIONS = (
  Object.entries(STAGE_ACQUISITION_LABELS) as [StageAgentAcquisitionMode, string][]
).map(([value, label]) => ({ value, label }));

export const SOURCE_KIND_LABELS: Record<ModelSourceKind, string> = {
  api: 'HTTP API',
  cli: '本机 CLI',
};

export const CLI_DRIVER_LABELS: Record<CliDriver, string> = {
  codex: 'Codex CLI',
  antigravity: 'Antigravity CLI',
  dsh: 'DeepSeek Harness',
  claude: 'Claude Code CLI',
};

export const CLI_DRIVER_OPTIONS = (
  Object.entries(CLI_DRIVER_LABELS) as [CliDriver, string][]
).map(([value, label]) => ({ value, label }));

export const CLI_MODEL_SOURCE_LABELS: Record<CliModelSource, string> = {
  discovered: '自动探测',
  manual: '手工补录',
};

export const REASONING_EFFORT_OPTIONS = [
  { value: 'low', label: '低（low）' },
  { value: 'medium', label: '中（medium）' },
  { value: 'high', label: '高（high）' },
  { value: 'xhigh', label: '极高（xhigh）' },
];

export const THINKING_MODE_OPTIONS = [
  { value: 'enabled', label: '开启（enabled）' },
  { value: 'disabled', label: '关闭（disabled）' },
  { value: 'auto', label: '自动（auto）' },
];

const FAILOVER_REASON_MAP: Record<string, string> = {
  rate_limited: '触发限流（429）',
  http_429: '触发限流（429）',
  '429': '触发限流（429）',
  too_many_requests: '触发限流（429）',
  insufficient_balance: '余额不足',
  quota_exceeded: '配额耗尽',
  provider_circuit_open: '服务商已熔断',
  circuit_open: '服务商已熔断',
  cli_launch_failed: '本机 CLI 启动失败',
  cli_process_failed: '本机 CLI 执行异常',
  process_start_failed: '进程启动失败',
  timeout: '执行超时',
  no_output_timeout: '无输出超时',
  capacity_full: '并发槽位已满',
  provider_unavailable: '提供方暂不可用',
};

export function formatSourceKind(kind?: ModelSourceKind | string | null): string {
  if (kind === 'api') return SOURCE_KIND_LABELS.api;
  if (kind === 'cli') return SOURCE_KIND_LABELS.cli;
  return '未知来源';
}

export function formatCliDriver(driver?: CliDriver | string | null): string {
  if (driver && driver in CLI_DRIVER_LABELS) {
    return CLI_DRIVER_LABELS[driver as CliDriver];
  }
  return driver || '命令行工具';
}

export function formatRoutingStrategy(strategy?: ModelRoutingStrategy | string | null): string {
  if (strategy && strategy in ROUTING_STRATEGY_LABELS) {
    return ROUTING_STRATEGY_LABELS[strategy as ModelRoutingStrategy];
  }
  return '按优先级溢流';
}

export function formatAcquisitionMode(mode?: StageAgentAcquisitionMode | string | null): string {
  if (mode && mode in STAGE_ACQUISITION_LABELS) {
    return STAGE_ACQUISITION_LABELS[mode as StageAgentAcquisitionMode];
  }
  return STAGE_ACQUISITION_LABELS.inherit_pool;
}

export function formatFailoverReason(reasonCode?: string | null): string {
  const key = reasonCode?.trim().toLowerCase();
  if (!key) return '基础设施异常自动切换';
  return FAILOVER_REASON_MAP[key] ?? '运行通道受限，已自动切模';
}

export function formatModelRef(
  sourceKind?: ModelSourceKind | string | null,
  providerId?: string | null,
  modelId?: string | null,
): string {
  const parts: string[] = [];
  if (sourceKind) parts.push(`[${formatSourceKind(sourceKind)}]`);
  const identity = [providerId, modelId].filter(Boolean).join(' / ');
  if (identity) parts.push(identity);
  return parts.join(' ') || '未指定模型';
}

export function formatModelParametersSummary(
  params?: ModelParameters | null,
): string {
  if (!params) return '';
  const items: string[] = [];
  if (params.reasoningEffort) items.push(`推理强度 ${params.reasoningEffort}`);
  if (params.thinkingMode) items.push(`思考模式 ${params.thinkingMode}`);
  if (typeof params.temperature === 'number') {
    items.push(`温度 ${params.temperature}`);
  }
  if (typeof params.maxOutputTokens === 'number') {
    items.push(`输出上限 ${params.maxOutputTokens}`);
  }
  if (params.extra && Object.keys(params.extra).length > 0) {
    items.push(`扩展项 ${Object.keys(params.extra).length} 个`);
  }
  return items.join(' · ');
}

export function makeCatalogModelKey(
  sourceKind: ModelSourceKind,
  providerId: string,
  modelId: string,
): string {
  return `${sourceKind}::${providerId}::${modelId}`;
}

export function parseCatalogModelKey(
  key: string,
): { sourceKind: ModelSourceKind; providerId: string; modelId: string } | null {
  const first = key.indexOf('::');
  if (first <= 0) return null;
  const second = key.indexOf('::', first + 2);
  if (second <= first + 2) return null;
  const sourceKind = key.slice(0, first);
  if (sourceKind !== 'api' && sourceKind !== 'cli') return null;
  const providerId = key.slice(first + 2, second);
  const modelId = key.slice(second + 2);
  if (!providerId || !modelId) return null;
  return { sourceKind, providerId, modelId };
}

export function formatCatalogModelTitle(model: UnifiedModel): string {
  const source = formatSourceKind(model.sourceKind);
  return `[${source}] ${model.providerName} · ${model.name} (${model.modelId})`;
}

export function formatCatalogOptionLabel(model: UnifiedModel): string {
  const title = formatCatalogModelTitle(model);
  return model.isAvailable ? title : `[不可用] ${title}`;
}

export function formatCatalogUnavailableHint(model: UnifiedModel): string {
  if (model.isAvailable) return '';
  if (model.sourceKind === 'cli') {
    return '该模型在 CLI 提供方中未启用，请先到 CLI 提供方启用';
  }
  return '该模型在模型服务商中未启用或暂不可用，请先到服务商设置检查';
}

export function parseExtraJson(raw?: string | null): {
  value?: Record<string, unknown>;
  problem?: string;
} {
  const trimmed = raw?.trim();
  if (!trimmed) return {};
  try {
    const parsed: unknown = JSON.parse(trimmed);
    if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) {
      return { problem: '扩展参数必须为 JSON 对象（例如键名与值组成的对象）' };
    }
    const keys = Object.keys(parsed as Record<string, unknown>);
    if (keys.some((k) => !k.trim() || k !== k.trim())) {
      return { problem: '扩展参数键名不能为空或包含首尾空格' };
    }
    return { value: parsed as Record<string, unknown> };
  } catch {
    return { problem: '扩展参数 JSON 格式不正确，请检查引号与逗号' };
  }
}

export function normalizeModelParameters(input?: {
  reasoningEffort?: string | null;
  thinkingMode?: string | null;
  temperature?: number | null;
  maxOutputTokens?: number | null;
  extra?: Record<string, unknown> | null;
}): ModelParameters | undefined {
  if (!input) return undefined;
  const result: ModelParameters = {};
  const reasoningEffort = input.reasoningEffort?.trim();
  if (reasoningEffort) result.reasoningEffort = reasoningEffort;
  const thinkingMode = input.thinkingMode?.trim();
  if (thinkingMode) result.thinkingMode = thinkingMode;
  if (typeof input.temperature === 'number' && Number.isFinite(input.temperature)) {
    result.temperature = input.temperature;
  }
  if (
    typeof input.maxOutputTokens === 'number' &&
    Number.isFinite(input.maxOutputTokens) &&
    input.maxOutputTokens > 0
  ) {
    result.maxOutputTokens = Math.trunc(input.maxOutputTokens);
  }
  if (input.extra && Object.keys(input.extra).length > 0) {
    result.extra = input.extra;
  }
  return Object.keys(result).length > 0 ? result : undefined;
}
