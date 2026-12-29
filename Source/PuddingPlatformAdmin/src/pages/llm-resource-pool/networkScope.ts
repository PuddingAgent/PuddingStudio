import type { LlmProviderNetworkScope } from '@/services/platform/api';

export interface NetworkScopeOptionMeta {
  value: LlmProviderNetworkScope;
  label: string;
  shortLabel: string;
  tagColor: string;
  hint: string;
  placeholder: string;
}

export const DEFAULT_NETWORK_SCOPE: LlmProviderNetworkScope = 'public';

export const NETWORK_SCOPE_OPTIONS: readonly NetworkScopeOptionMeta[] = [
  {
    value: 'public',
    label: '公网云服务',
    shortLabel: '公网云服务',
    tagColor: 'blue',
    hint: '适用于公网模型接口（如 DeepSeek、Moonshot、OpenAI 等）。要求使用 https://，支持直连与系统代理。',
    placeholder: '如 https://api.openai.com/v1',
  },
  {
    value: 'private',
    label: '局域网自建服务',
    shortLabel: '局域网服务',
    tagColor: 'geekblue',
    hint: '适用于公司或局域网自建模型网关（如内网 vLLM、OneAPI）。将直接连接内网地址，不经过系统代理。',
    placeholder: '如 http://192.168.1.20:8000/v1',
  },
  {
    value: 'local',
    label: '本机模型',
    shortLabel: '本机模型',
    tagColor: 'green',
    hint: '仅用于当前设备运行的本机模型（如 Ollama、LM Studio）。将直连本机、不走系统代理，并禁止访问 Pudding 管理端口。',
    placeholder: '如 http://127.0.0.1:11434/v1',
  },
] as const;

const MANAGEMENT_PORTS = new Set([8199, 8200, 10596]);

const CLOUD_METADATA_HOSTS = new Set([
  '169.254.169.254',
  '168.63.129.16',
  '100.100.100.200',
  'fd00:ec2::254',
  'metadata.google.internal',
  'metadata.goog',
  'instance-data',
  'metadata.tencentyun.com',
]);

export function normalizeNetworkScope(
  value?: string | null,
): LlmProviderNetworkScope {
  const normalized = value?.trim().toLowerCase();
  if (normalized === 'private' || normalized === 'local') {
    return normalized;
  }
  return DEFAULT_NETWORK_SCOPE;
}

export function getNetworkScopeMeta(
  value?: string | null,
): NetworkScopeOptionMeta {
  const scope = normalizeNetworkScope(value);
  return (
    NETWORK_SCOPE_OPTIONS.find((item) => item.value === scope) ??
    NETWORK_SCOPE_OPTIONS[0]
  );
}

function stripIpv6Brackets(hostname: string): string {
  return hostname.startsWith('[') && hostname.endsWith(']')
    ? hostname.slice(1, -1)
    : hostname;
}

function parseIpv4Octets(host: string): number[] | null {
  const parts = host.split('.');
  if (parts.length !== 4) return null;
  const octets: number[] = [];
  for (const part of parts) {
    if (!/^\d+$/.test(part)) return null;
    const num = Number(part);
    if (!Number.isInteger(num) || num < 0 || num > 255) return null;
    octets.push(num);
  }
  return octets;
}

function isIpv6Loopback(host: string): boolean {
  const normalized = host.toLowerCase();
  return (
    normalized === '::1' ||
    normalized === '0:0:0:0:0:0:0:1' ||
    normalized === '::ffff:127.0.0.1'
  );
}

function isLoopbackHost(host: string): boolean {
  const normalized = host.toLowerCase().replace(/\.$/, '');
  if (
    normalized === 'localhost' ||
    normalized.endsWith('.localhost') ||
    isIpv6Loopback(normalized)
  ) {
    return true;
  }
  const octets = parseIpv4Octets(normalized);
  return octets !== null && octets[0] === 127;
}

function isFakeIpLiteral(host: string): boolean {
  const octets = parseIpv4Octets(host);
  return octets !== null && octets[0] === 198 && (octets[1] === 18 || octets[1] === 19);
}

function isLinkLocalOrInvalidIp(host: string): boolean {
  const normalized = host.toLowerCase();
  if (normalized === '::' || normalized.startsWith('fe80:') || normalized.startsWith('ff')) {
    return true;
  }
  const octets = parseIpv4Octets(normalized);
  if (!octets) return false;
  const [a, b] = octets;
  return a === 0 || a >= 224 || (a === 169 && b === 254);
}

function isPrivateNetworkHost(host: string): boolean {
  const normalized = host.toLowerCase();
  if (normalized.startsWith('fc') || normalized.startsWith('fd')) {
    return normalized.includes(':');
  }
  const octets = parseIpv4Octets(normalized);
  if (!octets) return false;
  const [a, b] = octets;
  if (a === 10) return true;
  if (a === 172 && b >= 16 && b <= 31) return true;
  if (a === 192 && b === 168) return true;
  if (a === 100 && b >= 64 && b <= 127) return true;
  return false;
}

function resolveEffectivePort(url: URL): number {
  if (url.port) {
    const parsed = Number(url.port);
    return Number.isInteger(parsed) ? parsed : 0;
  }
  return url.protocol === 'https:' ? 443 : 80;
}

export interface ProviderBaseUrlAdvice {
  validationError?: string;
  noticeType?: 'info' | 'warning';
  noticeText?: string;
  suggestedScope?: LlmProviderNetworkScope;
  suggestedScopeLabel?: string;
  suggestedHttpsUrl?: string;
}

export function analyzeProviderBaseUrl(
  rawUrl: string | undefined,
  scopeInput?: string | null,
): ProviderBaseUrlAdvice {
  const scope = normalizeNetworkScope(scopeInput);
  const trimmed = rawUrl?.trim();
  if (!trimmed) {
    return {};
  }

  let parsed: URL;
  try {
    parsed = new URL(trimmed);
  } catch {
    return {
      validationError: '请输入完整的 http:// 或 https:// 服务地址',
    };
  }

  if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') {
    return {
      validationError: '仅支持 http:// 或 https:// 协议的服务地址',
    };
  }

  if (parsed.username || parsed.password) {
    return {
      validationError:
        '服务地址不能包含账号或密码，请移除 @ 前的内容并在下方填写 API Key',
    };
  }

  const host = stripIpv6Brackets(parsed.hostname).toLowerCase().replace(/\.$/, '');
  if (!host) {
    return {
      validationError: '请输入有效的服务域名或地址',
    };
  }

  const port = resolveEffectivePort(parsed);
  if (port <= 0 || port > 65535) {
    return {
      validationError: '请填写 1 到 65535 之间的有效端口号',
    };
  }

  if (CLOUD_METADATA_HOSTS.has(host)) {
    return {
      validationError: '禁止填写云平台元数据地址，请核对服务地址',
    };
  }

  if (isFakeIpLiteral(host)) {
    return {
      validationError: '不能直接填写代理虚拟地址，请改填真实的服务域名',
    };
  }

  if (isLinkLocalOrInvalidIp(host)) {
    return {
      validationError: '该地址属于本机链路或无效网段，无法作为模型服务地址',
    };
  }

  if (MANAGEMENT_PORTS.has(port)) {
    return {
      validationError:
        '该端口属于 Pudding 内部管理端口，不可作为模型服务地址，请核对服务端口',
    };
  }

  const loopback = isLoopbackHost(host);
  if (loopback) {
    if (scope !== 'local') {
      return {
        validationError: '当前填写的是本机地址，请先将服务位置切换为「本机模型」',
        noticeType: 'warning',
        noticeText:
          '检测到本机模型地址，建议切换为「本机模型」（直连本机、不走系统代理）。',
        suggestedScope: 'local',
        suggestedScopeLabel: '切换为本机模型',
      };
    }
    if (parsed.protocol === 'http:') {
      return {
        noticeType: 'info',
        noticeText:
          '当前使用未加密的 HTTP 连接，仅建议在当前设备本机环境中使用。',
      };
    }
    return {};
  }

  const privateHost = isPrivateNetworkHost(host);
  if (privateHost) {
    if (scope === 'public') {
      return {
        validationError:
          '当前填写的是局域网地址，请先将服务位置切换为「局域网自建服务」',
        noticeType: 'warning',
        noticeText:
          '检测到局域网地址，建议切换为「局域网自建服务」（直连内网、不走系统代理）。',
        suggestedScope: 'private',
        suggestedScopeLabel: '切换为局域网自建服务',
      };
    }
    if (parsed.protocol === 'http:') {
      return {
        noticeType: 'info',
        noticeText:
          '当前使用未加密的 HTTP 连接，仅建议在受信任的局域网环境中使用。',
      };
    }
    return {};
  }

  if (scope === 'public' && parsed.protocol === 'http:') {
    const suggestedHttpsUrl = trimmed.replace(/^http:\/\//i, 'https://');
    return {
      validationError:
        '公网云服务要求使用 https:// 加密地址；如为局域网或本机自建服务，请切换对应服务位置',
      noticeType: 'warning',
      noticeText:
        '公网云服务需使用加密连接，可一键改为 https://，或切换为「局域网自建服务」。',
      suggestedHttpsUrl,
      suggestedScope: 'private',
      suggestedScopeLabel: '切换为局域网自建服务',
    };
  }

  if (scope === 'local' && parsed.protocol === 'https:') {
    return {
      noticeType: 'info',
      noticeText:
        '当前选择的是「本机模型」，请求将不经过系统代理；如需访问公网云服务，建议切换为「公网云服务」。',
      suggestedScope: 'public',
      suggestedScopeLabel: '切换为公网云服务',
    };
  }

  if ((scope === 'private' || scope === 'local') && parsed.protocol === 'http:') {
    return {
      noticeType: 'info',
      noticeText:
        '当前使用未加密的 HTTP 连接，仅建议在受信任的本机或局域网环境中使用。',
    };
  }

  return {};
}

export function validateProviderBaseUrl(
  rawUrl: string | undefined,
  scopeInput?: string | null,
): Promise<void> {
  const trimmed = rawUrl?.trim();
  if (!trimmed) {
    return Promise.resolve();
  }
  const advice = analyzeProviderBaseUrl(trimmed, scopeInput);
  if (advice.validationError) {
    return Promise.reject(new Error(advice.validationError));
  }
  return Promise.resolve();
}
