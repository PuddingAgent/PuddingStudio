import {
  CHAT_DIAG_MAX_EVENTS,
  CHAT_DIAG_STORAGE_KEY,
  type ChatDiagPayload,
  type ChatDiagWindow,
} from '../types/chatStateTypes';

export type ChatErrorDiagnosticEvent = Record<string, unknown> & {
  type?: unknown;
  message?: unknown;
  reply?: unknown;
};

/** Canonical terminal payloads carry the redacted runtime report under diagnostic. */
export function normalizeChatErrorDiagnostic(event: ChatErrorDiagnosticEvent): ChatErrorDiagnosticEvent {
  const nested = event.diagnostic ?? event.error;
  return nested && typeof nested === 'object' && !Array.isArray(nested)
    ? { ...event, ...nested as Record<string, unknown> }
    : event;
}

type ChatErrorDiagnosticFallback = {
  sessionId?: string | null;
  turnId?: string | null;
};

function readDiagnosticText(
  event: ChatErrorDiagnosticEvent,
  ...keys: string[]
): string | undefined {
  for (const key of keys) {
    const value = event[key];
    if (typeof value === 'boolean') return String(value);
    if (typeof value === 'string' && value.trim()) return value.trim();
    if (typeof value === 'number' && Number.isFinite(value))
      return String(value);
  }
  return undefined;
}

function escapeDiagnosticCode(value: string): string {
  return value.replaceAll('`', '\\`');
}

export interface OutboundDiagnosticDetail {
  pathCode?: string;
  pathLabel?: string;
  ruleCode?: string;
  ruleLabel?: string;
  policyCode?: string;
  policyLabel?: string;
  resolvedIps: string[];
  proxyEndpoint?: string;
  endpointHost?: string;
  remediationHint: string;
  actionLink?: {
    label: string;
    href: string;
  };
}

const OUTBOUND_PATH_LABELS: Record<string, string> = {
  url_preflight: '地址预检',
  direct: '直连',
  http_proxy: 'HTTP 代理',
  socks_proxy: 'SOCKS 代理',
  tun_fake_ip: '透明代理虚拟地址',
  proxy_exit_ip: '代理出口地址',
  local_model: '本机模型直连',
};

const OUTBOUND_POLICY_LABELS: Record<string, string> = {
  model_api_public: '公网云服务',
  model_api_private: '局域网自建服务',
  model_api_local: '本机模型',
  public: '公网外部请求',
  skill_download: '技能包下载',
  home_assistant: '家庭局域网服务',
};

interface OutboundRuleMeta {
  label: string;
  defaultHint: string;
  showProviderSettingsLink: boolean;
}

const OUTBOUND_RULE_META: Record<string, OutboundRuleMeta> = {
  https_required: {
    label: '公网地址需使用 HTTPS',
    defaultHint:
      '公网模型服务需要使用 https:// 加密连接。请改为 https://，若为本机或局域网自建服务，请到服务商设置切换对应服务位置。',
    showProviderSettingsLink: true,
  },
  loopback_blocked: {
    label: '禁止指向本机回环地址',
    defaultHint:
      '目标地址指向本机回环地址，当前服务商按公网模式校验。如使用本机 Ollama、LM Studio 等服务，请到服务商设置切换为「本机模型」。',
    showProviderSettingsLink: true,
  },
  private_network_blocked: {
    label: '公网模式禁止访问内网地址',
    defaultHint:
      '目标地址解析到局域网或内网网段。若为局域网自建网关，请在服务商设置切换为「局域网自建服务」；若经公司代理访问，请检查系统代理设置。',
    showProviderSettingsLink: true,
  },
  local_nic_blocked: {
    label: '目标指向当前设备网卡地址',
    defaultHint:
      '目标域名解析到当前设备自身网卡，已禁止访问本机服务。请检查域名解析与代理设置，确认填写服务端地址。',
    showProviderSettingsLink: true,
  },
  reserved_management_port: {
    label: '禁止访问 Pudding 管理端口',
    defaultHint:
      '目标端口属于 Pudding 内部管理端口，禁止出站访问。请核对服务商端口或系统代理端口配置。',
    showProviderSettingsLink: true,
  },
  cloud_metadata_blocked: {
    label: '禁止访问云平台元数据地址',
    defaultHint:
      '目标地址属于受保护的云平台元数据地址，已由安全策略拦截。请核对服务商提供的地址。',
    showProviderSettingsLink: true,
  },
  link_local_blocked: {
    label: '禁止访问链路本地或无效网段',
    defaultHint:
      '目标地址属于链路本地或不可访问网段，请核对并更换为有效的模型服务地址。',
    showProviderSettingsLink: true,
  },
  fake_ip_literal_blocked: {
    label: '禁止直接填写代理虚拟地址',
    defaultHint:
      '不能把代理分配的虚拟地址直接填作服务地址，请改填真实的 HTTPS 服务域名。',
    showProviderSettingsLink: true,
  },
  fake_ip_not_allowed: {
    label: '当前请求不支持代理虚拟地址',
    defaultHint:
      '仅 HTTPS 域名请求支持代理虚拟地址转发，请确认使用 https:// 域名并检查代理 DNS 是否混入本机或内网地址。',
    showProviderSettingsLink: true,
  },
  proxy_endpoint_blocked: {
    label: '系统代理地址不可用',
    defaultHint:
      '系统代理地址不可用或指向受保护的管理端口，请检查系统代理的协议、地址与端口配置。',
    showProviderSettingsLink: false,
  },
  proxy_tunnel_mismatch: {
    label: '代理隧道目标不一致',
    defaultHint:
      '代理隧道目标与当前系统代理设置不一致，请核对系统代理与服务域名后重试。',
    showProviderSettingsLink: false,
  },
  userinfo_forbidden: {
    label: '服务地址不能包含账号密码',
    defaultHint:
      '服务地址不能在 @ 前嵌入账号或密码，请移除后在服务商设置中单独填写 API Key。',
    showProviderSettingsLink: true,
  },
  caller_connect_forbidden: {
    label: '不允许直接发起代理隧道',
    defaultHint: '请使用标准 HTTPS 接口地址并检查系统代理设置。',
    showProviderSettingsLink: true,
  },
  invalid_port: {
    label: '服务端口无效',
    defaultHint: '请填写 1 到 65535 之间的有效服务端口号。',
    showProviderSettingsLink: true,
  },
  invalid_scheme: {
    label: '服务地址协议或格式无效',
    defaultHint: '请填写完整的 http:// 或 https:// 模型服务地址。',
    showProviderSettingsLink: true,
  },
  dns_empty: {
    label: '域名未解析到可用地址',
    defaultHint: '未能解析服务商域名，请核对域名拼写并检查网络或 DNS 设置。',
    showProviderSettingsLink: true,
  },
};

function mergeStringRecord(
  target: Record<string, string>,
  source: unknown,
): void {
  if (!source || typeof source !== 'object' || Array.isArray(source)) return;
  for (const [key, value] of Object.entries(
    source as Record<string, unknown>,
  )) {
    if (target[key]) continue;
    if (typeof value === 'string' && value.trim()) {
      target[key] = value.trim();
    } else if (typeof value === 'number' && Number.isFinite(value)) {
      target[key] = String(value);
    } else if (typeof value === 'boolean') {
      target[key] = String(value);
    }
  }
}

function tryParseJsonObject(raw: unknown): Record<string, unknown> | null {
  if (typeof raw !== 'string') return null;
  const trimmed = raw.trim();
  if (!trimmed.startsWith('{')) return null;
  try {
    const parsed = JSON.parse(trimmed) as unknown;
    return parsed && typeof parsed === 'object' && !Array.isArray(parsed)
      ? (parsed as Record<string, unknown>)
      : null;
  } catch {
    return null;
  }
}

export function extractDiagnosticEvidenceMap(
  rawEvent: ChatErrorDiagnosticEvent,
): Record<string, string> {
  const event = normalizeChatErrorDiagnostic(rawEvent);
  const map: Record<string, string> = {};

  mergeStringRecord(map, event.evidence);
  mergeStringRecord(map, event.Evidence);

  for (const key of [
    'evidenceJson',
    'evidence_json',
    'errorEvidence',
    'error_evidence',
  ]) {
    mergeStringRecord(map, tryParseJsonObject(event[key]));
  }

  for (const key of ['reportJson', 'report_json']) {
    const parsedReport = tryParseJsonObject(event[key]);
    if (parsedReport) {
      mergeStringRecord(map, parsedReport.Evidence);
      mergeStringRecord(map, parsedReport.evidence);
    }
  }

  for (const key of [
    'outbound_policy',
    'outbound_path',
    'outbound_rule',
    'outbound_resolved_ips',
    'outbound_proxy',
    'endpoint_host',
  ]) {
    if (!map[key]) {
      const value = readDiagnosticText(event, key);
      if (value) map[key] = value;
    }
  }

  const reportText = readDiagnosticText(event, 'reportText', 'report_text');
  if (reportText) {
    const linePattern =
      /^(outbound_policy|outbound_path|outbound_rule|outbound_resolved_ips|outbound_proxy|endpoint_host)=(.+)$/gm;
    let match = linePattern.exec(reportText);
    while (match) {
      const key = match[1];
      const value = match[2].trim();
      if (!map[key] && value) {
        map[key] = value;
      }
      match = linePattern.exec(reportText);
    }
  }

  return map;
}

export function extractOutboundDiagnosticDetail(
  rawEvent: ChatErrorDiagnosticEvent,
): OutboundDiagnosticDetail | null {
  const event = normalizeChatErrorDiagnostic(rawEvent);
  const evidence = extractDiagnosticEvidenceMap(event);
  const pathCode = evidence.outbound_path;
  const ruleCode = evidence.outbound_rule;
  const policyCode = evidence.outbound_policy;
  const proxyEndpoint = evidence.outbound_proxy;
  const resolvedIps = (evidence.outbound_resolved_ips ?? '')
    .split(',')
    .map((item) => item.trim())
    .filter(Boolean);

  if (
    !pathCode &&
    !ruleCode &&
    !policyCode &&
    !proxyEndpoint &&
    resolvedIps.length === 0
  ) {
    return null;
  }

  const ruleMeta = ruleCode ? OUTBOUND_RULE_META[ruleCode] : undefined;
  let reportRemediation: string | undefined;
  for (const key of ['reportJson', 'report_json']) {
    const parsedReport = tryParseJsonObject(event[key]);
    if (parsedReport) {
      reportRemediation =
        readDiagnosticText(
          parsedReport,
          'RemediationHint',
          'remediationHint',
          'remediation_hint',
        ) ?? reportRemediation;
    }
  }

  const remediationHint =
    readDiagnosticText(
      event,
      'remediationHint',
      'remediation_hint',
      'cause_remediation',
    ) ??
    reportRemediation ??
    ruleMeta?.defaultHint ??
    '请检查服务商地址、服务位置与系统代理设置。';

  const showProviderLink = ruleMeta ? ruleMeta.showProviderSettingsLink : true;

  return {
    pathCode,
    pathLabel: pathCode
      ? (OUTBOUND_PATH_LABELS[pathCode] ?? '其他出站路径')
      : undefined,
    ruleCode,
    ruleLabel: ruleCode
      ? (ruleMeta?.label ?? '出站安全策略拦截')
      : undefined,
    policyCode,
    policyLabel: policyCode
      ? (OUTBOUND_POLICY_LABELS[policyCode] ?? '自定义策略')
      : undefined,
    resolvedIps,
    proxyEndpoint,
    endpointHost:
      evidence.endpoint_host ??
      readDiagnosticText(event, 'endpointHost', 'endpoint_host'),
    remediationHint,
    actionLink: showProviderLink
      ? { label: '前往服务商设置', href: '/admin/llm-resource-pool' }
      : undefined,
  };
}

export function looksLikePersistedErrorDiagnostic(markdown: unknown): boolean {
  if (typeof markdown !== 'string') return false;
  const normalized = markdown.trim().toLowerCase();
  if (!normalized) return false;

  const hasRequestFailureHeading =
    normalized.includes('## 请求失败') || normalized.includes('### 请求失败');
  const hasLookupField =
    normalized.includes('error id:') ||
    normalized.includes('error code:') ||
    normalized.includes('location:') ||
    normalized.includes('trace id:');
  const hasSessionFuseDiagnostic =
    normalized.includes('session fuse triggered') &&
    (normalized.includes('recovery:') || normalized.includes('/resume'));

  return (
    (hasRequestFailureHeading && hasLookupField) || hasSessionFuseDiagnostic
  );
}

export function isChatStreamErrorEvent(
  event: ChatErrorDiagnosticEvent,
): boolean {
  const type = readDiagnosticText(event, 'type')?.toLowerCase();
  // TR-01/CU-02：canonical 事件名（turn.failed/turn.completed）。
  if (type === 'turn.failed') return true;
  if (type !== 'turn.completed') return false;

  return (
    event.isError === true ||
    readDiagnosticText(event, 'status')?.toLowerCase() === 'error' ||
    Boolean(readDiagnosticText(event, 'errorId', 'error_id')) ||
    Boolean(readDiagnosticText(event, 'errorCode', 'error_code')) ||
    looksLikePersistedErrorDiagnostic(event.reply)
  );
}

export function formatChatErrorDiagnostic(
  event: ChatErrorDiagnosticEvent,
  fallback: ChatErrorDiagnosticFallback = {},
): string {
  event = normalizeChatErrorDiagnostic(event);
  const persistedReply = readDiagnosticText(event, 'reply');
  if (persistedReply && looksLikePersistedErrorDiagnostic(persistedReply))
    return persistedReply;

  const message =
    readDiagnosticText(event, 'message', 'errorMessage', 'error', 'reply') ?? '请求处理失败。';
  // 后端契约（可诊断基础设施设计 §12）：标题 + 大概原因 + 稳定因果码 + 阶段 + 处置建议。
  const causeTitle = readDiagnosticText(event, 'causeTitle', 'cause_title');
  const causeShortCause = readDiagnosticText(
    event,
    'causeShortCause',
    'cause_short_cause',
  );
  const causeCode = readDiagnosticText(event, 'causeCode', 'cause_code');
  const causePhase = readDiagnosticText(event, 'causePhase', 'cause_phase');
  const retryable = readDiagnosticText(event, 'retryable');
  const remediationHint =
    readDiagnosticText(
      event,
      'remediationHint',
      'remediation_hint',
      'cause_remediation',
    ) ?? extractOutboundDiagnosticDetail(event)?.remediationHint;
  const outboundDetail = extractOutboundDiagnosticDetail(event);
  const sessionId =
    readDiagnosticText(event, 'sessionId', 'session_id') ??
    fallback.sessionId ??
    undefined;
  const messageOrTurnId =
    readDiagnosticText(event, 'messageId', 'message_id', 'turnId', 'turn_id') ??
    fallback.turnId ??
    undefined;
  const round = readDiagnosticText(event, 'round');
  const maxRounds = readDiagnosticText(event, 'maxRounds', 'max_rounds');
  const diagnosticFields: Array<[label: string, value: string | undefined]> = [
    ['Session ID', sessionId ?? undefined],
    ['Message ID / Turn ID', messageOrTurnId ?? undefined],
    ['Trace ID', readDiagnosticText(event, 'traceId', 'trace_id')],
    ['Error ID', readDiagnosticText(event, 'errorId', 'error_id')],
    ['Location', readDiagnosticText(event, 'location')],
    ['Error Code', readDiagnosticText(event, 'errorCode', 'error_code')],
    ['因果码', causeCode],
    ['失败阶段', causePhase],
    ['可重试', retryable === undefined ? undefined : retryable === 'true' ? '是' : '否'],
    [
      'Round',
      round ? (maxRounds ? `${round}/${maxRounds}` : round) : undefined,
    ],
    ['Model', readDiagnosticText(event, 'modelId', 'model_id', 'model')],
    ['Provider', readDiagnosticText(event, 'providerId')],
    ['HTTP Status', readDiagnosticText(event, 'httpStatusCode')],
    [
      'Endpoint Host',
      readDiagnosticText(event, 'endpointHost', 'endpoint_host'),
    ],
    ['出站路径', outboundDetail?.pathLabel],
    ['拦截规则', outboundDetail?.ruleLabel],
    [
      '解析地址',
      outboundDetail && outboundDetail.resolvedIps.length > 0
        ? outboundDetail.resolvedIps.join(', ')
        : undefined,
    ],
    ['代理端点', outboundDetail?.proxyEndpoint],
    [
      'Timestamp UTC',
      readDiagnosticText(event, 'timestampUtc', 'timestamp_utc', 'recordedAt'),
    ],
  ];
  const lookupLines = diagnosticFields
    .filter((field): field is [string, string] => Boolean(field[1]))
    .map(([label, value]) => `- ${label}: \`${escapeDiagnosticCode(value)}\``);

  return [
    '## 请求失败',
    '',
    // 第一眼就要能认出「哪一类错误」，而不是一行英文异常。
    ...(causeTitle ? [`**${causeTitle}**`, ''] : []),
    ...(causeShortCause ? [causeShortCause, ''] : []),
    message,
    ...(lookupLines.length > 0 ? ['', '### 诊断信息', ...lookupLines] : []),
    ...(remediationHint ? ['', `- 处置建议: ${remediationHint}`] : []),
  ].join('\n');
}

/**
 * 「复制诊断信息」的载荷（可诊断基础设施设计 §12）。
 *
 * 优先使用后端给出的完整现场（`reportText` / `reportJson`，含时间、errorId、traceId、因果码、
 * 阶段、证据与日志定位提示）；后端未提供时，用本地可见字段拼出同样可定位的文本，
 * 保证用户点「复制」拿到的永远是**能贴给维护者的完整信息**，而不是一行英文异常。
 */
export function buildChatDiagnosticCopyPayload(input: {
  event?: ChatErrorDiagnosticEvent | null;
  sessionId?: string | null;
  turnId?: string | null;
  agentId?: string | null;
  errorMessage?: string | null;
  userAgent?: string | null;
  url?: string | null;
  recentPerfEvents?: unknown[];
}): { text: string; json: string } {
  const event = normalizeChatErrorDiagnostic(input.event ?? {});
  const reply = readDiagnosticText(event, 'reply');
  const backendReport =
    readDiagnosticText(event, 'reportText', 'report_text') ??
    (reply && looksLikePersistedErrorDiagnostic(reply) ? reply : undefined);
  const backendJson = readDiagnosticText(event, 'reportJson', 'report_json');
  const evidence = readDiagnosticText(
    event,
    'errorEvidence',
    'error_evidence',
    'evidenceJson',
    'evidence_json',
  );

  const structured = {
    exportedAt: new Date().toISOString(),
    reportVersion:
      readDiagnosticText(event, 'errorReportVersion', 'reportVersion') ?? null,
    sessionId: input.sessionId ?? readDiagnosticText(event, 'sessionId') ?? null,
    turnId: input.turnId ?? readDiagnosticText(event, 'turnId') ?? null,
    agentId: input.agentId ?? null,
    causeCode:
      readDiagnosticText(event, 'causeCode', 'cause_code') ?? null,
    causeTitle:
      readDiagnosticText(event, 'causeTitle', 'cause_title') ?? null,
    causeShortCause:
      readDiagnosticText(event, 'causeShortCause', 'cause_short_cause') ?? null,
    causePhase:
      readDiagnosticText(event, 'causePhase', 'cause_phase') ?? null,
    retryable: readDiagnosticText(event, 'retryable') ?? null,
    remediationHint:
      readDiagnosticText(event, 'remediationHint', 'remediation_hint') ?? null,
    errorId: readDiagnosticText(event, 'errorId', 'error_id') ?? null,
    traceId: readDiagnosticText(event, 'traceId', 'trace_id') ?? null,
    errorCode: readDiagnosticText(event, 'errorCode', 'error_code') ?? null,
    timestampUtc:
      readDiagnosticText(event, 'timestampUtc', 'timestamp_utc') ?? null,
    errorMessage:
      input.errorMessage ??
      readDiagnosticText(event, 'errorMessage', 'message') ??
      null,
    evidence: evidence ?? null,
    userAgent: input.userAgent ?? null,
    url: input.url ?? null,
    recentPerfEvents: input.recentPerfEvents ?? [],
  };

  const text =
    backendReport ??
    [
      '== Pudding 错误报告（前端导出） ==',
      `导出时间(本地): ${structured.exportedAt}`,
      `标题: ${structured.causeTitle ?? '(未提供)'}`,
      `大概原因: ${structured.causeShortCause ?? '(未提供)'}`,
      `因果码: ${structured.causeCode ?? '(未提供)'}`,
      `失败阶段: ${structured.causePhase ?? '(未提供)'}`,
      `可重试: ${structured.retryable === null ? '(未提供)' : structured.retryable === 'true' ? '是' : '否'}`,
      `errorId: ${structured.errorId ?? '(未提供)'}`,
      `traceId: ${structured.traceId ?? '(未提供)'}`,
      `会话 / 回合: ${structured.sessionId ?? '(未提供)'} / ${structured.turnId ?? '(未提供)'}`,
      `Error Code: ${structured.errorCode ?? '(未提供)'}`,
      `时间(UTC): ${structured.timestampUtc ?? '(未提供)'}`,
      `原始消息: ${structured.errorMessage ?? '(未提供)'}`,
      ...(structured.remediationHint ? [`处置建议: ${structured.remediationHint}`] : []),
      ...(structured.evidence ? ['', '-- 证据 --', structured.evidence] : []),
    ].join('\n');

  return {
    text,
    json: backendJson ?? JSON.stringify(structured, null, 2),
  };
}

export function toChatDiagValue(value: unknown, depth = 0): unknown {
  if (value == null) return value;
  if (typeof value === 'string')
    return value.length > 300 ? `${value.slice(0, 300)}...` : value;
  if (typeof value === 'number' || typeof value === 'boolean') return value;
  if (value instanceof Error)
    return { name: value.name, message: value.message };
  if (Array.isArray(value))
    return depth >= 2
      ? `[array:${value.length}]`
      : value.slice(0, 12).map((item) => toChatDiagValue(item, depth + 1));
  if (typeof value === 'object') {
    if (depth >= 2) return '[object]';
    return Object.fromEntries(
      Object.entries(value as Record<string, unknown>)
        .slice(0, 24)
        .map(([key, item]) => [key, toChatDiagValue(item, depth + 1)]),
    );
  }
  return String(value);
}

export function logChatDiag(label: string, payload: ChatDiagPayload = {}) {
  const entry = {
    at: new Date().toISOString(),
    label,
    payload: toChatDiagValue(payload),
  };
  const line = `[Pudding ChatDiag] ${JSON.stringify(entry)}`;
  console.warn(line);
  if (typeof window === 'undefined') return;
  try {
    const diagnosticWindow = window as ChatDiagWindow;
    const current = Array.isArray(diagnosticWindow.__PUDDING_CHAT_DIAG__)
      ? diagnosticWindow.__PUDDING_CHAT_DIAG__
      : [];
    const next = [...current, entry].slice(-CHAT_DIAG_MAX_EVENTS);
    diagnosticWindow.__PUDDING_CHAT_DIAG__ = next;
    window.sessionStorage.setItem(CHAT_DIAG_STORAGE_KEY, JSON.stringify(next));
  } catch {
    // Diagnostics must never affect chat behavior.
  }
}
