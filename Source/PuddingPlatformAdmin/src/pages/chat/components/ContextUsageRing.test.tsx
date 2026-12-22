import { fireEvent, render, screen, within } from '@testing-library/react';
import * as React from 'react';
import ContextUsageRing from './ContextUsageRing';
import ComposerStatusDetails from './ComposerStatusDetails';
type ContextUsageRingProps = import('./ContextUsageRing').ContextUsageRingProps;

jest.mock('../styles', () => ({ useChatStyles: () => ({ styles: {} }) }));
jest.mock('antd', () => ({
  Popover: ({ children, content, open, onOpenChange }: any) => (
    <>
      <div onClick={() => onOpenChange(!open)}>{children}</div>
      {open && content}
    </>
  ),
  Tooltip: ({ children }: any) => children,
  Button: ({ children, onClick }: any) => (
    <button type="button" onClick={onClick}>
      {children}
    </button>
  ),
  Drawer: ({ children, open, footer }: any) =>
    open ? (
      <section role="dialog">
        {children}
        {footer}
      </section>
    ) : null,
}));

const sample: ContextUsageRingProps = {
  tLimit: 1_000_000,
  tEffective: 935_000,
  tUsed: 125_700,
  tPct: 12.57,
  usageConfidence: 'estimated',
  measuredRawTokens: 125_700,
  measuredPromptTokens: 111_000,
  usageRecordedAt: '2026-12-11T12:00:00Z',
  tUnavailableReason: 'output_reserve_and_safety_margin',
  display: {
    numeratorTokens: 125_700,
    denominatorTokens: 935_000,
    percent: 13.4,
    remainingPercent: 86.6,
    measuredNumeratorTokens: 111_000,
    measuredPercent: 11.9,
    inputUnavailableTokens: 65_000,
    inputUnavailablePercent: 6.5,
    segments: [
      { key: 'systemPrompt', tokens: 17000, percent: 1.8 },
      { key: 'toolDefinitions', tokens: 30000, percent: 3.2 },
      { key: 'reasoning', tokens: 1000, percent: 0.1 },
      { key: 'compactionSummary', tokens: 500, percent: 0.05 },
      { key: 'conversation', tokens: 77000, percent: 8.2 },
      { key: 'toolResults', tokens: 200, percent: 0.02 },
    ],
  },
};

function open(props: ContextUsageRingProps = sample) {
  const view = render(<ContextUsageRing {...props} />);
  const ring = screen.getByTestId('context-usage-ring');
  fireEvent.click(ring);
  return {
    ...view,
    ring,
    panel: within(screen.getByTestId('context-usage-panel')),
  };
}

it('distinguishes current occupancy from compaction progress in the tooltip and panel', () => {
  const status = '正在整理，回复暂缓 · 已完成 12/25 段';
  const { panel, ring } = open({ ...sample, compactionStatus: status });
  expect(ring.getAttribute('aria-label')).toContain('≈13.4%');
  expect(ring.getAttribute('aria-label')).toContain(status);
  expect(panel.getByText(status)).toBeTruthy();
});

it('keeps server usage on the ring, headline, and four compact groups even with a previous measurement', () => {
  const { panel, ring } = open();
  expect(panel.getByText('≈13.4%')).toBeTruthy();
  expect(panel.getByText('125.7K / 935.0K')).toBeTruthy();
  expect(ring.getAttribute('aria-label')).toContain('≈13.4%');
  const arc = Number(
    ring
      .querySelectorAll('circle')[1]
      .getAttribute('stroke-dasharray')
      ?.split(' ')[0],
  );
  expect(arc / (Math.PI * 19.5)).toBeCloseTo(0.134);
  const legend = panel.getByTestId('context-usage-legend');
  expect(legend.children).toHaveLength(4);
  expect(within(legend).getByText('<0.1%')).toBeTruthy();
  const widths = Array.from(
    legend.previousElementSibling?.children ?? [],
    (el) => parseFloat((el as HTMLElement).style.width),
  );
  expect(widths.reduce((a, b) => a + b, 0)).toBeCloseTo(13.37);
  for (const label of [
    '预留输出',
    '可用余量',
    '压缩判定',
    '原始估算',
    '用量采样时间',
  ]) {
    expect(panel.queryByText(label, { exact: false })).toBeNull();
  }
});

it('uses measured input only when the server did not supply display values and updates while open', () => {
  const props = {
    ...sample,
    display: null,
    tBreakdown: {
      systemPrompt: 1000,
      toolDefinitions: 0,
      conversation: 500,
      reasoning: 200,
      compactionSummary: 0,
      toolResults: 0,
    },
  };
  const { panel, rerender } = open(props);
  expect(panel.getByText('11.9%')).toBeTruthy();
  expect(panel.getByText('111.0K / 935.0K')).toBeTruthy();
  expect(panel.getByText('7.0%')).toBeTruthy();
  expect(panel.getByText('4.9%')).toBeTruthy();
  rerender(
    <ContextUsageRing {...sample} usageConfidence="provider_reported" />,
  );
  expect(panel.getByText('13.4%')).toBeTruthy();
});

it('uses the total window for a legacy estimate, and accepts a measured zero', () => {
  const props = {
    ...sample,
    display: null,
    measuredPromptTokens: null,
    tEffective: undefined,
  };
  const { panel, rerender } = open(props);
  expect(panel.getByText('≈12.6%')).toBeTruthy();
  expect(panel.getByText('125.7K / 1000.0K')).toBeTruthy();
  expect(panel.queryByTestId('context-usage-legend')).toBeNull();
  rerender(
    <ContextUsageRing
      {...props}
      tEffective={935000}
      measuredPromptTokens={0}
    />,
  );
  expect(panel.getByText('0.0%')).toBeTruthy();
});

it.each([
  [{ tLimit: 0, tUsed: 0, tPct: 0 }, '暂无用量数据'],
  [{ tLimit: 0, tUsed: 0, tPct: 0, loading: true }, '正在刷新…'],
  [
    { tLimit: 10, tUsed: 0, tPct: 0, tMessageCount: 0 },
    '发送第一条消息后可查看用量',
  ],
  [{ tLimit: 0, tUsed: 0, tPct: 0, error: 'HTTP 500' }, '用量暂时不可用'],
] as const)('explains missing data without a fabricated percentage', (props, label) => {
  expect(open(props).panel.getByText(label)).toBeTruthy();
  expect(screen.queryByTestId('context-usage-window-occupancy')).toBeNull();
});

it.each([
  [undefined, '不可用于输入（来源未知）'],
  ['provider_input_limit', 'Provider 输入上限'],
  ['output_reserve_and_safety_margin', '预留输出 + 安全余量'],
] as const)('moves the sourced capacity, measurement and sampling metadata into developer details', (reason, label) => {
  const more = jest.fn();
  const { panel } = open({
    ...sample,
    tUnavailableReason: reason,
    onOpenDevDetails: more,
    compactionStatus: '正在压缩上下文…',
  });
  fireEvent.click(panel.getByRole('button', { name: '详情' }));
  const drawer = within(screen.getByRole('dialog'));
  expect(screen.queryByTestId('context-usage-panel')).toBeNull();
  for (const text of [
    label,
    '65.0K（占窗口 6.5%）',
    '原始估算',
    '上次请求实测输入',
    '用量采样时间',
    '正在压缩上下文…',
    '剩余空间',
  ]) {
    expect(drawer.getByText(text)).toBeTruthy();
  }
  fireEvent.click(drawer.getByRole('button', { name: '查看运行诊断' }));
  expect(more).toHaveBeenCalledTimes(1);
});

it.each([
  0, 2,
])('keeps runtime diagnostics and subagent controls out of the usage popover (%i running)', (count) => {
  const refresh = jest.fn(),
    manage = jest.fn();
  const runtimeDetails = (
    <ComposerStatusDetails
      summary={{
        status: 'idle',
        statusLabel: '',
        contextService: 'available',
        index: 'unknown',
        backgroundMemory: 'running',
        modelService: 'available',
        cacheHitRate: 85,
      }}
    />
  );
  const { panel, ring } = open({
    ...sample,
    runtimeDetails,
    subAgentsRunning: count,
    onOpenChange: refresh,
    onOpenSubAgents: manage,
  });
  expect(refresh).toHaveBeenCalledWith(true);
  expect(ring.getAttribute('aria-expanded')).toBe('true');
  expect(
    panel.queryByText(/就绪|本轮摘要|缓存命中|服务|记忆整理|子智能体|无运行中/),
  ).toBeNull();
  expect(panel.getAllByRole('button')).toHaveLength(2);
  fireEvent.click(panel.getByRole('button', { name: '详情' }));
  expect(refresh).toHaveBeenLastCalledWith(false);
  const drawer = within(screen.getByRole('dialog'));
  expect(drawer.getByText('85%')).toBeTruthy();
  expect(drawer.getByText('上下文服务')).toBeTruthy();
  expect(drawer.queryByText(/无运行中/)).toBeNull();
  fireEvent.click(
    drawer.getByRole('button', {
      name: count ? /管理子智能体.*2 个运行中/ : '管理子智能体',
    }),
  );
  expect(manage).toHaveBeenCalledTimes(1);
  expect(screen.queryByRole('dialog')).toBeNull();
});

it('retries a failed refresh in place and keeps the error detail out of the popover', () => {
  const retry = jest.fn();
  const { panel, ring } = open({
    ...sample,
    error: 'HTTP 500',
    onRetry: retry,
  });
  expect(panel.queryByText(/HTTP 500/)).toBeNull();
  fireEvent.click(panel.getByRole('button', { name: '重试' }));
  expect(retry).toHaveBeenCalledTimes(1);
  fireEvent.click(panel.getByRole('button', { name: '关闭上下文用量面板' }));
  expect(ring.getAttribute('aria-expanded')).toBe('false');
  expect(screen.queryByRole('dialog')).toBeNull();
});

const cli = {
  driver: 'dsh',
  recordedAt: '2026-12-12T10:00:00Z',
  windowEstimated: false,
};

it('keeps old CLI input and cache visible without a fictitious window', () => {
  const { panel, ring } = open({
    tLimit: 0,
    tUsed: 0,
    tPct: 0,
    cliUsage: { ...cli, inputTokens: 24500, cacheHitRatio: 0.825 },
  });
  expect(panel.getByText('本轮输入')).toBeTruthy();
  expect(panel.getByText('24.5K')).toBeTruthy();
  expect(panel.getByText('82.5%')).toBeTruthy();
  expect(panel.queryByText('暂无用量数据')).toBeNull();
  expect(panel.queryByTestId('context-usage-window-occupancy')).toBeNull();
  expect(ring.getAttribute('aria-label')).toContain('24.5K');
});

it('labels CLI estimates, shows true zero and explains the source only in details', () => {
  const { panel } = open({
    tLimit: 10000,
    tUsed: 1250,
    tPct: 0,
    usageConfidence: 'estimated',
    cliUsage: {
      ...cli,
      driver: 'codex',
      contextUsedTokens: 1250,
      contextWindowTokens: 10000,
      contextSource: 'request',
      inputTokens: 1000,
      outputTokens: 250,
      cacheHitRatio: 0,
    },
  });
  expect(panel.getByText('≈12.5%')).toBeTruthy();
  expect(panel.getByText('上次请求缓存命中')).toBeTruthy();
  expect(panel.getByText('0%')).toBeTruthy();
  expect(panel.queryByText('按最后一次请求估算')).toBeNull();
  fireEvent.click(panel.getByText('详情'));
  const details = within(screen.getByRole('dialog'));
  expect(details.getByText('按最后一次请求估算')).toBeTruthy();
  expect(details.getByText('上次请求输出')).toBeTruthy();
  expect(details.queryByText('预留输出 + 安全余量')).toBeNull();
});

it('distinguishes measured occupancy from unavailable cache', () => {
  const { panel } = open({
    tLimit: 10000,
    tUsed: 800,
    tPct: 0,
    usageConfidence: 'provider_reported',
    cliUsage: {
      ...cli,
      contextUsedTokens: 800,
      contextSource: 'cli',
      cacheHitRatio: null,
    },
  });
  expect(panel.getByText('8.0%')).toBeTruthy();
  expect(panel.getByText('未提供')).toBeTruthy();
  expect(panel.queryByText('0%')).toBeNull();
});

it('shows a visible-text estimate even without a model limit', () => {
  const { panel } = open({
    tLimit: 0,
    tUsed: 42,
    tPct: 0,
    cliUsage: { ...cli, contextUsedTokens: 42, contextSource: 'text' },
  });
  expect(panel.getByText('≈42')).toBeTruthy();
  expect(panel.queryByText(/%/)).toBeNull();
});
