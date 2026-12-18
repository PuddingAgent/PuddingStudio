import { pickFolderNative } from './folderPicker';
import {
  readFolderPickerMessage,
  type ShellTransport,
  type WebViewMessageEventLike,
} from './shellBridge';

const ack = { type: 'pudding.folderPicker.ack', requestId: 'fp-1' };
const result = { ...ack, type: 'pudding.folderPicker.result' };
const picked = { ...result, status: 'picked', path: 'D:\\我的项目\\demo' };

function createTransport() {
  const listeners = new Set<(event: WebViewMessageEventLike) => void>();
  const transport: ShellTransport = {
    postMessage: jest.fn(),
    addMessageListener(listener) {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
  };
  return {
    transport,
    emit: (data: unknown) => listeners.forEach((listener) => listener({ data })),
    listeners,
    pick: (id = 'fp-1', signal?: AbortSignal) =>
      pickFolderNative({ transport, createRequestId: () => id, ackTimeoutMs: 20, resultTimeoutMs: 500, signal }),
  };
}

describe('WebView2 原生文件夹选择器', () => {
  beforeEach(() => { jest.useFakeTimers(); });
  afterEach(() => {
    const pending = jest.getTimerCount();
    jest.useRealTimers();
    expect(pending).toBe(0);
  });

  it('普通浏览器立即降级', async () => {
    await expect(pickFolderNative({ transport: null })).resolves.toEqual({
      status: 'unavailable', reason: 'no-transport',
    });
  });

  it('先监听再发送，能收到同步 ack，用户可在短超时过后完成选择', async () => {
    const { transport, emit, pick, listeners } = createTransport();
    transport.postMessage = jest.fn(() => emit(ack));
    const pending = pick();
    expect(transport.postMessage).toHaveBeenCalledWith({ type: 'pudding.folderPicker.request', requestId: 'fp-1' });
    jest.advanceTimersByTime(100);
    emit(picked);
    await expect(pending).resolves.toEqual({ status: 'picked', path: picked.path });
    expect(listeners.size).toBe(0);
  });

  it('并发请求只接收自己的响应，取消不等于降级', async () => {
    const { emit, pick, listeners } = createTransport();
    const first = pick();
    const second = pick('fp-2');
    emit({ ...result, requestId: 'fp-2', status: 'cancelled' });
    expect(listeners.size).toBe(1);
    emit(picked);
    await expect(first).resolves.toEqual({ status: 'picked', path: picked.path });
    await expect(second).resolves.toEqual({ status: 'cancelled' });
    expect(listeners.size).toBe(0);
  });

  it('无 ack 时短超时，忽略其他请求和畸形响应，清除监听', async () => {
    const { emit, pick, listeners } = createTransport();
    const pending = pick();
    emit({ ...ack, requestId: 'other' });
    emit({ ...picked, path: ' ' });
    jest.advanceTimersByTime(20);
    expect(listeners.size).toBe(0);
    emit(picked);
    await expect(pending).resolves.toEqual({ status: 'unavailable', reason: 'no-ack' });
  });

  it('收到 ack 后仍有结果超时，重复 ack 不延长等待', async () => {
    const { emit, pick, listeners } = createTransport();
    const pending = pick();
    emit(ack);
    jest.advanceTimersByTime(400);
    emit(ack);
    jest.advanceTimersByTime(100);
    expect(listeners.size).toBe(0);
    await expect(pending).resolves.toMatchObject({ status: 'unavailable', reason: 'error' });
  });

  it('原生错误降级，不采用错误消息中的路径', async () => {
    const { emit, pick, listeners } = createTransport();
    const pending = pick();
    emit({ ...picked, status: 'error', message: '目录不可用' });
    await expect(pending).resolves.toEqual({ status: 'unavailable', reason: 'error', message: '目录不可用' });
    expect(listeners.size).toBe(0);
  });

  it.each(['postMessage', 'addMessageListener'] as const)('%s 异常时降级并清理', async (method) => {
    const { pick, transport, listeners } = createTransport();
    transport[method] = () => { throw new Error('通道已关闭'); };
    await expect(pick()).resolves.toMatchObject({ status: 'unavailable', reason: 'error' });
    expect(listeners.size).toBe(0);
  });

  it('表单卸载时中断等待，已中断的请求不发送消息', async () => {
    const { emit, pick, listeners, transport } = createTransport();
    const controller = new AbortController();
    const pending = pick('fp-1', controller.signal);
    emit(ack);
    controller.abort();
    await expect(pending).resolves.toEqual({ status: 'cancelled' });
    expect(listeners.size).toBe(0);
    await expect(pick('fp-2', controller.signal)).resolves.toEqual({ status: 'cancelled' });
    expect(transport.postMessage).toHaveBeenCalledTimes(1);
  });

  it.each([
    null, 'string', {}, { ...ack, requestId: '' }, { ...ack, requestId: 'a b' },
    { ...ack, requestId: 'a'.repeat(65) }, { ...picked, type: 'other' },
    { ...result, status: 'picked' }, { ...picked, status: 'unknown' },
    { ...picked, path: '../demo' }, { ...picked, path: 'C:\\a\0b' }, { ...picked, path: 42 },
  ])('忽略不合规消息 %#', (data) => {
    expect(readFolderPickerMessage(data)).toBeNull();
  });
});
