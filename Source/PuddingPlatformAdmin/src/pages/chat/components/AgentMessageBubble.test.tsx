import { fireEvent, render, screen } from '@testing-library/react';
import * as React from 'react';
import AgentMessageBubble from './AgentMessageBubble';
import { VoiceAutoplayContext } from './richblocks/VoiceAutoplayContext';

const mockUseTypewriterStreaming = jest.fn();
const mockMessageActions = jest.fn((_props: Record<string, unknown>) => (
  <div data-testid="message-actions" />
));
const mockMessageItem = jest.fn((props: Record<string, unknown>) => (
  <VoiceAutoplayContext.Consumer>
    {(policy) => (
      <div
        data-testid="message-item"
        data-voice-autoplay={String(policy?.allowAutoPlay ?? 'unscoped')}
        data-markdown={String(props.markdownText ?? '')}
        data-stable={String(props.stableMarkdown ?? '')}
        data-live={String(props.liveText ?? '')}
        data-visible={String(props.visibleLiveText ?? '')}
      />
    )}
  </VoiceAutoplayContext.Consumer>
));
const mockModelRetryRow = jest.fn((props: Record<string, unknown>) => (
  <div
    data-testid="model-retry-row"
    data-has-items={String(
      Boolean((props.items as Array<unknown> | undefined)?.length),
    )}
  />
));

// Keep the diagnostic panel's transport out of the Umi app bootstrap and its global palette.
jest.mock('@/services/platform/api', () => ({ getTurnErrorDiagnostic: jest.fn() }));

jest.mock('antd', () => {
  return {
    unstableSetRender: jest.fn(),
    Button: ({icon, ...props}: any) => <button {...props}>{icon}</button>,
    Popover: ({open, onOpenChange, content, children}: any) => (
      <>{jest.requireActual("react").cloneElement(children,{onClick:()=>onOpenChange(!open)})}{open && content}</>
    ),
    Segmented: ({ options, value, onChange }: any) => (
      <div data-testid="antd-segmented" data-value={String(value)}>
        {(options ?? []).map((option: any) => (
          <button
            key={option.value}
            type="button"
            onClick={() => onChange?.(option.value)}
          >
            {option.label}
          </button>
        ))}
      </div>
    ),
    Tooltip: ({ children, title, ...props }: any) => (
      <span
        data-testid="antd-tooltip"
        data-title={typeof title === 'string' ? title : ''}
        data-placement={props.placement ?? ''}
      >
        {children}
      </span>
    ),
  };
});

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
      cx: (...values: Array<string | false | undefined>) =>
        values.filter(Boolean).join(' '),
    }),
  };
});

jest.mock('../styles/reasoning.styles', () => {
  const styles = new Proxy(
    {},
    {
      get: (_target, prop) => String(prop),
    },
  );
  return {
    useReasoningStyles: () => ({
      styles,
      cx: (...values: Array<string | false | undefined>) =>
        values.filter(Boolean).join(' '),
    }),
  };
});

jest.mock('../styles/agent.styles', () => {
  const styles = new Proxy(
    {},
    {
      get: (_target, prop) => String(prop),
    },
  );
  return {
    useAgentStyles: () => ({ styles }),
  };
});

jest.mock('../styles/waiting.styles', () => {
  const styles = new Proxy(
    {},
    {
      get: (_target, prop) => String(prop),
    },
  );
  return {
    useWaitingStyles: () => ({ styles }),
  };
});

jest.mock('../styles/execution-flow.styles', () => {
  const styles = new Proxy(
    {},
    {
      get: (_target, prop) => String(prop),
    },
  );
  return {
    useExecutionFlowStyles: () => ({
      styles,
      cx: (...values: Array<string | false | undefined>) =>
        values.filter(Boolean).join(' '),
    }),
  };
});

jest.mock('../styles/toolcall.styles', () => {
  const styles = new Proxy(
    {},
    {
      get: (_target, prop) => String(prop),
    },
  );
  return {
    useToolCallStyles: () => ({
      styles,
      cx: (...v: unknown[]) => v.filter(Boolean).join(' '),
    }),
  };
});

jest.mock('../hooks/useTypewriterStreaming', () => ({
  useTypewriterStreaming: (...args: unknown[]) =>
    mockUseTypewriterStreaming(...args),
}));

jest.mock('../hooks/useTtsPlayer', () => ({
  useTtsPlayer: () => ({
    speak: jest.fn(),
    playing: false,
    loading: false,
  }),
}));

jest.mock('../client/agentChatApi', () => ({
  getAgentMessageProcessItems: jest.fn(),
}));

jest.mock('./AgentAvatar', () => () => <div data-testid="agent-avatar" />);
jest.mock('./StateDot', () => (props: { state: string; size?: number }) => (
  <span data-testid="state-dot" data-state={props.state} aria-hidden="true" />
));
jest.mock(
  './MessageActions',
  () => (props: Record<string, unknown>) => mockMessageActions(props),
);
jest.mock(
  './MessageItem',
  () => (props: Record<string, unknown>) => mockMessageItem(props),
);
// P1-2: ModelRetryRow 使用真实 antd-style createStyles，依赖 antd theme context；
// 本文件 mock 了 'antd'，因此需轻量 stub（真实条件渲染由 ModelRetryRow.test.tsx 覆盖）。
jest.mock(
  './ModelRetryRow',
  () => (props: Record<string, unknown>) => mockModelRetryRow(props),
);
jest.mock('./SessionBenchmarkDrawer', () => () => (
  <div data-testid="session-benchmark-drawer" />
));

const baseProps = {
  id: 'assistant-1',
  status: 'streaming',
  createdAt: Date.now(),
  agentName: 'Pudding',
  isStreaming: true,
  formatTime: () => '刚刚',
};

describe('AgentMessageBubble streaming presentation', () => {
  beforeEach(() => {
    mockUseTypewriterStreaming.mockReset();
    mockMessageItem.mockClear();
    mockMessageActions.mockClear();
    mockModelRetryRow.mockClear();
    mockUseTypewriterStreaming.mockReturnValue({
      stableMarkdown: '',
      liveText: '',
      visibleLiveText: '',
      visibleStartOffset: 0,
      isTyping: false,
      isSettling: false,
    });
  });

  it.each([true, false])('触屏更多操作传递原回复与回合，连续消息 %p', (grouped) => {
    const menu = jest.fn();
    render(<AgentMessageBubble {...baseProps} content="回复内容" status="success"
      isStreaming={false} turnId="turn-a" groupedWithPrevious={grouped} onContextMenu={menu} />);
    fireEvent.click(screen.getByRole('button', { name: '更多回复操作' }));
    expect(menu).toHaveBeenCalledWith(expect.anything(), 'turn-a', 'assistant', '回复内容');
  });

  it('历史回复默认禁止 voice 自动朗读', () => {
    render(<AgentMessageBubble {...baseProps} content="历史回复" status="success" isStreaming={false} />);
    expect(screen.getByTestId('message-item').getAttribute('data-voice-autoplay')).toBe('false');
  });

  it('新回复只在生成完成后开放自动朗读，切换消息身份后关闭', () => {
    const view = render(<AgentMessageBubble {...baseProps} content="正在生成" />);
    expect(screen.getByTestId('message-item').getAttribute('data-voice-autoplay')).toBe('false');
    view.rerender(<AgentMessageBubble {...baseProps} content="完整回复" status="success" isStreaming={false} />);
    expect(screen.getByTestId('message-item').getAttribute('data-voice-autoplay')).toBe('true');
    view.rerender(<AgentMessageBubble {...baseProps} id="older-message" content="历史回复" status="success" isStreaming={false} />);
    expect(screen.getByTestId('message-item').getAttribute('data-voice-autoplay')).toBe('false');
  });

  it.each(['user', 'agent'] as const)('引用的 %s 消息不继承新回复的自动朗读权限', (sourceKind) => {
    const props = { ...baseProps, content: '当前回复', quotedMessage: { sourceKind, sourceId: 'old', sourceName: '旧消息', content: '引用内容', createdAt: 1 } };
    const view = render(<AgentMessageBubble {...props} />);
    view.rerender(<AgentMessageBubble {...props} status="success" isStreaming={false} />);
    const items = screen.getAllByTestId('message-item');
    expect(items.find((item) => item.getAttribute('data-markdown') === '引用内容')?.getAttribute('data-voice-autoplay')).toBe('false');
    expect(items.find((item) => item.getAttribute('data-markdown') === '当前回复')?.getAttribute('data-voice-autoplay')).toBe('true');
  });

  it('does not instantiate message actions until the row is interacted with', () => {
    const { container } = render(
      <AgentMessageBubble
        {...baseProps}
        content="已经完成。"
        isStreaming={false}
        status="success"
      />,
    );

    expect(mockMessageActions).not.toHaveBeenCalled();

    fireEvent.mouseEnter(container.firstElementChild as HTMLElement);
    expect(mockMessageActions).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole('button', { name: '更多消息操作' }));
    expect(mockMessageActions).toHaveBeenLastCalledWith(expect.objectContaining({ visible: true }));
  });

  it('shows a sanitized reasoning summary alongside the main-agent activity before the first answer token', () => {
    const { container } = render(
      <AgentMessageBubble
        {...baseProps}
        content=""
        processItems={[
          {
            id: 'thinking-1',
            type: 'thinking',
            text: '用户问的是商用密码应用安全性评估。undefinedundefined',
            timestamp: 1,
            collapsed: true,
          },
        ]}
      />,
    );

    expect(screen.queryByTestId('message-item')).toBeNull();
    expect(screen.getByText('思考')).toBeTruthy();
    expect(screen.getByText('用户问的是商用密码应用安全性评估。')).toBeTruthy();
    expect(screen.queryByText(/undefined/)).toBeNull();
    // 职责边界：思维链「行式披露」（最新行 + 展开全部）已由 execution-flow 的 ReasoningDisclosureRow
    // 拥有（其测试 ReasoningDisclosureRow.test.tsx 已覆盖）；气泡自身不渲染该行。
    expect(screen.queryByTestId('reasoning-disclosure-row')).toBeNull();
    expect(container.querySelector('.agentActiveOutputSurface')).toBeNull();
  });

  // 『最新推理行可见 + 展开完整推理轨迹』两例已随职责迁移移除 ——
  // 该行为现由 execution-flow 的 ReasoningDisclosureRow 拥有，覆盖见 ReasoningDisclosureRow.test.tsx
  // （running 显示最新非空行且不显示早期行；展开态含全部行；空 payload 不渲染）。


  it('keeps the latest reasoning summary visible when a tool call starts', () => {
    render(
      <AgentMessageBubble
        {...baseProps}
        status="executing"
        isStreaming={false}
        content=""
        processItems={[
          {
            id: 'thinking-1',
            type: 'thinking',
            text: '需要先查看项目结构。',
            timestamp: 1,
            collapsed: true,
          },
          {
            id: 'tool-1',
            toolCallId: 'call-1',
            type: 'tool_call',
            name: 'list_dir',
            status: 'tool_call',
            arguments: '.',
            timestamp: 2,
            collapsed: false,
          },
        ]}
      />,
    );

    expect(
      screen.getByTestId('toolcall-row').getAttribute('data-toolname'),
    ).toBe('浏览目录');
    expect(screen.getByText('思考')).toBeTruthy();
    expect(screen.getByText('需要先查看项目结构。')).toBeTruthy();
    expect(screen.queryByText('正在调用工具：浏览目录')).toBeNull();
  });

  it('keeps the reasoning preview when older tool activity predates the latest thinking', () => {
    render(
      <AgentMessageBubble
        {...baseProps}
        status="executing"
        isStreaming={false}
        content=""
        processItems={[
          {
            id: 'tool-1',
            toolCallId: 'call-1',
            type: 'tool_call',
            name: 'list_dir',
            status: 'tool_call',
            arguments: '.',
            timestamp: 1,
            collapsed: false,
          },
          {
            id: 'thinking-1',
            type: 'thinking',
            text: '目录结构已明确，开始分析。',
            timestamp: 2,
            collapsed: true,
          },
        ]}
      />,
    );

    expect(screen.getByText('思考')).toBeTruthy();
    expect(screen.getByText('目录结构已明确，开始分析。')).toBeTruthy();
    expect(screen.queryByText('正在调用工具：浏览目录')).toBeNull();
  });

  it('suppresses duplicate waiting chips when the answer is already readable', () => {
    render(<AgentMessageBubble {...baseProps} status="thinking" content="已收到" />);
    expect(screen.queryByText('准备回复')).toBeNull();
  });

  it('renders measured turn latency alongside usage and omits inline actions', () => {
    render(<AgentMessageBubble {...baseProps} status="success" content="完成" providerTtftMs={340}
      usage={{ promptTokens: 13, completionTokens: 9 }} />);
    expect(screen.getByText(/首个 Token 340 ms/)).toBeTruthy();
    expect(screen.getByText(/22 tokens/)).toBeTruthy();
    expect(screen.queryByTestId('message-actions')).toBeNull();
  });

  it('shows the thinking placeholder before metadata marks the answer as streaming', () => {
    const { container } = render(
      <AgentMessageBubble
        {...baseProps}
        status="thinking"
        isStreaming={false}
        content=""
      />,
    );

    expect(screen.queryByTestId('message-item')).toBeNull();
    expect(screen.getByText('准备回复')).toBeTruthy();
    // P1-3 降噪：阶段文案折叠进 tooltip、轨道/开发者 hint 不再直出主行；
    // 容器仍保留气泡壳类（agentBubbleNew.agentBubbleStreaming），单行布局走 waiting.styles。
    expect(screen.queryByText('正在请求模型')).toBeNull();
    expect(screen.queryByText('等待首个可见事件')).toBeNull();
    expect(screen.queryByText(/这是主代理的等待占位/)).toBeNull();
    // CU-05：WaitingBubble 收敛为 TurnStatus（唯一 L0 状态行，单 aria-live）
    expect(screen.getByTestId('turn-status')).toBeTruthy();
    expect(container.querySelector('.turnStatusRow')).toBeTruthy();
    expect(screen.queryByTestId('reasoning-disclosure-row')).toBeNull();
  });

  it('shows accepted turns as queued, then starts the processing clock at turn.started', () => {
    jest.useFakeTimers();
    const now = Date.parse('2026-09-30T00:10:00Z');
    jest.setSystemTime(now);
    try {
      const projection = {
        nodes: [], lifecycle: 'accepted' as const,
        stats: { totalEvents: 1, projectedEvents: 1, duplicateEvents: 0, ignoredAfterTerminal: 0, protocolErrors: 0 },
        protocolErrors: [],
      };
      const props = { ...baseProps, status: 'thinking', content: '', createdAt: now - 600_000 };
      const { rerender } = render(<AgentMessageBubble {...props} executionFlowProjection={projection} />);
      expect(screen.getByText('排队中')).toBeTruthy();
      expect(screen.getByTestId('turn-elapsed-label').textContent).toBe('已等待 10m');
      rerender(<AgentMessageBubble {...props} executionFlowProjection={{ ...projection, lifecycle: 'started', startedAt: now - 20_000 }} />);
      expect(screen.getByText('正在连接模型')).toBeTruthy();
      expect(screen.getByTestId('turn-elapsed-label').textContent).toBe('已处理 20s');
    } finally {
      jest.useRealTimers();
    }
  });

  it('keeps the server elapsed time after the bubble remounts', () => {
    jest.useFakeTimers();
    jest.setSystemTime(new Date('2026-07-24T12:10:00.000Z'));
    try {
      render(
        <AgentMessageBubble
          {...baseProps}
          createdAt={new Date('2026-07-24T12:00:00.000Z').getTime()}
          status="thinking"
          isStreaming={false}
          content=""
        />,
      );

      expect(screen.getAllByText('已等待 10m')).toHaveLength(1);
      expect(screen.getByText('准备回复')).toBeTruthy();
      expect(screen.queryByRole('button', { name: '更多消息操作' })).toBeNull();
      expect(screen.queryByText('模型正在进行复杂推理')).toBeNull();
      expect(screen.queryByText('深入分析')).toBeNull();
    } finally {
      jest.useRealTimers();
    }
  });

  it('shows the current tool interaction as the default visible activity', () => {
    const { container } = render(
      <AgentMessageBubble
        {...baseProps}
        status="executing"
        isStreaming={false}
        content=""
        processItems={[
          {
            id: 'tool-1',
            toolCallId: 'call-shell',
            type: 'tool_call',
            name: 'shell',
            status: 'tool_call',
            arguments: 'dotnet build Source/PuddingAgent/PuddingAgent.csproj',
            timestamp: Date.now() - 1200,
            collapsed: false,
          },
        ]}
      />,
    );

    expect(screen.queryByTestId('message-item')).toBeNull();
    expect(screen.getByTestId('toolcall-row').getAttribute('data-status')).toBe(
      'running',
    );
    expect(screen.getByText('shell')).toBeTruthy();
    // AgentTurnCard 重构：尾部组展开，但运行中工具详情保持折叠；行状态点与
    // 扫光已经表达“正在执行”，避免长 IN 自动撑开卡片。
    expect(
      screen.getAllByText('dotnet build Source/PuddingAgent/PuddingAgent.csproj'),
    ).toHaveLength(1);
    expect(screen.queryByTestId('toolcall-in')).toBeNull();
    fireEvent.click(screen.getByTestId('toolcall-row'));
    expect(screen.getByTestId('toolcall-in')).toBeTruthy();
    expect(container.querySelector('.agentActiveOutputSurface')).toBeNull();
  });

  it('shows a bounded parent delegation summary without duplicating child internals', () => {
    render(
      <AgentMessageBubble
        {...baseProps}
        status="executing"
        isStreaming={false}
        content=""
        parentDelegationActivity={{
          activeCount: 2,
          label: 'reviewer',
          startedAt: Date.now() - 2_000,
          updatedAt: Date.now() - 200,
        }}
        processItems={[
          {
            id: 'thinking-after-delegation',
            type: 'thinking',
            text: '主代理继续整理已返回的信息。',
            timestamp: Date.now() - 100,
            collapsed: true,
          },
        ]}
      />,
    );

    // 行为链升级：委派等待态由 TurnStatus delegating 阶段承载，
    // CurrentActivityPanel 委派大卡退役（不再三处重复）。
    expect(screen.getByText('正在等待子智能体')).toBeTruthy();
    expect(screen.queryByText('正在调用 2 个子智能体')).toBeNull();
    expect(screen.getByText('思考')).toBeTruthy();
    expect(screen.getByText('主代理继续整理已返回的信息。')).toBeTruthy();
    expect(
      screen.queryByText('主智能体正在等待子智能体回复，可在右侧查看进度。'),
    ).toBeNull();
        expect(document.body.textContent).not.toContain('子智能体任务详情');
    // CU-10：MessageProcessSummary 已退出主生产路径 → 不再渲染「查看过程」折叠摘要入口。
    expect(screen.queryByText('查看过程')).toBeNull();
    expect(
      screen.queryByText(/主代理过程可在当前消息的“查看过程”中展开/),
    ).toBeNull();
  });

  it('does not show delegation waiting state when the activity turnId does not match this bubble (571fb2fa)', () => {
    render(
      <AgentMessageBubble
        {...baseProps}
        turnId="turn-a"
        status="executing"
        isStreaming={false}
        content=""
        parentDelegationActivity={{
          activeCount: 1,
          label: 'reviewer',
          turnId: 'turn-b',
          startedAt: Date.now() - 2_000,
          updatedAt: Date.now() - 200,
        }}
      />,
    );

    // 归属校验：等待卡片必须精确绑定当前父 Turn，turnId 不匹配不显示（防串台）。
    expect(screen.queryByText('正在等待子智能体')).toBeNull();
    expect(screen.queryByText('正在调用子智能体')).toBeNull();
  });

  it('does not show delegation waiting state when the parent turn is not active (571fb2fa)', () => {
    render(
      <AgentMessageBubble
        {...baseProps}
        turnId="turn-a"
        status="success"
        isStreaming={false}
        content="完成。"
        parentDelegationActivity={{
          activeCount: 1,
          label: 'reviewer',
          turnId: 'turn-a',
          startedAt: Date.now() - 2_000,
          updatedAt: Date.now() - 200,
        }}
      />,
    );

    // 父 Turn 已封口（success）→ 不再显示等待卡片。
    expect(screen.queryByText('正在等待子智能体')).toBeNull();
    expect(screen.queryByText('正在调用子智能体')).toBeNull();
  });

  it('summarizes JSON tool arguments instead of showing raw JSON in the default activity panel', () => {
    const rawArguments = JSON.stringify({
      task: '对 PuddingAgent 项目进行代码 QA，重点检查注释是否完成。',
      perspective: 'reviewer',
    });

    render(
      <AgentMessageBubble
        {...baseProps}
        status="executing"
        isStreaming={false}
        content=""
        processItems={[
          {
            id: 'tool-1',
            toolCallId: 'call-subagent',
            type: 'tool_call',
            name: 'spawn_sub_agent',
            status: 'tool_call',
            arguments: rawArguments,
            timestamp: Date.now() - 1200,
            collapsed: false,
          },
        ]}
      />,
    );

    expect(screen.getByText('指派助手')).toBeTruthy();
    // 行摘要仍是 presenter 摘要（不带原始 JSON 字段名）；IN 详情只在用户
    // 显式展开后展示，两者职责分离。
    expect(screen.getByTestId('toolcall-summary').textContent).toContain(
      '对 PuddingAgent 项目进行代码 QA，重点检查注释是否完成。',
    );
    expect(screen.getByTestId('toolcall-summary').textContent).not.toContain(
      '"perspective"',
    );
    expect(screen.queryByTestId('toolcall-in')).toBeNull();
    fireEvent.click(screen.getByTestId('toolcall-row'));
    expect(screen.getByTestId('toolcall-in')).toBeTruthy();
    expect(
      screen.queryByTestId('antd-tooltip')?.getAttribute('data-title') ?? '',
    ).not.toContain(rawArguments);
  });

  it('does not show raw JSON tool parameters in a hover tooltip for summarized argument rows', () => {
    const rawArguments = '{"symbol_name":"file_patch"}';

    render(
      <AgentMessageBubble
        {...baseProps}
        status="executing"
        isStreaming={false}
        content=""
        processItems={[
          {
            id: 'tool-1',
            toolCallId: 'call-code-summary',
            type: 'tool_call',
            name: 'code_summary',
            status: 'tool_call',
            arguments: rawArguments,
            timestamp: Date.now() - 1200,
            collapsed: false,
          },
        ]}
      />,
    );

    expect(screen.getByText('参数已记录')).toBeTruthy();
    expect(
      screen.queryByTestId('antd-tooltip')?.getAttribute('data-title') ?? '',
    ).not.toContain(rawArguments);
  });

  it('shows a tail preview for long tool output and keeps the full output out of the default panel', () => {
    render(
      <AgentMessageBubble
        {...baseProps}
        status="executing"
        isStreaming={false}
        content=""
        processItems={[
          {
            id: 'tool-call-1',
            toolCallId: 'call-shell',
            type: 'tool_call',
            name: 'shell',
            status: 'tool_call',
            arguments: 'git diff --stat',
            timestamp: Date.now() - 2200,
            collapsed: false,
          },
          {
            id: 'tool-result-1',
            toolCallId: 'call-shell',
            type: 'tool_result',
            name: 'shell',
            status: 'success',
            output: [
              'line 1',
              'line 2',
              'line 3',
              'line 4',
              'line 5',
              'line 6',
            ].join('\n'),
            exitCode: 0,
            timestamp: Date.now() - 1200,
            collapsed: false,
          },
        ]}
      />,
    );

    const shellRow = screen.getByTestId('toolcall-row');
    expect(shellRow.getAttribute('data-status')).toBe('done');
    expect(screen.queryByText('工具调用完成：shell')).toBeNull();
    expect(document.body.textContent).not.toContain('正在处理结果');
    expect(document.body.textContent).not.toContain('已运行');
    expect(document.body.textContent).not.toContain('line 1');
    fireEvent.click(shellRow);
    const output = screen.getByTestId('toolcall-out');
    expect(output.textContent).toContain('line 1');
    expect(output.textContent).toContain('line 6');
  });

  it('does not show an old successful tool result as still running when the assistant status is stale', () => {
    const { container } = render(
      <AgentMessageBubble
        {...baseProps}
        status="executing"
        isStreaming={false}
        content="Now let me execute the self-improvement scan."
        processItems={[
          {
            id: 'tool-call-1',
            toolCallId: 'call-terminal',
            type: 'tool_call',
            name: 'terminal_execute',
            status: 'tool_call',
            arguments: 'dotnet test --no-build --verbosity quiet 2>&1',
            timestamp: Date.now() - 231 * 60 * 1000,
            collapsed: false,
          },
          {
            id: 'tool-result-1',
            toolCallId: 'call-terminal',
            type: 'tool_result',
            name: 'terminal_execute',
            output: 'bbc6acfb1bca',
            exitCode: 0,
            timestamp: Date.now() - 231 * 60 * 1000 + 20,
            collapsed: false,
          },
        ]}
      />,
    );

    const terminalRow = screen.getByTestId('toolcall-row');
    expect(terminalRow.getAttribute('data-status')).toBe('done');
    expect(screen.queryByText('工具调用完成：terminal_execute')).toBeNull();
    expect(document.body.textContent).toContain('bbc6acfb1bca');
    expect(document.body.textContent).not.toContain('正在处理结果');
    expect(document.body.textContent).not.toContain('已运行 231 分');
    expect(container.querySelector('.agentActiveOutputSurface')).toBeNull();
  });

  it('uses typewriter slices for streaming answers while keeping the reasoning row visible', () => {
    mockUseTypewriterStreaming.mockReturnValue({
      stableMarkdown: '稳定段落',
      liveText: '尾段完整文本',
      visibleLiveText: '尾段',
      visibleStartOffset: 0,
      isTyping: true,
      isSettling: false,
    });

    render(
      <AgentMessageBubble
        {...baseProps}
        content="完整回答"
        processItems={[
          {
            id: 'thinking-1',
            type: 'thinking',
            text: '用户问的是商用密码应用安全性评估。',
            timestamp: 1,
            collapsed: true,
          },
        ]}
      />,
    );

    const item = screen.getByTestId('message-item');
    expect(item.getAttribute('data-markdown')).toBe('完整回答');
    expect(item.getAttribute('data-stable')).toBe('稳定段落');
    expect(item.getAttribute('data-live')).toBe('尾段完整文本');
    expect(item.getAttribute('data-visible')).toBe('尾段');
    expect(mockUseTypewriterStreaming).toHaveBeenCalledWith(
      expect.objectContaining({
        isStreaming: true,
        text: '完整回答',
      }),
    );
    expect(screen.queryByText(/已思考/)).toBeNull();
    expect(screen.queryByText('查看过程')).toBeNull();
    // CU-10：MessageProcessSummary 退出主路径后，typewriter 流式期间过程摘要不再渲染，
    // 但推理摘要行（ReasoningDisclosureRow）保持可见。
    expect(screen.getByText('思考')).toBeTruthy();
  });

  it('marks the answer bubble as an active output surface while it is streaming', () => {
    mockUseTypewriterStreaming.mockReturnValue({
      stableMarkdown: '',
      liveText: '正在输出',
      visibleLiveText: '正在',
      visibleStartOffset: 0,
      isTyping: true,
      isSettling: false,
    });

    const { container } = render(
      <AgentMessageBubble
        {...baseProps}
        status="streaming"
        isStreaming
        content="正在输出"
      />,
    );

    expect(screen.getByTestId('message-item')).toBeTruthy();
    expect(
      container.querySelector(
        '.agentBubbleNew.agentBubbleEntrance.agentActiveOutputSurface',
      ),
    ).toBeTruthy();
  });

  it('does not replay the entrance animation for historical answers', () => {
    const { container } = render(
      <AgentMessageBubble
        {...baseProps}
        createdAt={Date.now() - 60_000}
        status="success"
        isStreaming={false}
        content="已经稳定展示的历史回答"
      />,
    );

    const bubble = container.querySelector('.agentBubbleNew');
    expect(bubble).toBeTruthy();
    expect(bubble?.classList.contains('agentBubbleEntrance')).toBe(false);
  });

  it('does not replay completion particles for historical answers on mount', () => {
    render(
      <AgentMessageBubble
        {...baseProps}
        status="success"
        isStreaming={false}
        content="已经完成的历史回答"
      />,
    );

    expect(screen.queryByTestId('answer-completion-particles')).toBeNull();
  });

  it('shows completion particles when a streaming answer finishes', () => {
    jest.useFakeTimers();
    try {
      const { rerender } = render(
        <AgentMessageBubble
          {...baseProps}
          status="streaming"
          isStreaming
          content="正在输出"
        />,
      );

      expect(screen.queryByTestId('answer-completion-particles')).toBeNull();

      rerender(
        <AgentMessageBubble
          {...baseProps}
          status="success"
          isStreaming={false}
          content="输出完成"
        />,
      );

      expect(
        screen.getByTestId('answer-completion-particles').children,
      ).toHaveLength(6);
      React.act(() => {
        jest.advanceTimersByTime(1_000);
      });
      expect(screen.queryByTestId('answer-completion-particles')).toBeNull();
    } finally {
      jest.useRealTimers();
    }
  });

  it('does not show completion particles when an answer enters an error state', () => {
    const { rerender } = render(
      <AgentMessageBubble
        {...baseProps}
        status="success"
        isStreaming={false}
        content=""
      />,
    );

    rerender(
      <AgentMessageBubble
        {...baseProps}
        status="error"
        isStreaming={false}
        content="输出失败"
      />,
    );

    expect(screen.queryByTestId('answer-completion-particles')).toBeNull();
  });

  it('passes browser voice output to assistant message actions after answer content is available', () => {
    const { container } = render(
      <AgentMessageBubble
        {...baseProps}
        status="success"
        isStreaming={false}
        content="整理今天的会议记录。"
      />,
    );
    fireEvent.click(screen.getByRole('button', { name: '更多消息操作' }));

    expect(mockMessageActions).toHaveBeenCalledWith(
      expect.objectContaining({
        content: '整理今天的会议记录。',
        voiceOutputAdapter: expect.objectContaining({
          isSupported: expect.any(Function),
          speak: expect.any(Function),
        }),
      }),
    );
    expect(mockUseTypewriterStreaming).not.toHaveBeenCalled();
  });
});

describe('AgentMessageBubble error summary row (P0-1)', () => {
  it('keeps a failed response code out of the answer and exposes the recovery link', () => {
    const { container } = render(<AgentMessageBubble {...baseProps} status="error"
      isStreaming={false} content="quota_exceeded" />);
    expect(screen.getByRole('link', { name: '查看模型额度' }).getAttribute('href')).toBe('/admin/llm-resource-pool');
    const details = screen.getByText('quota_exceeded').closest('details')!;
    expect(details.open).toBe(false);
    details.remove();
    expect(container.textContent).not.toContain('quota_exceeded');
  });

  it('shows the submission error even when no answer or process event exists', () => {
    render(<AgentMessageBubble {...baseProps} status="error" isStreaming={false}
      content="" executionError="会话事件游标准备失败，消息未发送，请重试。" />);
    expect(screen.getByTestId('agent-error-summary-text').textContent).toBe(
      '会话事件游标准备失败，消息未发送，请重试。',
    );
  });

  it('renders StateDot(error) + title + summarized message for error status', () => {
    render(
      <AgentMessageBubble
        {...baseProps}
        status="error"
        isStreaming={false}
        content='{"message":"模型超时，已自动重试","code":429}'
        onRerun={jest.fn()}
      />,
    );

    const dot = screen.getByTestId('state-dot');
    expect(dot.getAttribute('data-state')).toBe('error');
    expect(screen.getByText('本轮运行失败')).toBeTruthy();
    const summaryText = screen.getByTestId('agent-error-summary-text');
    expect(summaryText.textContent).toBe('模型超时，已自动重试');
    expect(summaryText.getAttribute('title')).toBe(
      '模型超时，已自动重试',
    );
    expect(screen.getByRole('button', { name: '重试' })).toBeTruthy();
  });

  it('renders warning state + 已取消 title for cancelled status', () => {
    render(
      <AgentMessageBubble
        {...baseProps}
        status="cancelled"
        isStreaming={false}
        content="用户取消"
        onRerun={jest.fn()}
      />,
    );

    expect(screen.getByTestId('state-dot').getAttribute('data-state')).toBe(
      'warning',
    );
    expect(screen.getByText('已取消')).toBeTruthy();
    expect(screen.getByTestId('agent-error-summary-text').textContent).toBe(
      '用户取消',
    );
  });

  it('prefers the failed timeline item message over answer content', () => {
    render(
      <AgentMessageBubble
        {...baseProps}
        status="error"
        isStreaming={false}
        content="部分输出"
        processItems={[
          {
            id: 'tool-1',
            type: 'tool_result',
            status: 'error',
            message: '命令执行失败：exit 1',
            timestamp: 1,
            collapsed: false,
          },
        ]}
      />,
    );

    expect(screen.getByTestId('agent-error-summary-text').textContent).toBe(
      '命令执行失败：exit 1',
    );
  });

  it('keeps dot + title when no error text is available', () => {
    render(
      <AgentMessageBubble
        {...baseProps}
        status="error"
        isStreaming={false}
        content=""
      />,
    );

    expect(screen.getByTestId('state-dot').getAttribute('data-state')).toBe(
      'error',
    );
    expect(screen.getByText('本轮运行失败')).toBeTruthy();
    expect(screen.queryByTestId('agent-error-summary-text')).toBeNull();
  });

  it('truncates a long plain-text error to 80 chars with an ellipsis', () => {
    const longError = 'e'.repeat(120);
    render(
      <AgentMessageBubble
        {...baseProps}
        status="error"
        isStreaming={false}
        content={longError}
      />,
    );

    expect(screen.getByTestId('agent-error-summary-text').textContent).toBe(
      `${'e'.repeat(80)}…`,
    );
  });
});

describe('AgentMessageBubble model retry row hook (P1-2)', () => {
  beforeEach(() => {
    mockModelRetryRow.mockClear();
  });

  it('passes processItems to ModelRetryRow when the message carries retry entries', () => {
    render(
      <AgentMessageBubble
        {...baseProps}
        status="executing"
        isStreaming={false}
        content=""
        processItems={[
          {
            id: 'retry-1',
            type: 'subconscious_step',
            text: 'LLM call retry 2/3.',
            message: 'connection reset',
            timestamp: 1,
            collapsed: false,
          },
        ]}
      />,
    );

    expect(mockModelRetryRow).toHaveBeenCalledWith(
      expect.objectContaining({
        active: true,
        items: expect.arrayContaining([
          expect.objectContaining({ id: 'retry-1' }),
        ]),
      }),
    );
  });

  it('renders the retry row area independent of the error summary row (no error status required)', () => {
    render(
      <AgentMessageBubble
        {...baseProps}
        status="success"
        isStreaming={false}
        content="已完成"
        processItems={[
          {
            id: 'retry-1',
            type: 'subconscious_step',
            text: 'LLM stream retry before first delta 1/3.',
            timestamp: 1,
            collapsed: false,
          },
        ]}
      />,
    );

    expect(mockModelRetryRow).toHaveBeenCalledTimes(1);
    expect(mockModelRetryRow).toHaveBeenCalledWith(
      expect.objectContaining({ active: false }),
    );
    expect(screen.queryByTestId('agent-error-summary-row')).toBeNull();
  });
});

describe('AgentMessageBubble 运行态', () => {
  it('头像旁只显示一次状态，正文下不再追加等待条', () => {
    render(<AgentMessageBubble {...baseProps} content="正在生成回答正文" />);
    expect(screen.getAllByTestId('turn-status')).toHaveLength(1);
    expect(screen.queryByTestId('agent-run-monitor')).toBeNull();
    expect(screen.queryByTestId('turn-stats-line')).toBeNull();
    expect(screen.queryByText('准备回复')).toBeNull();
    expect(screen.getByTestId('message-item')).toBeTruthy();
  });

  it('终态：不渲染 agent-run-monitor，布局与文案不变', () => {
    render(
      <AgentMessageBubble
        {...baseProps}
        content="已完成"
        isStreaming={false}
        status="success"
      />,
    );

    expect(screen.queryByTestId('agent-run-monitor')).toBeNull();
    expect(screen.getByTestId('message-item')).toBeTruthy();
  });
});
