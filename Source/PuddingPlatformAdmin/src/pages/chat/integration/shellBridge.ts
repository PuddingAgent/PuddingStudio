// ── WebView2 主工作台与 Desktop 的消息契约 ───────────────────
// 缺少通道时各功能自行降级，不能阻塞普通浏览器渲染。
//
// ## Web 文档面板与原生工具面板互斥
//
//   Web → 原生 : { type: 'pudding.docPanel.opened' }
//                意义：我要占这块宽度了，请你收起工具面板。
//   原生 → Web : { type: 'pudding.toolPanel.opened' }
//                意义：工具面板要展开，请你收起文档面板。
//
// 两边都**只在自己打开时通知**，由对方决定收起 —— 不需要共享宽度数字，
// 这在跨 WebView 边界、拿不到对方占宽的情况下仍然可判定。
// ─────────────────────────────────────────────────────────────

export const DOC_PANEL_OPENED = 'pudding.docPanel.opened';
export const TOOL_PANEL_OPENED = 'pudding.toolPanel.opened';
//
//   ｜原生 → Web：{ type: 'pudding.composer.insert', text }
//   意义：把一段文本插进对话输入框（工具区画布的「添加到对话」）。
//   为什么需要它：画布在另一个 WebView2 里，它自己拿不到输入框；而按钮由原生
//   XAML 画，原生拿得到主 WebView2，却不知道输入框在哪一层 React 组件里。
//   两边各缺一半，所以必须由原生转发一条消息，由最靠近输入框的组件消费。
export const COMPOSER_INSERT = 'pudding.composer.insert';
//
//   ｜原生文件夹选择器（工作区「项目基路径」的「浏览…」，见 `folderPicker.ts`）：
//   Web → 原生 : { type: 'pudding.folderPicker.request', requestId }
//   原生 → Web : { type: 'pudding.folderPicker.ack', requestId }                 （立即回，表示「我认识这条消息」）
//   原生 → Web : { type: 'pudding.folderPicker.result', requestId,
//                  status: 'picked'|'cancelled'|'error', path?, message? }        （用户操作后）
//   为什么要 ack：对话框可以开很久，没法靠「超时」判断外壳是否支持；旧外壳不会回 ack，
//   网页据此在短超时后降级到服务端目录浏览，而用户正在选时则切换为较长的结果超时。
//   原生侧实现与来源校验见 `PuddingDesktop.Foundation/ShellFolderPickerProtocol.cs`（字段名必须逐字一致）。
export const FOLDER_PICKER_REQUEST = 'pudding.folderPicker.request';
export const FOLDER_PICKER_ACK = 'pudding.folderPicker.ack';
export const FOLDER_PICKER_RESULT = 'pudding.folderPicker.result';

export interface WebViewMessageEventLike {
  data: unknown;
}

/** 外壳通道，由 `window.chrome.webview` 提供。 */
export interface ShellTransport {
  postMessage: (message: unknown) => void;
  addMessageListener: (listener: (event: WebViewMessageEventLike) => void) => () => void;
}

interface ChromeWebView {
  postMessage?: (message: unknown) => void;
  addEventListener?: (type: 'message', listener: (event: WebViewMessageEventLike) => void) => void;
  removeEventListener?: (type: 'message', listener: (event: WebViewMessageEventLike) => void) => void;
}

/**
 * 探测 WebView2 宿主。浏览器 / jsdom 下返回 null —— 调用方据此整体降级。
 * 用 `window.chrome.webview` 而不是 UA 嗅探：能力检测比字符串可靠。
 */
export function detectShellTransport(win?: Window | null): ShellTransport | null {
  const target = win ?? (typeof window === 'undefined' ? null : window);
  const webview = (target as (Window & { chrome?: { webview?: ChromeWebView } }) | null)?.chrome
    ?.webview;
  if (!webview?.postMessage || !webview.addEventListener) return null;

  return {
    postMessage: (message) => webview.postMessage?.(message),
    addMessageListener: (listener) => {
      const handler = (event: WebViewMessageEventLike) => listener(event);
      webview.addEventListener?.('message', handler);
      return () => webview.removeEventListener?.('message', handler);
    },
  };
}

/** 只认我们自己的消息：外来 message（别的脚本/扩展）一律忽略。 */
export function readShellMessage(data: unknown): { type: string; text?: string } | null {
  if (typeof data !== 'object' || data === null) return null;
  const type = (data as { type?: unknown }).type;
  if (typeof type !== 'string') return null;
  if (type === COMPOSER_INSERT) {
    // 空文本没有任何意义，当作噪声丢掉，不要给输入框插一个空串。
    const text = (data as { text?: unknown }).text;
    return typeof text === 'string' && text.length > 0 ? { type, text } : null;
  }
  if (type !== DOC_PANEL_OPENED && type !== TOOL_PANEL_OPENED) return null;
  return { type };
}

export type FolderPickerMessage =
  | { kind: 'ack'; requestId: string }
  | { kind: 'result'; requestId: string; status: 'picked'; path: string }
  | { kind: 'result'; requestId: string; status: 'cancelled' }
  | { kind: 'result'; requestId: string; status: 'error'; message?: string };

/**
 * 解析原生回给网页的文件夹选择消息。fail-closed：
 * 缺 requestId、未知 status、`picked` 却没有非空 path，一律当噪声丢掉 ——
 * 否则一条畸形消息就可能把空路径写进用户的表单。
 */
export function readFolderPickerMessage(data: unknown): FolderPickerMessage | null {
  if (typeof data !== 'object' || data === null) return null;
  const record = data as { type?: unknown; requestId?: unknown; status?: unknown; path?: unknown; message?: unknown };
  if (typeof record.requestId !== 'string' || !/^[A-Za-z0-9._:-]{1,64}$/.test(record.requestId)) return null;
  const requestId = record.requestId;

  if (record.type === FOLDER_PICKER_ACK) return { kind: 'ack', requestId };
  if (record.type !== FOLDER_PICKER_RESULT) return null;

  if (record.status === 'picked') {
    // 原生只回传完整的 Windows 本地目录，目录是否可绑定仍由服务端判定。
    return typeof record.path === 'string' && /^[a-z]:[\\/]/i.test(record.path) && !record.path.includes('\0')
      ? { kind: 'result', requestId, status: 'picked', path: record.path }
      : null;
  }
  if (record.status === 'cancelled') return { kind: 'result', requestId, status: 'cancelled' };
  if (record.status === 'error') {
    return {
      kind: 'result',
      requestId,
      status: 'error',
      message: typeof record.message === 'string' ? record.message : undefined,
    };
  }
  return null;
}

export interface ShellBridgeHandlers {
  /** 原生工具面板即将展开 ⇒ Web 收起文档面板。 */
  onToolPanelOpened: () => void;
  /** 原生要求把一段文本插进对话输入框（工具区画布的「添加到对话」）。 */
  onComposerInsert?: (text: string) => void;
}

export interface ShellBridge {
  /** 文档面板打开时调用。没有通道时是 no-op。 */
  notifyDocPanelOpened: () => void;
  dispose: () => void;
}

/**
 * 挂上桥。`transport` 可注入，便于单测；不传则自动探测。
 * 返回的 `dispose` 必须调用，否则热更新/切页会累积监听。
 */
export function attachShellBridge(
  handlers: ShellBridgeHandlers,
  transport: ShellTransport | null = detectShellTransport(),
): ShellBridge {
  if (!transport) {
    return { notifyDocPanelOpened: () => undefined, dispose: () => undefined };
  }

  const remove = transport.addMessageListener((event) => {
    const message = readShellMessage(event.data);
    if (!message) return;
    if (message.type === TOOL_PANEL_OPENED) handlers.onToolPanelOpened();
    else if (message.type === COMPOSER_INSERT && message.text) {
      handlers.onComposerInsert?.(message.text);
    }
  });

  return {
    notifyDocPanelOpened: () => transport.postMessage({ type: DOC_PANEL_OPENED }),
    dispose: remove,
  };
}
