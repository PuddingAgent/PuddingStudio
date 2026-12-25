// ── CLI 与内置智能体聊天框图片输入能力判定与错误解析 ─────────────────────────
// 单一真源：优先消费后端下发的 WorkspaceAgentDto.supportsImageInput；
// 未返回时按 CLI 驱动（codex / antigravity 开启，dsh 及未知驱动关闭）或内置模型兜底。

export const CLI_IMAGE_UNSUPPORTED_MESSAGE = '当前 CLI 工具暂不支持图片输入';
export const BUILTIN_IMAGE_UNSUPPORTED_MESSAGE = '当前智能体暂不支持图片输入';
export const CLI_IMAGE_UNSUPPORTED_ERROR_CODE = 'cli_image_input_unsupported';
export const CLI_IMAGE_UNSUPPORTED_SUBMIT_FALLBACK =
  '当前 CLI 工具暂不支持图片输入，请移除图片后重试。';

export const CLI_IMAGE_MAX_COUNT = 4;
export const BUILTIN_IMAGE_MAX_COUNT = 600;

export const CLI_ALLOWED_IMAGE_FORMAT_LABEL = 'PNG / JPEG / WebP / GIF';
export const CLI_IMAGE_ACCEPT = 'image/png,image/jpeg,image/webp,image/gif';

export const CLI_ALLOWED_IMAGE_MIME_TYPES: ReadonlySet<string> = new Set([
  'image/png',
  'image/jpeg',
  'image/jpg',
  'image/webp',
  'image/gif',
]);

export interface AgentImageInputCapabilityInput {
  supportsImageInput?: boolean | null;
  cliDriver?: string | null;
  cliInstallationId?: string | null;
}

export interface AgentImageInputCapability {
  /** 智能体本身是否支持图片输入（不含工作区选择/禁用/发送中等运行时门槛）。 */
  supported: boolean;
  /** 是否为本机 CLI 接入智能体。 */
  isCliAgent: boolean;
  /** 不支持图片时的用户可见中文原因；支持时为 undefined。 */
  unsupportedReason?: string;
  /** 单轮最大允许发送的图片数量。 */
  maxImages: number;
  /** 受限 MIME 白名单；undefined 表示沿用既有 image/* 策略。 */
  allowedMimeTypes?: ReadonlySet<string>;
  /** 允许格式的可读标签（如 "PNG / JPEG / WebP / GIF"）。 */
  allowedFormatLabel?: string;
  /** 文件选择器的 accept 属性值。 */
  accept: string;
}

export function normalizeCliImageDriver(driver?: string | null): string | undefined {
  if (!driver) return undefined;
  const normalized = driver.trim().toLowerCase();
  if (!normalized) return undefined;
  if (normalized === 'agy' || normalized === 'antigravity') return 'antigravity';
  if (normalized === 'codex') return 'codex';
  if (
    normalized === 'dsh' ||
    normalized === 'deepseek-harness' ||
    normalized === 'deepseek_harness'
  ) {
    return 'dsh';
  }
  return normalized;
}

export function resolveAgentImageInputCapability(
  input: AgentImageInputCapabilityInput,
): AgentImageInputCapability {
  const normalizedDriver = normalizeCliImageDriver(input.cliDriver);
  const isCliAgent = Boolean(normalizedDriver || input.cliInstallationId?.trim());

  let supported: boolean;
  if (typeof input.supportsImageInput === 'boolean') {
    supported = input.supportsImageInput;
  } else if (isCliAgent) {
    supported =
      normalizedDriver === 'codex' || normalizedDriver === 'antigravity';
  } else {
    // 内置智能体在后端未返回 supportsImageInput 时沿用既有视觉模型入口行为
    supported = true;
  }

  return {
    supported,
    isCliAgent,
    unsupportedReason: supported
      ? undefined
      : isCliAgent
        ? CLI_IMAGE_UNSUPPORTED_MESSAGE
        : BUILTIN_IMAGE_UNSUPPORTED_MESSAGE,
    maxImages: isCliAgent ? CLI_IMAGE_MAX_COUNT : BUILTIN_IMAGE_MAX_COUNT,
    allowedMimeTypes: isCliAgent ? CLI_ALLOWED_IMAGE_MIME_TYPES : undefined,
    allowedFormatLabel: isCliAgent ? CLI_ALLOWED_IMAGE_FORMAT_LABEL : undefined,
    accept: isCliAgent ? CLI_IMAGE_ACCEPT : 'image/*',
  };
}

export function isAllowedImageMimeType(
  file: Pick<File, 'type'>,
  allowedMimeTypes?: ReadonlySet<string>,
): boolean {
  const mime = (file.type || '').trim().toLowerCase();
  if (!mime.startsWith('image/')) return false;
  if (!allowedMimeTypes) return true;
  return allowedMimeTypes.has(mime);
}

interface ParsedErrorEnvelope {
  status?: number;
  code?: string;
  message?: string;
}

function readStringField(
  obj: Record<string, unknown> | undefined,
  keys: string[],
): string | undefined {
  if (!obj) return undefined;
  for (const key of keys) {
    const value = obj[key];
    if (typeof value === 'string' && value.trim()) {
      return value.trim();
    }
  }
  return undefined;
}

function asRecord(value: unknown): Record<string, unknown> | undefined {
  return value && typeof value === 'object' && !Array.isArray(value)
    ? (value as Record<string, unknown>)
    : undefined;
}

function parseErrorEnvelope(error: unknown): ParsedErrorEnvelope {
  const errObj = asRecord(error);
  if (!errObj) return {};

  const response = asRecord(errObj.response);
  const statusRaw = response?.status ?? errObj.status;
  const status = typeof statusRaw === 'number' ? statusRaw : undefined;

  const responseData = asRecord(response?.data);
  const directData = asRecord(errObj.data);
  const infoData = asRecord(errObj.info);
  const payload = responseData ?? directData ?? infoData ?? errObj;
  const nestedError = asRecord(payload?.error);

  const code =
    readStringField(payload, ['code', 'errorCode']) ??
    readStringField(nestedError, ['code', 'errorCode']) ??
    readStringField(errObj, ['code', 'errorCode']);

  const message =
    readStringField(payload, ['message', 'errorMessage', 'detail']) ??
    readStringField(nestedError, ['message', 'errorMessage', 'detail']);

  return { status, code, message };
}

export function isCliImageInputUnsupportedError(error: unknown): boolean {
  const { status, code } = parseErrorEnvelope(error);
  if (code?.toLowerCase() !== CLI_IMAGE_UNSUPPORTED_ERROR_CODE) return false;
  return status === undefined || status === 400;
}

/**
 * 解析发送/上传请求错误文案：
 * - 命中 HTTP 400 + code === "cli_image_input_unsupported" 时，优先展示后端返回的可读中文 message，
 *   若为空或非中文技术消息则回落友好中文提示；
 * - 其余错误优先取响应体 message，再回落 Error.message 与兜底文案。
 */
export function extractImageSendErrorMessage(
  error: unknown,
  fallback: string,
): string {
  const envelope = parseErrorEnvelope(error);
  if (isCliImageInputUnsupportedError(error)) {
    const serverMessage = envelope.message;
    if (
      serverMessage &&
      /[\u4e00-\u9fff]/.test(serverMessage) &&
      !serverMessage.startsWith('{') &&
      !serverMessage.startsWith('[')
    ) {
      return serverMessage;
    }
    return CLI_IMAGE_UNSUPPORTED_SUBMIT_FALLBACK;
  }

  if (envelope.message) return envelope.message;

  if (error && typeof error === 'object' && 'message' in error) {
    const msg = (error as { message?: unknown }).message;
    if (typeof msg === 'string' && msg.trim()) return msg.trim();
  }

  return fallback;
}
