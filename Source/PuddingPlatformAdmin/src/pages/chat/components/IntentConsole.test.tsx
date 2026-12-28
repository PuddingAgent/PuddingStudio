import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import { getIndexStatus } from '@/pages/index-status/api';
import {
  getCacheDiagnostics,
  getCliSessionUsage,
  getContextHealth,
  getSubconsciousDebugState,
  listLlmProviders,
  uploadVisionArtifact,
} from '@/services/platform/api';
import { useStudio } from '../studio/StudioContext';
import IntentConsole from './IntentConsole';
import { createVoiceInputAdapter } from '../hooks/cloudVoiceInput';

jest.mock('../studio/StudioContext', () => ({ useStudio: jest.fn() }));
jest.mock('../hooks/cloudVoiceInput', () => ({
  createVoiceInputAdapter: jest.fn(),
}));

jest.mock('@/services/platform/api', () => ({
  getCacheDiagnostics: jest.fn(),
  getCliSessionUsage: jest.fn(),
  getContextHealth: jest.fn(),
  getSubconsciousDebugState: jest.fn(),
  listLlmProviders: jest.fn(),
  uploadVisionArtifact: jest.fn(),
}));

// 索引态复用 index-status 的只读端点：只替身网络函数，保留纯函数（deriveIndexHealth 等）。
jest.mock('@/pages/index-status/api', () => ({
  ...jest.requireActual('@/pages/index-status/api'),
  getIndexStatus: jest.fn(),
}));

jest.mock('../styles', () => {
  const styles = new Proxy(
    {},
    {
      get: (_target, prop) => String(prop),
    },
  );
  return {
    useChatStyles: () => ({
      styles,
    }),
  };
});

jest.mock('./CommandPalette', () => ({
  __esModule: true,
  COMMANDS: [],
  filterCommands: () => [],
  default: () => null,
}));

// 直接渲染详情，核对用量加载状态和运行数据的透传。
jest.mock('./ContextUsageRing', () => {
  const ReactLib = require('react');
  const Stub = ({
    runtimeDetails,
    cliUsage,
    loading,
    error,
    tLimit,
  }: import('./ContextUsageRing').ContextUsageRingProps) =>
    ReactLib.createElement(
      'div',
      {
        'data-testid': 'context-usage-ring',
        'data-loading': String(loading),
        'data-error': error,
        'data-limit': tLimit,
        'data-cli-input': cliUsage?.inputTokens,
      },
      runtimeDetails,
    );
  return { __esModule: true, default: Stub, ContextUsageRing: Stub };
});

jest.mock('./ComposerActionMenu', () => () => null);
// 核对缓存范围、服务状态、耗时和用量。
jest.mock(
  './ComposerStatusDetails',
  () =>
    ({ summary }: { summary: Record<string, any> }) => (
      <div data-testid="status-details">
        <span data-testid="summary-cache-hit-rate">
          {String(summary.cacheHitRate)}
        </span>
        <span data-testid="summary-cache-scope">
          {String(summary.cacheHitRateScope)}
        </span>
        <span data-testid="summary-cache-samples">
          {String(summary.cacheHitRateSampleCount)}
        </span>
        <span data-testid="summary-context-service">
          {String(summary.contextService)}
        </span>
        <span data-testid="summary-index">{String(summary.index)}</span>
        <span data-testid="summary-background-memory">
          {String(summary.backgroundMemory)}
        </span>
        <span data-testid="summary-model-service">
          {String(summary.modelService)}
        </span>
        <span data-testid="summary-completed-ms">
          {String(summary.turnTimings?.completedMs)}
        </span>
        <span data-testid="summary-prompt-tokens">
          {String(summary.usage?.promptTokens)}
        </span>
        <span data-testid="summary-completion-tokens">
          {String(summary.usage?.completionTokens)}
        </span>
      </div>
    ),
);

const voiceAdapter = {
  isSupported: () => true,
  start: jest.fn(async (callbacks: any) => {
    callbacks.onPermissionGranted?.('Built-in Microphone');
    return { stop: jest.fn(() => callbacks.onFinalTranscript?.('请总结今天的工作')), cancel: jest.fn() };
  }),
};

const baseProps = {
  canViewSystemDiagnostics: true,
  inputValue: '',
  onInputChange: jest.fn(),
  onKeyDown: jest.fn(),
  loading: false,
  onSend: jest.fn(),
  onStop: jest.fn(),
  onExport: jest.fn(),
  disabled: false,
  tLimit: 1000,
  tUsed: 100,
  tPct: 10,
  status: 'idle' as const,
};

function openMore() {
  fireEvent.click(screen.getByRole('button', { name: '更多' }));
}

describe('IntentConsole', () => {
  beforeEach(() => {
    jest.clearAllMocks();
    (createVoiceInputAdapter as jest.Mock).mockReturnValue(voiceAdapter);
    (URL.createObjectURL as jest.Mock).mockImplementation(
      (file: File) => `blob:${file.name}`,
    );
    URL.revokeObjectURL = jest.fn();
    global.Image = class {
      naturalWidth = 64;
      naturalHeight = 64;
      onload: (() => void) | null = null;
      onerror: (() => void) | null = null;
      set src(_value: string) {
        this.onload?.();
      }
    } as unknown as typeof Image;
  });

  afterEach(() => {
    (useStudio as jest.Mock).mockReset();
    window.history.pushState({}, '', '/');
  });

  it('手机点按转写，设置收进加号，切回平板保留草稿', async () => {
    const original = window.innerWidth;
    const resize = (width: number) => {
      Object.defineProperty(window, 'innerWidth', { configurable: true, value: width });
      fireEvent(window, new Event('resize'));
    };
    try {
      resize(375);
      render(<IntentConsole {...baseProps} voiceInputAdapter={voiceAdapter} />);
      const input = screen.getByTestId('chat-input') as HTMLTextAreaElement;
      fireEvent.change(input, { target: { value: '草稿' } });
      expect(screen.queryByRole('button', { name: '更多' })).toBeNull();
      expect(screen.queryByRole('button', { name: '按住说话，松开发送' })).toBeNull();
      fireEvent.click(screen.getByTestId('composer-menu'));
      fireEvent.click(await screen.findByRole('button', { name: '更多设置' }));
      expect(screen.getByTestId('permission-mode-selector')).toBeTruthy();
      fireEvent.click(screen.getByRole('button', { name: '收起更多' }));
      resize(768);
      expect(screen.getByTestId('chat-input')).toBe(input);
      expect(input.value).toBe('草稿');
      expect(screen.getByRole('button', { name: '按住说话，松开发送' })).toBeTruthy();
      resize(767);
      fireEvent.click(screen.getByRole('button', { name: '语音转文字' }), { detail: 1 });
      fireEvent.click(await screen.findByRole('button', { name: '完成录音' }));
      await waitFor(() => expect(input.value).toContain('请总结'));
      expect(baseProps.onSend).not.toHaveBeenCalled();
    } finally {
      resize(original);
    }
  });

  it('常用操作保留发送和语音，展开更多才显示执行设置和用量诊断', () => {
    render(<IntentConsole {...baseProps} balanceIndicator={<button type="button">余额</button>} />);
    const more = screen.getByRole('button', { name: '更多' });
    expect(more.getAttribute('aria-expanded')).toBe('false');
    expect(screen.queryByTestId('permission-mode-selector')).toBeNull();
    expect(screen.queryByTestId('context-usage-ring')).toBeNull();
    expect(screen.queryByText('余额')).toBeNull();
    expect(screen.getByRole('button', { name: '发送' })).toBeTruthy();
    expect(screen.getByRole('button', { name: '按住说话，松开发送' })).toBeTruthy();
    openMore();
    expect(more.getAttribute('aria-expanded')).toBe('true');
    expect(screen.getByTestId('permission-mode-selector')).toBeTruthy();
    expect(screen.getByTestId('context-usage-ring')).toBeTruthy();
    expect(screen.getByText('余额')).toBeTruthy();
    fireEvent.click(more);
    expect(screen.queryByRole('group', { name: '更多操作' })).toBeNull();
  });

  it('运行工作流入口只打开启动面板', () => {
    const open = jest.fn();
    (useStudio as jest.Mock).mockReturnValue({ open });
    render(<IntentConsole {...baseProps} />);
    expect(screen.queryByRole('button', { name: '运行工作流' })).toBeNull();
    openMore();
    fireEvent.click(screen.getByRole('button', { name: '运行工作流' }));
    expect(open).toHaveBeenCalledWith('launch');
  });

  it('renders a capsule keyboard composer with voice entry', () => {
    render(<IntentConsole {...baseProps} voiceInputAdapter={voiceAdapter} />);

    expect(screen.getByTestId('chat-input')).toBeTruthy();
    expect(screen.getByRole('button', { name: '按住说话，松开发送' })).toBeTruthy();
  });

  it('waits for the real transcript and ignores results from a cancelled capture', async () => {
    let handlers: any;
    const handle = { stop: jest.fn(), cancel: jest.fn() };
    const adapter = { isSupported: () => true, start: jest.fn(async (callbacks: any) => { handlers = callbacks; return handle; }) };
    render(<IntentConsole {...baseProps} inputValue="原稿" voiceInputAdapter={adapter} />);
    fireEvent.click(screen.getByRole('button', { name: '按住说话，松开发送' }));
    fireEvent.click(await screen.findByRole('button', { name: '完成录音' }));
    expect(handle.stop).toHaveBeenCalledTimes(1);
    expect((screen.getByTestId('chat-input') as HTMLTextAreaElement).value).toBe('原稿');
    fireEvent.click(screen.getByRole('button', { name: '取消录音' }));
    expect(handle.cancel).toHaveBeenCalledTimes(1);
    act(() => handlers.onFinalTranscript('迟到文字'));
    expect((screen.getByTestId('chat-input') as HTMLTextAreaElement).value).toBe('原稿');
  });

  it('fills live words by replacement, preserves outside edits, and commits final text once', async () => {
    let callbacks: any;
    const handle = { stop: jest.fn(), cancel: jest.fn() };
    const adapter = { isSupported: () => true, start: async (value: any) => { callbacks = value; return handle; } };
    render(<IntentConsole {...baseProps} inputValue="前后" voiceInputAdapter={adapter} />);
    const input = screen.getByTestId('chat-input') as HTMLTextAreaElement; input.setSelectionRange(1, 1);
    fireEvent.click(screen.getByRole('button', { name: '按住说话，松开发送' }));
    await screen.findByRole('button', { name: '完成录音' });
    act(() => { callbacks.onTranscript('你', ''); callbacks.onTranscript('你好', ''); });
    expect(input.value).toBe('前你好后');
    expect((screen.getByTestId('chat-send') as HTMLButtonElement).disabled).toBe(true);
    fireEvent.change(input, { target: { value: '前你好后补充' } });
    fireEvent.click(screen.getByRole('button', { name: '停止录音并保留文字' }));
    expect(handle.stop).toHaveBeenCalledTimes(1);
    act(() => callbacks.onFinalTranscript('你好。'));
    expect(input.value).toBe('前你好。后补充');
    expect((screen.getByTestId('chat-send') as HTMLButtonElement).disabled).toBe(false);
  });

  it('cancel removes this capture, preserves typed text, and fences late events', async () => {
    let callbacks: any;
    const handle = { stop: jest.fn(), cancel: jest.fn() };
    const adapter = { isSupported: () => true, start: async (value: any) => { callbacks = value; return handle; } };
    render(<IntentConsole {...baseProps} inputValue="前后" voiceInputAdapter={adapter} />);
    const input = screen.getByTestId('chat-input') as HTMLTextAreaElement; input.setSelectionRange(1, 1);
    fireEvent.click(screen.getByRole('button', { name: '按住说话，松开发送' })); await screen.findByRole('button', { name: '完成录音' });
    act(() => callbacks.onTranscript('语音', '语音'));
    fireEvent.change(input, { target: { value: '前语音后键入' } });
    fireEvent.click(screen.getByRole('button', { name: '完成录音' }));
    fireEvent.click(screen.getByRole('button', { name: '取消录音' }));
    expect(input.value).toBe('前后键入'); expect(handle.cancel).toHaveBeenCalledTimes(1);
    act(() => { callbacks.onTranscript('迟到', '迟到'); callbacks.onFinalTranscript('迟到'); });
    expect(input.value).toBe('前后键入');
  });

  it('network failure removes provisional words and keeps confirmed draft text', async () => {
    let callbacks: any;
    const adapter = { isSupported: () => true, start: async (value: any) => { callbacks = value; return { stop: jest.fn(), cancel: jest.fn() }; } };
    render(<IntentConsole {...baseProps} voiceInputAdapter={adapter} />);
    fireEvent.click(screen.getByRole('button', { name: '按住说话，松开发送' })); await screen.findByRole('button', { name: '完成录音' });
    act(() => callbacks.onTranscript('确认。临时', '确认。'));
    act(() => callbacks.onError('连接中断', '确认。'));
    expect((screen.getByTestId('chat-input') as HTMLTextAreaElement).value).toBe('确认。');
    expect(screen.getByRole('alert').textContent).toBe('连接中断');
    expect(screen.getByRole('button', { name: '重试录音' })).toBeTruthy();
  });

  it('preserves IME editing and stops live replacement when composition begins', async () => {
    let callbacks: any;
    const handle = { stop: jest.fn(), cancel: jest.fn() };
    const adapter = { isSupported: () => true, start: async (value: any) => { callbacks = value; return handle; } };
    render(<IntentConsole {...baseProps} voiceInputAdapter={adapter} />);
    const input = screen.getByTestId('chat-input') as HTMLTextAreaElement;
    fireEvent.click(screen.getByRole('button', { name: '按住说话，松开发送' })); await screen.findByRole('button', { name: '完成录音' });
    act(() => callbacks.onTranscript('你好', ''));
    fireEvent.compositionStart(input); fireEvent.change(input, { target: { value: '你好拼音' } });
    act(() => callbacks.onTranscript('迟到', ''));
    fireEvent.compositionEnd(input, { data: '拼音' });
    expect(input.value).toBe('你好拼音'); expect(handle.cancel).toHaveBeenCalledTimes(1);
  });

  it('aborts startup immediately and releases a late capture handle', async () => {
    let signal: AbortSignal | undefined; let grant: any;
    const handle = { stop: jest.fn(), cancel: jest.fn() };
    const adapter = { isSupported: () => true, start: (_: any, value?: AbortSignal): Promise<any> => { signal = value; return new Promise(resolve => { grant = resolve; }); } };
    render(<IntentConsole {...baseProps} voiceInputAdapter={adapter} />);
    fireEvent.click(screen.getByRole('button', { name: '按住说话，松开发送' }));
    fireEvent.click(screen.getByRole('button', { name: '取消录音' }));
    expect(signal?.aborted).toBe(true);
    await act(async () => { grant(handle); });
    expect(handle.cancel).toHaveBeenCalledTimes(1);
  });

  it('keeps manual edits inside the voice range and stops replacing them', async () => {
    let callbacks: any;
    const handle = { stop: jest.fn(), cancel: jest.fn() };
    const adapter = { isSupported: () => true, start: async (value: any) => { callbacks = value; return handle; } };
    render(<IntentConsole {...baseProps} voiceInputAdapter={adapter} />);
    const input = screen.getByTestId('chat-input') as HTMLTextAreaElement;
    fireEvent.click(screen.getByRole('button', { name: '按住说话，松开发送' })); await screen.findByRole('button', { name: '完成录音' });
    act(() => callbacks.onTranscript('你好', ''));
    fireEvent.change(input, { target: { value: '你棒' } });
    act(() => callbacks.onTranscript('你好啊', ''));
    expect(input.value).toBe('你棒'); expect(handle.cancel).toHaveBeenCalledTimes(1);
  });

  it('cancels on session switch without rolling the old draft into the new session', async () => {
    let callbacks: any;
    const handle = { stop: jest.fn(), cancel: jest.fn() };
    const adapter = { isSupported: () => true, start: async (value: any) => { callbacks = value; return handle; } };
    const view = render(<IntentConsole {...baseProps} sessionId="old" inputValue="旧稿" voiceInputAdapter={adapter} />);
    fireEvent.click(screen.getByRole('button', { name: '按住说话，松开发送' })); await screen.findByRole('button', { name: '完成录音' });
    act(() => callbacks.onTranscript('旧语音', ''));
    view.rerender(<IntentConsole {...baseProps} sessionId="new" inputValue="新稿" voiceInputAdapter={adapter} />);
    act(() => { callbacks.onTranscript('迟到', ''); callbacks.onFinalTranscript('迟到'); });
    expect((screen.getByTestId('chat-input') as HTMLTextAreaElement).value).toBe('新稿');
    expect(handle.cancel).toHaveBeenCalledTimes(1);
  });

  it('releases during startup, waits for final text, and submits exactly once with the selected metadata', async () => {
    let callbacks: any; let ready: any; let now = 1000;
    const time = jest.spyOn(Date, 'now').mockImplementation(() => now);
    const handle = { stop: jest.fn(), cancel: jest.fn() }; const send = jest.fn(async () => {});
    const adapter = { isSupported: () => true, start: (value: any): Promise<any> => { callbacks = value; return new Promise(resolve => { ready = resolve; }); } };
    render(<IntentConsole {...baseProps} inputValue="原稿" onSendWithMetadata={send} voiceInputAdapter={adapter} />);
    (screen.getByTestId('chat-input') as HTMLTextAreaElement).setSelectionRange(2, 2);
    fireEvent.keyDown(window, { code: 'Space', ctrlKey: true, shiftKey: true }); now += 500;
    fireEvent.keyUp(window, { code: 'Space' }); expect(send).not.toHaveBeenCalled();
    await act(async () => { ready(handle); }); expect(handle.stop).toHaveBeenCalledTimes(1);
    act(() => callbacks.onTranscript('你好', '')); expect(send).not.toHaveBeenCalled();
    act(() => { callbacks.onFinalTranscript('你好。'); callbacks.onFinalTranscript('重复'); });
    await waitFor(() => expect(send).toHaveBeenCalledTimes(1));
    expect(send).toHaveBeenCalledWith('原稿你好。', { reasoningEffort: 'high' }); time.mockRestore();
  });

  it('Escape cancels final draining and never submits late text', async () => {
    let callbacks: any; let now = 1000; const time = jest.spyOn(Date, 'now').mockImplementation(() => now);
    const send = jest.fn(); const handle = { stop: jest.fn(), cancel: jest.fn() };
    const adapter = { isSupported: () => true, start: async (value: any) => { callbacks = value; return handle; } };
    render(<IntentConsole {...baseProps} inputValue="原稿" onSend={send} voiceInputAdapter={adapter} />);
    fireEvent.keyDown(window, { code: 'Space', ctrlKey: true, shiftKey: true });
    await act(async () => {}); now += 500; fireEvent.keyUp(window, { code: 'Space' });
    fireEvent.keyDown(window, { key: 'Escape' }); act(() => callbacks.onFinalTranscript('迟到'));
    expect(send).not.toHaveBeenCalled(); expect((screen.getByTestId('chat-input') as HTMLTextAreaElement).value).toBe('原稿'); time.mockRestore();
  });

  it('failed automatic send retains the final draft for retry', async () => {
    let callbacks: any; let now = 1000; const time = jest.spyOn(Date, 'now').mockImplementation(() => now);
    const send = jest.fn(async () => { throw new Error('offline'); });
    const adapter = { isSupported: () => true, start: async (value: any) => { callbacks = value; return { stop: jest.fn(), cancel: jest.fn() }; } };
    render(<IntentConsole {...baseProps} onSendWithMetadata={send} voiceInputAdapter={adapter} />);
    fireEvent.keyDown(window, { code: 'Space', ctrlKey: true, shiftKey: true }); await act(async () => {});
    now += 500; fireEvent.keyUp(window, { code: 'Space' }); act(() => callbacks.onFinalTranscript('保留文字'));
    await waitFor(() => expect(screen.getByRole('alert').textContent).toContain('发送未成功'));
    expect((screen.getByTestId('chat-input') as HTMLTextAreaElement).value).toBe('保留文字'); expect(send).toHaveBeenCalledTimes(1); time.mockRestore();
  });

  it.each([0, 1])('mouse button %s holds and submits on release without clicking Send', async (button) => {
    const oldPointer = window.PointerEvent; (window as any).PointerEvent = MouseEvent;
    let callbacks: any; let now = 1000; const time = jest.spyOn(Date, 'now').mockImplementation(() => now);
    const handle = { stop: jest.fn(), cancel: jest.fn() }; const send = jest.fn();
    const adapter = { isSupported: () => true, start: async (value: any) => { callbacks = value; return handle; } };
    render(<IntentConsole {...baseProps} voiceInputAdapter={adapter} onSend={send} />);
    const target = button === 0 ? screen.getByRole('button', { name: '按住说话，松开发送' }) : screen.getByTestId('chat-input');
    fireEvent.pointerDown(target, { button }); await act(async () => {});
    now += 500; fireEvent.pointerUp(window, { button });
    expect(handle.stop).toHaveBeenCalledTimes(1); expect(send).not.toHaveBeenCalled();
    act(() => callbacks.onFinalTranscript('鼠标语音'));
    await waitFor(() => expect(send).toHaveBeenCalledWith('鼠标语音', { reasoningEffort: 'high' }));
    time.mockRestore(); (window as any).PointerEvent = oldPointer;
  });

  it('does not send a pre-existing draft when no speech was recognized', async () => {
    let callbacks: any; let now = 1000; const time = jest.spyOn(Date, 'now').mockImplementation(() => now);
    const send = jest.fn(); const adapter = { isSupported: () => true, start: async (value: any) => { callbacks = value; return { stop: jest.fn(), cancel: jest.fn() }; } };
    render(<IntentConsole {...baseProps} inputValue="不能误发的原稿" voiceInputAdapter={adapter} onSend={send} />);
    fireEvent.keyDown(window, { code: 'Space', ctrlKey: true, shiftKey: true }); await act(async () => {});
    now += 500; fireEvent.keyUp(window, { code: 'Space' }); act(() => callbacks.onFinalTranscript(''));
    expect(send).not.toHaveBeenCalled(); expect((screen.getByTestId('chat-input') as HTMLTextAreaElement).value).toBe('不能误发的原稿'); time.mockRestore();
  });

  it('exposes a URL-gated browser test greeting filler', () => {
    const onInputChange = jest.fn();
    window.history.pushState(
      {},
      '',
      '/admin/chat?workspaceId=default&uiTest=1',
    );

    render(
      <IntentConsole
        {...baseProps}
        onInputChange={onInputChange}
        voiceInputAdapter={voiceAdapter}
      />,
    );

    fireEvent.click(screen.getByRole('button', { name: '填入测试问候' }));

    expect(onInputChange).toHaveBeenCalledWith('你好');
  });

  it('sends the inline voice transcript through the draft submit boundary', async () => {
    const onSend = jest.fn();

    function ControlledIntentConsole() {
      const [value, setValue] = React.useState('');
      return (
        <IntentConsole
          {...baseProps}
          inputValue={value}
          onInputChange={setValue}
          voiceInputAdapter={voiceAdapter}
          onSend={onSend}
        />
      );
    }

    render(<ControlledIntentConsole />);

    fireEvent.click(screen.getByRole('button', { name: '按住说话，松开发送' }));
    fireEvent.click(await screen.findByRole('button', { name: '完成录音' }));

    await waitFor(() => {
      expect((screen.getByTestId('chat-input') as HTMLTextAreaElement).value).toBe('请总结今天的工作');
      expect((screen.getByTestId('chat-send') as HTMLButtonElement).disabled).toBe(false);
    });

    fireEvent.click(screen.getByTestId('chat-send'));

      await waitFor(() => {
        // 契约为「文本 + metadata」：思考强度是产品级选择，
        // 任何发送路径（含兜底与语音转录）都必须带上，不能只传文本。
        expect(onSend).toHaveBeenCalledWith('请总结今天的工作', {
          reasoningEffort: 'high',
        });
      });
  });

  it('renders backend queued interactions as read-only snapshots with steering control', async () => {
    const updateQueued = jest.fn();
    const steerQueued = jest.fn(async () => {});

    render(
      <IntentConsole
        {...baseProps}
        loading
        status="streaming"
        interactionQueue={[
          {
            id: 'queue-1',
            text: '请先检查最新日志',
            createdAt: Date.now(),
            status: 'queued',
            source: 'backend_message_queue',
          },
        ]}
        onUpdateQueuedInteraction={updateQueued}
        onSteerQueuedInteraction={steerQueued}
      />,
    );

    expect(screen.getByTestId('interaction-queue')).toBeTruthy();
    expect(
      screen.getByText('消息认领后移入会话记录，⚡ 可将本地待发文字作为中途补充'),
    ).toBeTruthy();
    const queueMessage = screen.getByLabelText('队列消息');
    expect(queueMessage.getAttribute('aria-readonly')).toBe('true');
    expect(queueMessage.tagName).toBe('DIV');

    // 展开队列面板后动作按钮才进入可访问树（aria-hidden=!open）
    fireEvent.click(screen.getByTestId('message-queue-trigger'));
    // 后端队列项不能在前端转换为插嘴（避免重复执行），⚡ 按钮保持禁用
    const steerButton = screen.getByRole('button', {
      name: '无法中途补充这条消息',
    }) as HTMLButtonElement;
    expect(steerButton.disabled).toBe(true);
    expect(updateQueued).not.toHaveBeenCalled();
    expect(steerQueued).not.toHaveBeenCalled();
  });

  it('P1#10: renders retrying via queue dropdown — real retry warning + summary, busy-wait waiting without error', () => {
    render(
      <IntentConsole
        {...baseProps}
        loading
        status="streaming"
        interactionQueue={[
          {
            id: 'retry-1',
            text: '请重试该任务',
            createdAt: Date.now(),
            status: 'retrying',
            source: 'backend_message_queue',
            error: '{"message":"执行超时，正在重试"}',
            metadata: { attemptCount: '2' },
          },
          {
            id: 'busy-1',
            text: '等 Agent 空闲',
            createdAt: Date.now(),
            status: 'retrying',
            source: 'backend_message_queue',
            error:
              '{"executionState":"Busy","message":"Agent 正在处理其他请求"}',
            metadata: { attemptCount: '1' },
            waitReason: 'busy-wait',
          },
        ]}
      />,
    );

    // retrying ×2 归入排队：2 待认领 · 0 引导中 · 0 已结束
    expect(screen.getByText('2 待认领 · 0 引导中 · 0 已结束')).toBeTruthy();
    // 真实失败重试：警示标签 + 尝试次数 + 摘要错误
    expect(screen.getByText('重试中 · 第 2 次')).toBeTruthy();
    expect(screen.getByText('执行超时，正在重试')).toBeTruthy();
    // busy-wait：等待标签，且不渲染任何错误
    expect(screen.getByText('排队中 · 等待智能体空闲')).toBeTruthy();
    expect(screen.queryByText('Agent 正在处理其他请求')).toBeNull();
    // 不再渲染红色原文 JSON
    expect(screen.queryByText(/executionState/)).toBeNull();
  });

  it('renders injected steering state with round and latency diagnostics', () => {
    render(
      <IntentConsole
        {...baseProps}
        loading
        status="streaming"
        interactionQueue={[
          {
            id: 'queue-1',
            text: '请优先检查注入状态',
            createdAt: Date.now() - 5000,
            status: 'steering_injected',
            steeringId: 'steering-1',
            submittedAt: 1000,
            injectedAt: 3250,
            injectedRound: 4,
            injectionLatencyMs: 2250,
          },
        ]}
      />,
    );

    expect(screen.getByText('已注入 · 第 4 轮')).toBeTruthy();
    expect(screen.getByText('提交后 2.3s 注入，稍后自动收起')).toBeTruthy();
    expect(
      screen.getByLabelText('队列消息').getAttribute('aria-readonly'),
    ).toBe('true');
  });

  it('stages multiple images, allows removal and sends remaining images with edited text', async () => {
    const sendWithMetadata = jest.fn(async () => {});
    const upload = uploadVisionArtifact as jest.Mock;
    upload
      .mockResolvedValueOnce({
        artifactId: 'vision-first',
        mimeType: 'image/png',
        capturedAt: 1,
      })
      .mockResolvedValueOnce({
        artifactId: 'vision-second',
        mimeType: 'image/png',
        capturedAt: 2,
      });

    function ControlledIntentConsole() {
      const [value, setValue] = React.useState('');
      return (
        <IntentConsole
          {...baseProps}
          workspaceId="default"
          inputValue={value}
          onInputChange={setValue}
          onSendWithMetadata={sendWithMetadata}
        />
      );
    }

    render(<ControlledIntentConsole />);
    const first = new File(['first'], 'first.png', { type: 'image/png' });
    const second = new File(['second'], 'second.png', { type: 'image/png' });
    fireEvent.change(screen.getByTestId('image-file-input'), {
      target: { files: [first, second] },
    });

    expect(screen.getAllByTestId('image-preview-item')).toHaveLength(2);
    fireEvent.click(screen.getByRole('button', { name: '移除图片 first.png' }));
    expect(screen.getAllByTestId('image-preview-item')).toHaveLength(1);
    fireEvent.change(screen.getByTestId('image-file-input'), {
      target: { files: [first] },
    });
    fireEvent.change(screen.getByTestId('chat-input'), {
      target: { value: '比较这两张图' },
    });
    fireEvent.click(screen.getByRole('button', { name: '发送' }));

    await waitFor(() => expect(sendWithMetadata).toHaveBeenCalledTimes(1));
    expect(upload).toHaveBeenCalledTimes(2);
    // ADR-077：图片以 typed content parts 提交；metadata 只保留投影事实。
    expect(sendWithMetadata).toHaveBeenCalledWith(
      '比较这两张图',
      expect.objectContaining({
        inputMode: 'image',
        imageCount: '2',
      }),
      [
        { type: 'image', artifactId: 'vision-first', detail: 'original' },
        { type: 'image', artifactId: 'vision-second', detail: 'original' },
      ],
    );
    expect(screen.queryByTestId('image-preview-list')).toBeNull();
  });

  it('uploads BMP originals unchanged and lets server preprocessing convert (74ae4e0)', async () => {
    const sendWithMetadata = jest.fn(async () => {});
    const upload = uploadVisionArtifact as jest.Mock;
    upload.mockResolvedValue({
      artifactId: 'vision-bmp-converted',
      mimeType: 'image/png',
      capturedAt: 1,
    });
    const drawImage = jest.fn();
    const originalCreateElement = document.createElement.bind(document);
    const createElement = jest
      .spyOn(document, 'createElement')
      .mockImplementation((tagName: string, options?: ElementCreationOptions) => {
        if (tagName.toLowerCase() !== 'canvas') {
          return originalCreateElement(tagName, options);
        }
        return {
          width: 0,
          height: 0,
          getContext: () => ({ drawImage }),
          toBlob: (callback: BlobCallback) =>
            callback(new Blob(['png'], { type: 'image/png' })),
        } as unknown as HTMLCanvasElement;
      });

    try {
      render(
        <IntentConsole
          {...baseProps}
          workspaceId="default"
          onSendWithMetadata={sendWithMetadata}
        />,
      );
      const bmp = new File(['bitmap'], 'clipboard.bmp', {
        type: 'image/bmp',
      });
      fireEvent.change(screen.getByTestId('image-file-input'), {
        target: { files: [bmp] },
      });
      fireEvent.click(screen.getByRole('button', { name: '发送' }));

      await waitFor(() => expect(upload).toHaveBeenCalledTimes(1));
      const uploadedFile = upload.mock.calls[0][1] as File;
      // 契约（随模块 74ae4e0 引入）：**保留原文件**，BMP 属 provider 安全类型 ⇒ 本地**不得**改写
      // 文件名/类型，也**不得**走 canvas 转换路径；模型可用副本由**服务端预处理**生成。
      // 依据：visionArtifactImage.ts 的文档注释 + 其单测 visionArtifactImage.test.ts
      //（it.each 'uploads %s unchanged for server preprocessing'，含 image/bmp，当前为绿）。
      expect(uploadedFile.name).toBe('clipboard.bmp');
      expect(uploadedFile.type).toBe('image/bmp');
      expect(drawImage).not.toHaveBeenCalled();
      expect(sendWithMetadata).toHaveBeenCalledTimes(1);
    } finally {
      createElement.mockRestore();
    }
  });

  // ── P0-A 第一批：鼠标排队 / 独立停止 / 补充当前任务 ──

  it.each([false, true])('submits the visible IME draft with a lagging parent (busy=%s)', (loading) => {
    const submitted = jest.fn();
    function ControlledComposer() {
      const [value, setValue] = React.useState('');
      return <IntentConsole {...baseProps} inputValue={value} onInputChange={setValue}
        loading={loading} onSend={(draft: string = value) => {
          if (draft.trim()) submitted(draft);
          setValue('');
        }} />;
    }
    render(<ControlledComposer />);
    const input = screen.getByTestId('chat-input') as HTMLTextAreaElement;
    fireEvent.compositionStart(input);
    fireEvent.change(input, { target: { value: '开始测试，浏览器工具打开测试页' } });
    const send = screen.getByTestId('chat-send') as HTMLButtonElement;
    expect(send.disabled).toBe(false);
    fireEvent.click(send);
    expect(submitted).toHaveBeenCalledWith('开始测试，浏览器工具打开测试页');
    expect(submitted).toHaveBeenCalledTimes(1);
    expect(input.value).toBe('');
    expect(send.disabled).toBe(true);
    // A later IME notification must neither resubmit nor resurrect the draft.
    fireEvent.compositionEnd(input);
    expect(input.value).toBe('');
    expect(submitted).toHaveBeenCalledTimes(1);
  });

  it('running composer sends via the same submit chain as Enter instead of hijacking stop', () => {
    const onSend = jest.fn();
    const onStop = jest.fn();
    render(
      <IntentConsole
        {...baseProps}
        loading
        status="streaming"
        inputValue="排队第二条消息"
        onSend={onSend}
        onStop={onStop}
      />,
    );

    const queueButton = screen.getByRole('button', { name: '排队等待' });
    fireEvent.click(queueButton);

    expect(onSend).toHaveBeenCalledTimes(1);
    expect(onStop).not.toHaveBeenCalled();
  });

  it('超时可取消并填回原文，绝不自动发送、清空队列或覆盖草稿', () => {
    const props = {
      ...baseProps, loading: true, status: 'thinking' as const, onStopAll: jest.fn(),
      activity: { id: 't1', progress: '1', action: '正在调用工具：读取文件',
        step: 'read', updated: Date.now() - 61000, since: Date.now() - 65000,
        waiting: false, retryText: '请检查变更' },
    };
    const view = render(<IntentConsole {...props} inputValue="另一件事" />);
    expect(screen.queryByText('取消并准备重试')).toBeNull();
    expect(screen.getByText('取消本轮')).toBeTruthy();
    view.rerender(<IntentConsole {...props} />);
    fireEvent.click(screen.getByRole('button', { name: '取消并准备重试' }));
    expect(props.onStop).toHaveBeenCalledTimes(1);
    expect(props.onStopAll).not.toHaveBeenCalled();
    expect(props.onSend).not.toHaveBeenCalled();
    expect((screen.getByTestId('chat-input') as HTMLTextAreaElement).value).toBe('请检查变更');
  });

  it('renders a dedicated stop button while running and hides it when idle', () => {
    const onStop = jest.fn();
    const { rerender } = render(
      <IntentConsole
        {...baseProps}
        loading
        status="streaming"
        onStop={onStop}
      />,
    );

    fireEvent.click(screen.getByRole('button', { name: '停止当前执行' }));
    expect(onStop).toHaveBeenCalledTimes(1);

    rerender(
      <IntentConsole
        {...baseProps}
        loading={false}
        status="completed"
        onStop={onStop}
      />,
    );
    expect(screen.queryByRole('button', { name: '停止当前执行' })).toBeNull();
    expect(screen.getByRole('button', { name: '发送' })).toBeTruthy();
  });

  it('offers steering while running with a text draft, sharing the Ctrl/Cmd+Enter chain', async () => {
    const onSteerCurrent = jest.fn(async () => true);

    function ControlledComposer() {
      const [value, setValue] = React.useState('请顺带检查错误日志');
      return (
        <IntentConsole
          {...baseProps}
          loading
          status="tool_executing"
          inputValue={value}
          onInputChange={setValue}
          onSteerCurrent={onSteerCurrent}
        />
      );
    }

    render(<ControlledComposer />);

    expect(screen.getByText('Enter 排队等待，本轮结束后发送')).toBeTruthy();
    expect(screen.getByText('Ctrl/Cmd+Enter 中途补充，当前步骤结束后交给本轮')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: '中途补充' }));
    expect(baseProps.onSend).not.toHaveBeenCalled();
    expect(baseProps.onStop).not.toHaveBeenCalled();
    await waitFor(() => {
      expect(onSteerCurrent).toHaveBeenCalledWith('请顺带检查错误日志');
    });
  });

  // ── 诊断报告 §5–§6：真实数字 / 三态纪律 ──

  /** 五个诊断请求的替身基线：默认「全部失败」，各用例按需覆盖。 */
  const stubDiagnosticsRequests = (overrides: {
    contextHealth?: unknown;
    cacheDiagnostics?: unknown;
    indexStatus?: unknown;
    subconscious?: unknown;
    providers?: unknown;
  }) => {
    (getContextHealth as jest.Mock).mockReset();
    (getCacheDiagnostics as jest.Mock).mockReset();
    (getIndexStatus as jest.Mock).mockReset();
    (getSubconsciousDebugState as jest.Mock).mockReset();
    (listLlmProviders as jest.Mock).mockReset();

    const settle = (
      mocked: jest.Mock,
      value: unknown,
      failureReason: unknown,
    ) => {
      if (value !== undefined) mocked.mockResolvedValue(value);
      else mocked.mockRejectedValue(failureReason);
    };

    settle(getContextHealth as jest.Mock, overrides.contextHealth, {
      // 与真实 axios 错误一致：业务码在 response.data.code。
      response: { status: 409, data: { code: 'context_window_unresolved' } },
    });
    settle(
      getCacheDiagnostics as jest.Mock,
      overrides.cacheDiagnostics,
      new Error('cache offline'),
    );
    settle(getIndexStatus as jest.Mock, overrides.indexStatus, {
      response: { status: 401 },
    });
    settle(getSubconsciousDebugState as jest.Mock, overrides.subconscious, {
      response: { status: 404 },
    });
    settle(
      listLlmProviders as jest.Mock,
      overrides.providers,
      new Error('providers offline'),
    );
  };

  it('loads only the current CLI receipt and discards late replies and mismatched models', async () => {
    stubDiagnosticsRequests({});
    let complete!: (value: unknown) => void;
    const pending = new Promise(resolve => { complete = resolve; });
    const cli = { driver: 'dsh', modelId: 'm', inputTokens: 333, contextUsedTokens: 222, contextWindowTokens: 8888 };
    (getCliSessionUsage as jest.Mock).mockReturnValueOnce(pending).mockResolvedValue(cli);
    const props = { ...baseProps, workspaceId: 'w', cliDriver: 'dsh', cliModelId: 'm' };
    const view = render(<IntentConsole {...props} sessionId="first" />);
    expect(getCliSessionUsage).toHaveBeenCalledWith('w', 'first');
    view.rerender(<IntentConsole {...props} sessionId="second" />);
    openMore();
    const ring = () => screen.getByTestId('context-usage-ring');
    await waitFor(() => expect(ring().getAttribute('data-limit')).toBe('8888'));
    await act(async () => { complete({ ...cli, inputTokens: 999 }); await pending; });
    expect(ring().getAttribute('data-cli-input')).toBe('333');
    view.rerender(<IntentConsole {...props} sessionId="second" cliModelId="other" />);
    await waitFor(() => expect(ring().getAttribute('data-loading')).toBe('false'));
    expect(ring().getAttribute('data-cli-input')).toBeNull();
    expect(ring().getAttribute('data-limit')).toBe('0');
    expect(getContextHealth).not.toHaveBeenCalled();
    expect(getCacheDiagnostics).not.toHaveBeenCalled();
    expect(getIndexStatus).not.toHaveBeenCalled();
  });

  // 回归（2026-11-13）：上下文用量指示器只在「上次压缩：」前缀时刷新，
  // 而 skipped 终态文案是「未压缩：…」，于是压缩完成后指示器停在旧值，
  // 直到用户发下一条消息（status→completed）才更新。任何压缩终态都必须刷新。
  it('loads session usage without requesting administrator diagnostics for a member', async () => {
    stubDiagnosticsRequests({});
    render(<IntentConsole {...baseProps} canViewSystemDiagnostics={false} sessionId="member-main" />);
    await waitFor(() => expect(getContextHealth).toHaveBeenCalledWith('member-main'));
    expect(getSubconsciousDebugState).not.toHaveBeenCalled();
    expect(listLlmProviders).not.toHaveBeenCalled();
    expect(getIndexStatus).not.toHaveBeenCalled();
  });

  it('refreshes context health when a compaction ends as skipped', async () => {
    stubDiagnosticsRequests({
      contextHealth: {
        sessionId: 'session-1',
        contextWindowTokens: 1000,
        effectiveWindowTokens: 900,
        usedTokens: 100,
        remainingTokens: 800,
        usageRatio: 0.1,
      },
    });

    const { rerender } = render(
      <IntentConsole
        {...baseProps}
        sessionId="session-1"
        compactionStatus="正在压缩上下文…"
      />,
    );

    await waitFor(() => expect(getContextHealth as jest.Mock).toHaveBeenCalled());
    const before = (getContextHealth as jest.Mock).mock.calls.length;

    rerender(
      <IntentConsole
        {...baseProps}
        sessionId="session-1"
        compactionStatus="未压缩：原上下文已保留"
      />,
    );

    await waitFor(() =>
      expect((getContextHealth as jest.Mock).mock.calls.length).toBeGreaterThan(before),
    );
  });

  it('converts the 0-1 cache ratio without guessing its unit, and labels the window', async () => {
    stubDiagnosticsRequests({
      cacheDiagnostics: {
        sessionId: 'session-1',
        analyzedEventCount: 42,
        averageCacheHitRate: 0.76,
      },
    });

    render(<IntentConsole {...baseProps} sessionId="session-1" />);
    openMore();

    await waitFor(() =>
      expect(screen.getByTestId('summary-cache-hit-rate').textContent).toBe(
        '76',
      ),
    );
    // 窗口口径必须自带出处与样本条数，不允许静默覆盖会话值。
    expect(screen.getByTestId('summary-cache-scope').textContent).toBe(
      'windowed',
    );
    expect(screen.getByTestId('summary-cache-samples').textContent).toBe('42');
  });

  it('scales the ratio unconditionally (100% stays 100, never 1)', async () => {
    stubDiagnosticsRequests({
      cacheDiagnostics: {
        sessionId: 'session-1',
        analyzedEventCount: 7,
        averageCacheHitRate: 1,
      },
    });

    render(<IntentConsole {...baseProps} sessionId="session-1" />);
    openMore();

    await waitFor(() =>
      expect(screen.getByTestId('summary-cache-hit-rate').textContent).toBe(
        '100',
      ),
    );
  });

  it('falls back to the session-wide scope when the windowed report has no rate', async () => {
    stubDiagnosticsRequests({
      cacheDiagnostics: {
        sessionId: 'session-1',
        analyzedEventCount: 0,
        averageCacheHitRate: null,
      },
    });

    render(
      <IntentConsole {...baseProps} sessionId="session-1" cacheHitRate={31} />,
    );
    openMore();

    await waitFor(() =>
      expect(screen.getByTestId('summary-cache-hit-rate').textContent).toBe(
        '31',
      ),
    );
    expect(screen.getByTestId('summary-cache-scope').textContent).toBe(
      'session',
    );
  });

  it('renders unknown — never available — for service probes that are unavailable', async () => {
    stubDiagnosticsRequests({});

    render(<IntentConsole {...baseProps} sessionId="session-1" />);
    openMore();

    await waitFor(() =>
      expect(screen.getByTestId('summary-index').textContent).toBe('unknown'),
    );
    expect(screen.getByTestId('summary-background-memory').textContent).toBe(
      'unknown',
    );
    expect(screen.getByTestId('summary-context-service').textContent).toBe(
      'unknown',
    );
    // 模型服务没有健康端点：请求失败只能是 error（而不是 available）。
    expect(screen.getByTestId('summary-model-service').textContent).toBe(
      'error',
    );
    expect(screen.getByTestId('summary-index').textContent).not.toBe(
      'disabled',
    );
  });

  it('treats 409 context_window_unresolved as an expected unresolved state, not an error', async () => {
    // 全部探针失败；contextHealth 默认就是 409 context_window_unresolved。
    stubDiagnosticsRequests({});

    render(<IntentConsole {...baseProps} sessionId="session-1" />);
    openMore();

    await waitFor(() =>
      expect(screen.getByTestId('summary-context-service').textContent).toBe(
        'unknown',
      ),
    );
    // 已知的暂时不可用不是故障：不进入 error 态（否则会误导用户排查未失败的服务）；
    // 全局 toast 已在 getContextHealth 的 skipErrorHandler 中关闭。
    const ring = screen.getByTestId('context-usage-ring');
    await waitFor(() => expect(ring.dataset.loading).toBe('false'));
    expect(ring.dataset.limit).toBe(String(baseProps.tLimit));
    expect(ring.dataset.error).toBeUndefined();
  });

  it('maps real service data honestly (off index / running memory / usable provider)', async () => {
    stubDiagnosticsRequests({
      contextHealth: { sessionId: 'session-1', state: 'Healthy' },
      indexStatus: { generatedAtUtc: '2026-10-01T05:00:00Z', fullText: { enabled: false } },
      subconscious: { state: 'running' },
      providers: [{ isEnabled: true, hasApiKey: true }],
    });

    render(<IntentConsole {...baseProps} sessionId="session-1" />);
    openMore();

    await waitFor(() =>
      expect(screen.getByTestId('summary-index').textContent).toBe('disabled'),
    );
    expect(screen.getByTestId('summary-background-memory').textContent).toBe(
      'running',
    );
    expect(screen.getByTestId('summary-context-service').textContent).toBe(
      'available',
    );
    expect(screen.getByTestId('summary-model-service').textContent).toBe(
      'available',
    );
  });

  it('forwards this-turn timings and usage to the status details', () => {
    render(
      <IntentConsole
        {...baseProps}
        turnTimings={{ completedMs: 1234, modelMs: null }}
        latestUsage={{ promptTokens: 10, completionTokens: 5 }}
      />,
    );

    openMore();
    expect(screen.getByTestId('summary-completed-ms').textContent).toBe('1234');
    expect(screen.getByTestId('summary-prompt-tokens').textContent).toBe('10');
    expect(screen.getByTestId('summary-completion-tokens').textContent).toBe(
      '5',
    );
  });
});

  it('sends the selected thinking level with a plain text message', async () => {
    const sendWithMetadata = jest.fn(async () => {});
    render(
      <IntentConsole
        {...baseProps}
        workspaceId="default"
        onSendWithMetadata={sendWithMetadata}
      />,
    );

    // 默认是「深入」= high：用户没动手也必须带上，否则服务端默认不可观测。
    fireEvent.change(screen.getByTestId('chat-input'), {
      target: { value: '重构这个模块' },
    });
    fireEvent.click(screen.getByRole('button', { name: '发送' }));

    await waitFor(() => expect(sendWithMetadata).toHaveBeenCalledTimes(1));
    expect(sendWithMetadata).toHaveBeenCalledWith('重构这个模块', {
      reasoningEffort: 'high',
    });

    // 切到「极致」= max：报文必须跟着变，否则界面只是装饰。
    openMore();
    fireEvent.click(screen.getByLabelText('执行偏好：深入'));
    fireEvent.click(await screen.findByText('极致'));

    fireEvent.change(screen.getByTestId('chat-input'), {
      target: { value: '再深入一点' },
    });
    fireEvent.click(screen.getByRole('button', { name: '发送' }));

    await waitFor(() => expect(sendWithMetadata).toHaveBeenCalledTimes(2));
    expect(sendWithMetadata).toHaveBeenLastCalledWith('再深入一点', {
      reasoningEffort: 'max',
    });
  });

  // 回归：没有 onSendWithMetadata 的宿主（旧调用点 / 内嵌面板）走 onSend 兜底，
  // 之前这个兜底只传文本，导致「界面显示极致、实际发 high」且无处可查。
  it('keeps the selected thinking level on the onSend fallback path', async () => {
    const send = jest.fn();
    render(
      <IntentConsole {...baseProps} workspaceId="default" onSend={send} />,
    );

    openMore();
    fireEvent.click(screen.getByLabelText('执行偏好：深入'));
    fireEvent.click(await screen.findByText('极致'));

    fireEvent.change(screen.getByTestId('chat-input'), {
      target: { value: '兜底也要带档位' },
    });
    fireEvent.click(screen.getByRole('button', { name: '发送' }));

    await waitFor(() => expect(send).toHaveBeenCalledTimes(1));
    expect(send).toHaveBeenCalledWith('兜底也要带档位', {
      reasoningEffort: 'max',
    });
  });
