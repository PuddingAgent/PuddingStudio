// ── 原生文件夹选择器（Desktop WebView2 桥接，浏览器自动降级）──────────
//
// 工作区「项目基路径」的「浏览…」：
//   - 在 Desktop 外壳里：优先弹 Windows 原生文件夹选择器，回填本地目录；
//   - 在浏览器 / 旧外壳 / 原生出错时：返回 `unavailable`，调用方降级到既有 L1
//     （路径输入 + 服务端目录浏览 `GET /api/filesystem/directories` + 校验 API）。
//
// 本模块只做「请求—应答」的纯逻辑，可注入 transport 单测；协议字段见 `shellBridge.ts` 顶部契约。
//
// 三条失效路径是重点（任何一条破了，表现都是「点了浏览没反应」或「表单被写进怪路径」）：
//   1. 没有通道 / 旧外壳不回 ack ⇒ 必须在短超时内返回 unavailable，让调用方降级，而不是永远 pending；
//   2. 别的请求的应答（requestId 不匹配）、畸形应答 ⇒ 一律忽略，不能被串台写进路径；
//   3. 无论怎样结束，监听和定时器都要清掉，否则切页/热更新会累积监听。
// ─────────────────────────────────────────────────────────────

import {
  detectShellTransport,
  FOLDER_PICKER_REQUEST,
  readFolderPickerMessage,
  type ShellTransport,
} from './shellBridge';

/** 等 ack 的上限：原生进程内处理，正常是毫秒级；超过说明外壳不认识这条消息。 */
export const FOLDER_PICKER_ACK_TIMEOUT_MS = 1500;
/** ack 之后等用户操作的上限：对话框可以开很久，但不能让 Promise 永远悬着。 */
export const FOLDER_PICKER_RESULT_TIMEOUT_MS = 10 * 60 * 1000;

export type NativeFolderPickOutcome =
  | { status: 'picked'; path: string }
  | { status: 'cancelled' }
  | {
      status: 'unavailable';
      /** no-transport：浏览器；no-ack：旧外壳；error：原生报错或超时 */
      reason: 'no-transport' | 'no-ack' | 'error';
      message?: string;
    };

export interface PickFolderNativeOptions {
  /** 可注入，便于单测；不传则探测 `window.chrome.webview`。 */
  transport?: ShellTransport | null;
  ackTimeoutMs?: number;
  resultTimeoutMs?: number;
  signal?: AbortSignal;
  /** 仅测试：固定 requestId。 */
  createRequestId?: () => string;
}

let requestCounter = 0;

/** requestId 必须落在原生侧白名单 `[A-Za-z0-9._:-]{1,64}` 内。 */
function defaultRequestId(): string {
  requestCounter += 1;
  const random = Math.random().toString(36).slice(2, 10);
  return `fp-${Date.now().toString(36)}-${requestCounter}-${random}`;
}

/** 当前环境是否有原生通道（同步判断，供按钮点击时决定走原生还是 L1，避免浏览器下多等一个微任务）。 */
export function isNativeFolderPickerAvailable(
  transport: ShellTransport | null | undefined = detectShellTransport(),
): boolean {
  return transport != null;
}

/**
 * 请求原生文件夹选择器。永不 reject：任何失败都折算成 `unavailable`，由调用方降级。
 */
export function pickFolderNative(options: PickFolderNativeOptions = {}): Promise<NativeFolderPickOutcome> {
  const { signal } = options;
  if (signal?.aborted) return Promise.resolve({ status: 'cancelled' });
  const transport = options.transport === undefined ? detectShellTransport() : options.transport;
  if (!transport) {
    return Promise.resolve({ status: 'unavailable', reason: 'no-transport' });
  }

  const ackTimeoutMs = options.ackTimeoutMs ?? FOLDER_PICKER_ACK_TIMEOUT_MS;
  const resultTimeoutMs = options.resultTimeoutMs ?? FOLDER_PICKER_RESULT_TIMEOUT_MS;
  const requestId = (options.createRequestId ?? defaultRequestId)();

  return new Promise<NativeFolderPickOutcome>((resolve) => {
    let settled = false;
    let acknowledged = false;
    let timer: ReturnType<typeof setTimeout> | null = null;
    let removeListener: (() => void) | null = null;

    const settle = (outcome: NativeFolderPickOutcome) => {
      if (settled) return;
      settled = true;
      if (timer !== null) clearTimeout(timer);
      signal?.removeEventListener('abort', cancel);
      try {
        removeListener?.();
      } catch {
        // WebView 已销毁时，解绑异常不能阻止请求结束。
      }
      resolve(outcome);
    };
    const cancel = () => settle({ status: 'cancelled' });

    // 先挂监听再发请求：原生回得足够快时不能错过 ack。
    try {
      removeListener = transport.addMessageListener((event) => {
        if (settled) return;
        const message = readFolderPickerMessage(event.data);
        if (!message || message.requestId !== requestId) return;

        if (message.kind === 'ack') {
          if (acknowledged) return;
          acknowledged = true;
          // 外壳认识这条消息、对话框已在路上：换成长超时等用户操作。
          if (timer !== null) clearTimeout(timer);
          timer = setTimeout(
            () => settle({ status: 'unavailable', reason: 'error', message: '等待原生文件夹选择器超时' }),
            resultTimeoutMs,
          );
          return;
        }
        if (message.status === 'picked') settle({ status: 'picked', path: message.path });
        else if (message.status === 'cancelled') settle({ status: 'cancelled' });
        else settle({ status: 'unavailable', reason: 'error', message: message.message });
      });
      signal?.addEventListener('abort', cancel, { once: true });
      timer = setTimeout(() => settle({ status: 'unavailable', reason: 'no-ack' }), ackTimeoutMs);
      transport.postMessage({ type: FOLDER_PICKER_REQUEST, requestId });
    } catch (error) {
      settle({ status: 'unavailable', reason: 'error', message: error instanceof Error ? error.message : String(error) });
    }
  });
}
