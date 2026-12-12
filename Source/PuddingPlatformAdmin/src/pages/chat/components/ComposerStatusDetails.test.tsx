import { render, screen } from '@testing-library/react';
import * as React from 'react';
import ComposerStatusDetails from './ComposerStatusDetails';
type ComposerRuntimeSummary =
  import('./ComposerStatusDetails').ComposerRuntimeSummary;

jest.mock('../styles', () => ({ useChatStyles: () => ({ styles: {} }) }));
const base: ComposerRuntimeSummary = {
  status: 'completed',
  statusLabel: '已完成',
  contextService: 'available',
  index: 'disabled',
  backgroundMemory: 'idle',
  modelService: 'available',
  cacheHitRate: 92,
  cacheHitRateScope: 'windowed',
  cacheHitRateSampleCount: 50,
};

it('shows runtime information once and leaves capacity to the usage panel', () => {
  render(
    <ComposerStatusDetails
      summary={{
        ...base,
        statusLabel: '· 已完成',
        turnTimings: { completedMs: 1250 },
      }}
    />,
  );
  expect(screen.getByText('已完成')).toBeTruthy();
  expect(screen.getByText('本轮耗时')).toBeTruthy();
  expect(screen.getByText('1.3 s')).toBeTruthy();
  expect(screen.queryByText(/本轮摘要|有效上下文|预留输出/)).toBeNull();
});

it('distinguishes capacity pressure, missing data and service errors', () => {
  render(
    <ComposerStatusDetails
      summary={{
        ...base,
        contextService: 'capacity',
        index: 'unknown',
        modelService: 'error',
      }}
    />,
  );
  for (const label of ['建议整理上下文', '未知', '异常'])
    expect(screen.getByText(label)).toBeTruthy();
});

it.each([
  [undefined, '待计算'],
  [-1, '待计算'],
  [0, '0%'],
  [1, '1%'],
] as const)('handles unavailable and low cache rates', (rate, label) => {
  render(
    <ComposerStatusDetails
      summary={{ ...base, cacheHitRate: rate, cacheHitRateScope: undefined }}
    />,
  );
  expect(screen.getByText(label)).toBeTruthy();
});

it('exposes all four probes and sampled cache scope in details', () => {
  const { rerender } = render(<ComposerStatusDetails summary={base} />);
  for (const label of [
    '上下文服务',
    '后台记忆整理',
    '索引',
    '模型服务',
    '未启用',
    '92% · 最近 50 条',
  ]) {
    expect(screen.getByText(label)).toBeTruthy();
  }
  rerender(
    <ComposerStatusDetails
      summary={{ ...base, cacheHitRateScope: 'session' }}
    />,
  );
  expect(screen.getByText('92% · 全会话')).toBeTruthy();
});
