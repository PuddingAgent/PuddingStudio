// ── 行为链 §3.3: TurnStatsLine / formatDuration 测试 ─────────────────────
import { render, screen } from '@testing-library/react';
import * as React from 'react';
import {
  buildTurnStatsParts,
  TurnStatsLine,
} from './TurnStatsLine';
import {
  formatDurationMs,
  formatTokenCount,
} from '../../utils/formatDuration';

describe('formatDurationMs', () => {
  it.each([
    [undefined, null],
    [null, null],
    [-1, null],
    [Number.NaN, null],
    [0, '0ms'],
    [123, '123ms'],
    [999, '999ms'],
    [1200, '1.2s'],
    [1000, '1s'],
    [59_400, '59.4s'],
    [60_000, '1m00s'],
    [63_000, '1m03s'],
    [181_500, '3m01s'],
  ])('formatDurationMs(%p) → %p', (input, expected) => {
    expect(formatDurationMs(input as number | undefined | null)).toBe(expected);
  });
});

describe('formatTokenCount', () => {
  it.each([
    [undefined, null],
    [0, null],
    [42, '42 tokens'],
    [999, '999 tokens'],
    [4_200, '4.2k tokens'],
    [128_000, '128k tokens'],
  ])('formatTokenCount(%p) → %p', (input, expected) => {
    expect(formatTokenCount(input as number | undefined | null)).toBe(expected);
  });
});

describe('TurnStatsLine', () => {
  it('按回复记录显示 API 或本机工具，旧回合不猜测型号', () => {
    expect(buildTurnStatsParts({ providerId: 'gateway', modelId: 'deepseek-flash', modelName: 'DeepSeek V4.1 Flash' }))
      .toEqual(['API · DeepSeek V4.1 Flash']);
    expect(buildTurnStatsParts({ providerId: 'cli:codex', modelId: 'gpt-6' })).toEqual(['Codex · gpt-6']);
    expect(buildTurnStatsParts({ providerId: 'cli:dsh', modelId: 'deepseek-v4-pro' })).toEqual(['DSH · deepseek-v4-pro']);
    expect(buildTurnStatsParts({ providerId: 'cli:antigravity' })).toEqual(['反重力 · 型号未记录']);
  });

  it('组装计量项（顺序固定：思考段 → 工具 → token → 时长），缺失项省略', () => {
    expect(
      buildTurnStatsParts({
        reasoningSegments: 3,
        toolCount: 12,
        totalDurationMs: 181_000,
        totalTokens: 4_200,
      }),
    ).toEqual(['3 步思考', '工具 12 次', '4,200 tokens', '处理 3m01s']);

    expect(
      buildTurnStatsParts({ reasoningSegments: 0, toolCount: 5 }),
    ).toEqual(['工具 5 次']);
  });

  it('渲染统计行；全缺失 → 不渲染', () => {
    const { rerender, container } = render(
      <TurnStatsLine reasoningSegments={2} toolCount={6} totalDurationMs={90_000} />,
    );
    const line = screen.getByTestId('turn-stats-line');
    expect(line.textContent).toContain('2 步思考');
    expect(line.textContent).toContain('工具 6 次');
    expect(line.textContent).toContain('1m30s');

    rerender(<TurnStatsLine />);
    expect(container.firstChild).toBeNull();
  });

  it('只在完整计价时提供合计，极小费用不显示成零', () => {
    const { rerender } = render(
      <TurnStatsLine modelCalls={2} pricedCalls={2} toolCount={0} providerTtftMs={0}
        totalDurationMs={63000} totalTokens={120000} promptTokens={119990} completionTokens={10}
        price={{ total: 0.000015, input: 0.00001, cacheHit: 0, output: 0.000005 }} />,
    );
    const line = screen.getByTestId('turn-stats-line');
    expect(line.textContent).toContain('首个 Token 0 ms');
    expect(line.textContent).toContain('工具 0 次');
    expect(line.textContent).toContain('120,000 tokens');
    expect(line.textContent).toContain('预估费用 <￥0.01');
    expect(line.textContent).toContain('处理 1m03s');
    expect(screen.getByTitle('￥0.000015').textContent).toBe('<￥0.01');
    expect(screen.getByTitle('￥0.00').textContent).toBe('￥0.00');
    rerender(<TurnStatsLine modelCalls={2} pricedCalls={1} totalTokens={120000} />);
    expect(line.textContent).toContain('费用未核实');
    expect(line.textContent).toContain('首个 Token 未记录');
    expect(line.textContent).not.toMatch(/[￥$]/);
  });

  it.each([
    [undefined, '￥'], ['CNY', '￥'], ['rmb', '￥'], [' USD ', '$'],
  ])('币种 %s 在合计和每个分项使用相同符号且不换汇', (currency, symbol) => {
    const { container } = render(<TurnStatsLine modelCalls={1} pricedCalls={1}
      price={{ currency, total: 0.27901688, input: 0.259982, cacheHit: 0.01228288, output: 0.006752 }} />);
    const summary = screen.getByTestId('turn-stats-line');
    expect(summary.textContent).toContain(`预估费用 ${symbol}0.28`);
    expect(summary.title).toContain(symbol + '0.27901688');
    expect(container.textContent).toContain(`输入（未命中）${symbol}0.26 · 缓存命中 ${symbol}0.01 · 输出 <${symbol}0.01`);
    expect(container.textContent).toContain(`共 ${symbol}0.28`);
    expect(container.textContent).not.toMatch(/[￥$]\d+\.\d{3}/);
    for (const number of ['0.259982', '0.01228288', '0.006752', '0.27901688']) {
      expect(screen.getByTitle(symbol + number)).toBeTruthy();
    }
    expect(container.textContent).not.toContain(symbol === '￥' ? '$' : '￥');
  });
});
