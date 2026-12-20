import { act, fireEvent, render, screen } from '@testing-library/react';
import React from 'react';
import type { ChatTurn, CompactionPresentation } from '../types';
import { buildVirtualMessageItems } from '../viewport/messageProjection';
import CompactionCard, { CompactionRetryContext } from './CompactionCard';
import MessageRow from './MessageRow';
import type { CurrentRunActivity } from './processPreview';
const activity = (state: 'running' | 'completed' | 'failed' | 'unknown' | 'skipped' | 'checking' = 'running'): CurrentRunActivity => ({
  kind: 'system', variant: 'compaction', title: '上下文整理', status: 'running',
  compaction: { id: 'test', state, startedAt: Date.now() - 65_000, verifiedAt: Date.now() },
});
describe('compaction status strip', () => {
  it('projects pending and verified turns into one compact row without swallowing a later terminal event', () => {
    const now = Date.now();
    const turn = (id: string, state: CompactionPresentation['state'], timestamp: number): ChatTurn => ({
      turnId: 'compaction:' + id,
      userMessage: { id: 'user:' + id, text: '', timestamp, status: 'success' },
      assistant: {
        id, status: state === 'failed' ? 'error' : 'executing', isStreaming: state !== 'failed',
        answerMarkdown: '', renderMode: 'structured', timelineItems: [{
          id, type: 'subconscious_step', timestamp, collapsed: false,
          compaction: { id, state, verifiedAt: state === 'running' ? now : undefined },
        }],
      },
    });
    const active = turn('active', 'running', now - 1000);
    const pending = turn('pending', 'checking', now);
    const project = (...turns: ChatTurn[]) => buildVirtualMessageItems({ turns, agentName: 'Pudding' })
      .items.filter(item => item.kind === 'message');
    const rows = project(active, pending);
    expect(rows).toHaveLength(1);
    expect(rows[0].heightHint).toBe('compact');
    expect(rows[0].block.turnId).toBe(active.turnId);
    expect(active.assistant.timelineItems[0].compaction?.relatedRequests).toBeUndefined();
    const { container } = render(<MessageRow block={rows[0].block} focusView
      sessionId="session" channelProcessDetails formatTime={String} />);
    expect(screen.getByTestId('compaction-card').dataset.state).toBe('running');
    expect(screen.queryByTestId('focus-view-row')).toBeNull();
    expect(screen.queryByRole('button', { name: '执行过程' })).toBeNull();
    expect(container.querySelectorAll('summary')).toHaveLength(1);
    fireEvent.click(container.querySelector('summary')!);
    expect(screen.getByRole('list', { name: '其他整理请求' }).textContent).toContain('正在确认整理请求');
    expect(project(active, turn('pending', 'failed', now + 1000)).map(row => row.block.turnId))
      .toEqual([active.turnId, pending.turnId]);
  });

  it.each([
    ['preparing', '上下文整理中', true, '后台整理'],
    ['prepared', '摘要已就绪', true, '等待切换'],
    ['waiting', '上下文整理中', false, '请求暂缓'],
    ['applying', '保存摘要', false, '请求暂缓'],
  ] as const)('explains task impact during %s', (stage, label, background, badge) => {
    const value = activity();
    render(<CompactionCard activity={{ ...value, compaction: { ...value.compaction!, stage, background } }} />);
    expect(screen.getByText(label)).toBeTruthy();
    expect(screen.getAllByText(badge).length).toBeGreaterThan(0);
    expect(screen.getByText(/发送消息|当前任务继续/)).toBeTruthy();
    expect(screen.getByTestId('compaction-card').getAttribute('data-blocking')).toBe(String(!background));
  });
  it('reports actual original parts during merge without showing the generic placeholder', () => {
    const value = activity();
    render(<CompactionCard activity={{ ...value, outputPreview: '正在压缩上下文…', compaction: {
      ...value.compaction!, totalParts: 25, completedParts: 25, merging: true, stage: 'waiting',
      previousFailures: [{ id: 'old', reason: '摘要仍然过长', startedAt: 1000, endedAt: 246000 }],
    } }} />);
    expect(screen.getByText('合并摘要')).toBeTruthy();
    expect(screen.getByText(/已完成 25\/25 段/)).toBeTruthy();
    const row = screen.getByText('合并摘要').closest('summary');
    expect(row?.getAttribute('data-line')).toBe('busy');
    expect(row?.textContent).not.toContain('25/25');
    expect(screen.queryByText('正在压缩上下文…')).toBeNull();
    expect(screen.getByText(/上次整理未完成/).textContent).toContain('04:05');
    expect(screen.getByText('old').closest('details')?.open).toBe(false);
  });

  it('does not present an in-memory change as durable', () => {
    const value = activity('completed');
    render(<CompactionCard activity={{ ...value, compaction: {
      ...value.compaction!, beforeTokens: 885276, afterTokens: 350000, durableCheckpoint: false,
    } }} />);
    expect(screen.getByText('本轮生效')).toBeTruthy();
    expect(screen.queryByText('已保存')).toBeNull();
    expect(screen.getByText('−535,276 tok')).toBeTruthy();
  });

  it('animates only recently verified work, without a percentage', () => {
    const { container } = render(<CompactionCard activity={activity()} />);
    expect(screen.getByTestId('compaction-animation')).toBeTruthy();
    expect(screen.getByTestId('compaction-elapsed').textContent).toBe('1:05');
    expect(container.textContent).not.toContain('%');
  });
  it('an old orphan start cannot animate or accumulate days of elapsed time', () => {
    render(<CompactionCard activity={{ ...activity(), compaction: undefined, startedAt: Date.now() - 9 * 86400000 }} />);
    expect(screen.getByTestId('compaction-card').getAttribute('data-state')).toBe('unknown');
    expect(screen.queryByTestId('compaction-animation')).toBeNull();
    expect(screen.queryByTestId('compaction-elapsed')).toBeNull();
  });
  it('losing server confirmation expires the animation without claiming failure', () => {
    jest.useFakeTimers();
    const { unmount } = render(<CompactionCard activity={activity()} />);
    act(() => jest.advanceTimersByTime(31_000));
    expect(screen.queryByTestId('compaction-animation')).toBeNull();
    expect(screen.getByTestId('compaction-card').getAttribute('data-state')).toBe('unknown');
    unmount(); jest.useRealTimers();
  });
  it.each(['completed', 'failed', 'skipped', 'unknown'] as const)('%s remains static', (state) => {
    render(<CompactionCard activity={activity(state)} />);
    expect(screen.queryByTestId('compaction-animation')).toBeNull();
    expect(screen.getByTestId('compaction-card').getAttribute('data-state')).toBe(state);
  });
  it('a ready candidate waits quietly instead of suggesting ongoing generation', () => {
    const value = activity();
    render(<CompactionCard activity={{ ...value, compaction: { ...value.compaction!, stage: 'prepared', background: true } }} />);
    expect(screen.queryByTestId('compaction-animation')).toBeNull();
    expect(screen.getByText('等待切换')).toBeTruthy();
    expect(screen.getByText('摘要已就绪').closest('summary')?.hasAttribute('data-line')).toBe(false);
  });
  it('blocking while generating does not claim the summary is already prepared', () => {
    const value = activity();
    render(<CompactionCard activity={{ ...value, compaction: { ...value.compaction!, stage: 'waiting' } }} />);
    expect(screen.getByText('上下文整理中').closest('summary')?.getAttribute('data-line')).toBe('busy');
    expect(screen.queryByText('摘要已就绪')).toBeNull();
  });
  it('fills the row only from real part counts and keeps historical details collapsed', () => {
    const value = activity();
    const { container } = render(<CompactionCard activity={{ ...value, compaction: {
      ...value.compaction!, stage: 'waiting', completedParts: 12, totalParts: 25,
      previousFailures: [{ id: 'old', reason: '超限' }],
    } }} />);
    const row = screen.getByText('12/25').closest('summary');
    expect(row?.getAttribute('data-line')).toBe('parts');
    expect(row?.style.getPropertyValue('--fill')).toBe('48%');
    expect(container.querySelector('details')?.open).toBe(false);
    expect(screen.getByTitle('含 1 次未完成记录')).toBeTruthy();
  });
  it('retries from the warning without expanding it or bubbling to the message', async () => {
    const retry = jest.fn(async () => {});
    const parent = jest.fn();
    const value = activity('failed');
    const { container } = render(<div onClick={parent}><CompactionRetryContext.Provider value={retry}>
      <CompactionCard activity={{ ...value, compaction: {
        ...value.compaction!, summaryTokens: 12000, summaryBudgetTokens: 9000,
      } }} />
    </CompactionRetryContext.Provider></div>);
    expect(screen.getByText('12,000 / 9,000').closest('summary')?.style.getPropertyValue('--fill')).toBe('75%');
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: '重试' })); });
    expect(retry).toHaveBeenCalledTimes(1);
    expect(parent).not.toHaveBeenCalled();
    expect(container.querySelector('details')?.open).toBe(false);
  });
  it('uses bytes only for byte pressure and never confuses an input window with a summary budget', () => {
    const value = activity('failed');
    const compact = { ...value.compaction!, summaryTokens: 7000, summaryBudgetTokens: 8192,
      effectiveInputLimit: 935000, summaryBytes: 10240, summaryBudgetTextBytes: 8192 };
    const { rerender } = render(<CompactionCard activity={{ ...value, compaction: compact }} />);
    expect(screen.getByText('10,240 / 8,192 B')).toBeTruthy();
    rerender(<CompactionCard activity={{ ...value, compaction: { ...compact, summaryBudgetTextBytes: undefined } }} />);
    expect(screen.getByText('未完成').closest('summary')?.hasAttribute('data-line')).toBe(false);
  });
  it('copies only the returned summary and keeps its drawer open', async () => {
    const original = Object.getOwnPropertyDescriptor(navigator, 'clipboard');
    const writeText = jest.fn(async () => {});
    Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText } });
    try {
      const value = activity('completed');
      const { container } = render(<CompactionCard activity={{ ...value, compaction: {
        ...value.compaction!, summaryMarkdown: '用户要求和剩余事项', beforeTokens: 500, afterTokens: 100,
      } }} />);
      fireEvent.click(container.querySelector('summary')!);
      await act(async () => { fireEvent.click(screen.getByText('复制')); });
      expect(writeText).toHaveBeenCalledWith('用户要求和剩余事项');
      expect(screen.getByText('已复制')).toBeTruthy();
      expect(screen.getByText(/−80%/)).toBeTruthy();
      expect(container.querySelector('details')?.open).toBe(true);
    } finally {
      if (original) Object.defineProperty(navigator, 'clipboard', original);
      else Reflect.deleteProperty(navigator, 'clipboard');
    }
  });
  it.each(['completed', 'skipped'] as const)('%s is collapsed but retains the complete record', (state) => {
    const full = '原始记录仍保留。完整诊断末尾';
    const { container } = render(<CompactionCard activity={{ ...activity(state), outputPreview: '截短预览', outputFull: full }} />);
    const details = container.querySelector('details');
    expect(details?.hasAttribute('open')).toBe(false);
    expect(details?.querySelector('summary')?.textContent).toContain('详情');
    expect(details?.textContent).toContain(full);
    expect(details?.textContent).not.toContain('截短预览');
  });
  it('failure keeps the explanation behind a disclosure, without asserting task continuation', () => {
    render(<CompactionCard activity={{ ...activity('failed'), outputPreview: 'summary_rejected' }} />);
    expect(screen.getByText(/未能完成整理，原始会话仍保留/)).toBeTruthy();
    expect(screen.getByText('summary_rejected').closest('details')?.open).toBe(false);
    expect(screen.queryByText(/完成后继续/)).toBeNull();
  });
  it('only semantic status changes are announced, not every elapsed second', () => {
    jest.useFakeTimers();
    const { unmount } = render(<CompactionCard activity={activity()} />);
    const announcement = screen.getByRole('status').textContent;
    const before = screen.getByTestId('compaction-elapsed').textContent;
    act(() => jest.advanceTimersByTime(2000));
    expect(screen.getByRole('status').textContent).toBe(announcement);
    expect(screen.getByTestId('compaction-elapsed').textContent).not.toBe(before);
    expect(screen.getByRole('status').contains(screen.getByTestId('compaction-elapsed'))).toBe(false);
    unmount(); jest.useRealTimers();
  });
  it('a new confirmation revives animation after an expired lease', () => {
    jest.useFakeTimers();
    const value = activity();
    const { rerender, unmount } = render(<CompactionCard activity={value} />);
    act(() => jest.advanceTimersByTime(31_000));
    expect(screen.queryByTestId('compaction-animation')).toBeNull();
    rerender(<CompactionCard activity={{ ...value, compaction: { ...value.compaction!, verifiedAt: Date.now() } }} />);
    expect(screen.getByTestId('compaction-animation')).toBeTruthy();
    unmount(); jest.useRealTimers();
  });
  it('a submitted request has no animation or made-up phase', () => {
    const { container } = render(<CompactionCard activity={activity('checking')} />);
    const row = container.querySelector('summary')!;
    expect(row.textContent).toContain('整理请求待确认');
    expect(screen.getByRole('status').textContent).toBe('整理请求待确认');
    expect(row.textContent).not.toContain('正在确认整理请求');
    expect(container.querySelector('details')?.open).toBe(false);
    expect(screen.queryByTestId('compaction-elapsed')).toBeNull();
    expect(screen.queryByTestId('compaction-animation')).toBeNull();
    expect(screen.queryByLabelText('上下文整理阶段')).toBeNull();
    fireEvent.click(row);
    expect(container.querySelector('details')?.open).toBe(true);
    expect(screen.getByText('正在确认整理请求')).toBeTruthy();
    expect(screen.getByText(/无需重复提交/)).toBeTruthy();
    expect(screen.getByText('请求时间')).toBeTruthy();
    expect(screen.queryByText('开始时间')).toBeNull();
  });
  it('updates an open request in place when its start is confirmed', () => {
    const request = activity('checking');
    const view = render(<CompactionCard activity={request} />);
    const disclosure = view.container.querySelector('details')!;
    fireEvent.click(disclosure.querySelector('summary')!);
    view.rerender(<CompactionCard activity={activity('running')} />);
    expect(view.container.querySelectorAll('details')).toHaveLength(1);
    expect(disclosure.open).toBe(true);
    expect(screen.getByRole('status').textContent).toContain('上下文整理中');
    expect(screen.getByText('开始时间')).toBeTruthy();
    expect(screen.getByTestId('compaction-elapsed')).toBeTruthy();
  });
  it('keeps only the live status and clock in the summary, with actual requests in the disclosure', () => {
    const value = activity();
    const compact = { ...value.compaction!, startedAt: Date.now() - 145_000 };
    const view = render(<CompactionCard activity={{ ...value, compaction: compact }} />);
    const row = view.container.querySelector('summary')!;
    expect(row.textContent).toContain('上下文整理中·2:25');
    expect(view.container.textContent).not.toContain('正在确认整理请求');
    view.rerender(<CompactionCard activity={{ ...value, compaction: {
      ...compact, relatedRequests: [
        { id: 'pending', state: 'checking', timestamp: 1000, message: '已请求压缩' },
      ],
    } }} />);
    expect(view.container.querySelectorAll('summary')).toHaveLength(1);
    expect(row.textContent).not.toContain('待确认');
    expect(screen.getByRole('status').textContent).not.toContain('2:25');
    fireEvent.click(row);
    expect(screen.getByText(/正在整理上下文/)).toBeTruthy();
    const requests = screen.getByRole('list', { name: '其他整理请求' });
    expect(requests.textContent).toContain('正在确认整理请求 · 已请求压缩');
    expect(requests.textContent).toContain('pending');
    expect(requests.querySelector('time')?.dateTime).toBe(new Date(1000).toISOString());
    expect(view.container.querySelector('time')?.dateTime).toBe(new Date(compact.startedAt).toISOString());
    fireEvent.click(row);
    expect(view.container.querySelector('details')?.open).toBe(false);
  });
  it('invalid timestamps never render NaN or Invalid Date', () => {
    const value = activity('completed');
    const { container } = render(<CompactionCard activity={{ ...value, compaction: { ...value.compaction!, startedAt: NaN, endedAt: Infinity } }} />);
    expect(container.textContent).not.toMatch(/NaN|Invalid Date/);
    expect(screen.queryByTestId('compaction-elapsed')).toBeNull();
  });
  it('completed card keeps details (id, end time, elapsed) accessible and displays folded skipped count inside details', () => {
    const startedAt = Date.parse('2026-12-18T04:42:55.000Z');
    const endedAt = Date.parse('2026-12-18T04:43:06.000Z');
    const { container } = render(
      <CompactionCard
        activity={{
          kind: 'system',
          variant: 'compaction',
          title: '上下文整理',
          status: 'completed',
          outputPreview: '已整理 18 条历史消息',
          compaction: {
            id: 'compaction:warm-prefix-latest',
            state: 'completed',
            startedAt,
            endedAt,
            skippedRecords: [
              { id: 'skip-6', reason: 'candidate_owner_disposed', endedAt: endedAt - 60_000 },
              { id: 'skip-5', reason: 'candidate_owner_disposed', endedAt: endedAt - 120_000 },
            ],
          },
        }}
      />,
    );
    expect(screen.getByTestId('compaction-card').getAttribute('data-state')).toBe('completed');
    expect(screen.getByTestId('compaction-elapsed').textContent).toContain('00:11');
    const details = container.querySelector('details');
    expect(details?.hasAttribute('open')).toBe(false);
    expect(details?.querySelector('summary')?.textContent).toContain('详情');
    expect(details?.textContent).toContain('compaction:warm-prefix-latest');
    expect(details?.textContent).toContain('结束时间');
    expect(screen.getByTestId('compaction-skipped-summary').textContent).toContain('已折叠 2 次');
    expect(screen.getByTestId('compaction-skipped-summary').textContent).toContain('candidate_owner_disposed');
  });
});
