import { act, renderHook } from '@testing-library/react';
import { useRef, useState } from 'react';
import { compactSession, getCompactionStatus } from '@/services/platform/api';
import { useCompaction } from './useCompaction';

jest.mock('@/services/platform/api', () => ({
  compactSession: jest.fn(),
  getCompactionStatus: jest.fn(() => new Promise(() => {})),
}));

const messageApi = {
  destroy: jest.fn(),
  error: jest.fn(),
  info: jest.fn(),
  loading: jest.fn(),
  success: jest.fn(),
};

const compactionEvent = (type: string, extra: Record<string, unknown> = {}) =>
  ({
    type,
    compactionId: 'compact-1',
    ...extra,
  }) as never;

function useCompactionHarness(props?: {
  agentId?: string;
  selectedSessionId?: string | null;
}) {
  const agentId = props?.agentId ?? 'agent-1';
  const selectedSessionId =
    props?.selectedSessionId === undefined
      ? 'session-1'
      : props.selectedSessionId;
  const [turns, setTurns] = useState<Array<{ assistant: { status: string } }>>(
    [],
  );
  const turnsRef = useRef<Array<{ assistant: { status: string } }>>([]);
  const latestTurnIdRef = useRef<string | null>(null);
  const sessionIdRef = useRef<string | undefined>(
    selectedSessionId ?? undefined,
  );
  sessionIdRef.current = selectedSessionId ?? undefined;
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const compaction = useCompaction({
    identity: {
      workspaceId: 'default',
      agentId,
      selectedSessionId,
      sessionIdRef,
    },
    turns: {
      turnsRef: turnsRef as never,
      latestTurnIdRef,
      setTurns: setTurns as never,
    },
    status: { loading, setLoading, setError },
    messageApi: messageApi as never,
  });
  return { ...compaction, turns, loading, error };
}

describe('useCompaction', () => {
  it('keeps the source session on a completion replayed in the successor', () => {
    const { result } = renderHook(() => useCompactionHarness());
    act(() => result.current.handleCompactionLifecycleEvent(compactionEvent('context.compaction.completed', {
      sourceSessionId: 'original', conversationId: 'session-1', newSessionId: 'session-1',
    }), { replay: true, notify: false }));
    expect(result.current.turns[0].assistant).toMatchObject({
      timelineItems: [{ compaction: { id: 'compaction:compact-1', sourceSessionId: 'original' } }],
    });
  });

  it('shows HTTP handoff diagnostics including the committed summary and correlation IDs', async () => {
    jest.mocked(compactSession).mockRejectedValueOnce(Object.assign(new Error('Request failed with status code 500'), {
      response: { data: { message: '摘要已保存，但后续会话切换未完成。', phase: 'session_handoff',
        summaryCommitted: true, errorCode: 'compaction.session_handoff_failed', nativeErrorCode: 1175,
        errorId: 'failure-1', upstreamErrorId: 'storage-1', traceId: 'trace-1' } },
    }));
    const { result } = renderHook(() => useCompactionHarness());
    await act(async () => { await result.current.handleCompactCommand(); });
    expect(result.current.error).toContain('摘要状态：已保存');
    expect(result.current.error).toContain('失败阶段：切换后续会话');
    expect(result.current.error).toContain('errorId：failure-1');
    expect(result.current.error).toContain('上游 errorId：storage-1');
    expect(result.current.error).not.toContain('status code 500');
  });

  it.each(['failed', 'completed'])('does not overwrite a durable %s event with a generic HTTP error', async (state) => {
    let reject!: (reason: Error) => void;
    jest.mocked(compactSession).mockImplementationOnce(() => new Promise((_, fail) => { reject = fail; }));
    const { result } = renderHook(() => useCompactionHarness());
    let pending!: Promise<void>;
    act(() => { pending = result.current.handleCompactCommand(); });
    const id = jest.mocked(compactSession).mock.calls.at(-1)![1].compactionId;
    act(() => result.current.handleCompactionLifecycleEvent(compactionEvent(`context.compaction.${state}`, {
      compactionId: id, failure: { message: '摘要已保存，切换失败', phase: 'session_handoff', errorId: 'failure-2' },
    })));
    await act(async () => { reject(new Error('Request failed with status code 500')); await pending; });
    expect(result.current.loading).toBe(false);
    if (state === 'completed') {
      expect(result.current.turns[0].assistant.status).toBe('success');
      expect(result.current.error).toBeNull();
    } else {
      expect(result.current.error).toContain('errorId：failure-2');
      expect(result.current.error).not.toContain('status code 500');
    }
  });

  it('manual no-op response does not claim a new successful compression or leave a standalone skipped card', async () => {
    jest.mocked(compactSession).mockResolvedValueOnce({ compactionId: 'skip', newSessionId: 'session-1',
      compaction: { outcome: 'SkippedNoCandidate', compactedMessageCount: 0, beforeTokens: 100, afterTokens: 100 } } as never);
    const { result } = renderHook(() => useCompactionHarness());
    await act(async () => { await result.current.handleCompactCommand(); });
    expect(result.current.compactionStatus).toBe('未压缩：原上下文已保留');
    expect(result.current.turns).toHaveLength(0);
    expect(result.current.mergeCompactionLifecycleTurns([])).toHaveLength(0);
  });
  it('suppresses a standalone skipped card and still rejects a late start for the same id', () => {
    const { result } = renderHook(() => useCompactionHarness());
    act(() => result.current.handleCompactionLifecycleEvent(compactionEvent('context.compaction.started')));
    act(() => result.current.handleCompactionLifecycleEvent(compactionEvent('context.compaction.skipped', { reason: 'boundary_cancelled' })));
    act(() => result.current.handleCompactionLifecycleEvent(compactionEvent('context.compaction.started')));
    expect(result.current.turns).toHaveLength(0);
    expect(result.current.mergeCompactionLifecycleTurns([])).toHaveLength(0);
    expect(result.current.loading).toBe(false);
    expect(result.current.compactionStatus).toBe('未压缩：原上下文已保留');
  });

  // 回归（2026-11-13）：durable 压缩完成后，同一轮的 warm-prefix 候选会以 skipped 收尾。
  // skipped 只能否定「本轮成效」，不得把已验证的「上次压缩：…」改写成「未压缩」——
  // 否则界面会把刚发生的压缩显示成「没压过」。
  it('does not downgrade a verified 上次压缩 label when a later skipped candidate closes', () => {
    const { result } = renderHook(() => useCompactionHarness());
    act(() => result.current.handleCompactionLifecycleEvent(compactionEvent('context.compaction.started')));
    act(() => result.current.handleCompactionLifecycleEvent(compactionEvent('context.compaction.completed')));
    const verified = result.current.compactionStatus;
    expect(verified).toMatch(/^上次压缩：/);

    act(() => result.current.handleCompactionLifecycleEvent(
      compactionEvent('context.compaction.skipped', { reason: 'boundary_cancelled' }),
    ));

    expect(result.current.compactionStatus).toBe(verified);
  });

  it('replayed preparation failure is shown even without a live start event', () => {
    const { result } = renderHook(() => useCompactionHarness());
    act(() => result.current.handleCompactionLifecycleEvent(compactionEvent('context.compaction.failed', {
      reason: 'candidate_preparation_idle_timeout', error: '压缩长时间未取得进展',
    }), { replay: true, notify: false }));
    expect(result.current.compactionStatus).toBe('压缩失败：压缩长时间未取得进展');
    expect(result.current.turns[0].assistant.status).toBe('error');
    expect(messageApi.success).not.toHaveBeenCalled();
  });
  it('does not merge a different compaction into the active identity', () => {
    const { result } = renderHook(() => useCompactionHarness());
    act(() => result.current.handleCompactionLifecycleEvent(compactionEvent('context.compaction.started')));
    act(() => result.current.handleCompactionLifecycleEvent(compactionEvent('context.compaction.completed', { compactionId: 'older' }), { replay: true, notify: false }));
    expect(result.current.turns).toHaveLength(2);
    expect(result.current.turns[0].assistant.status).toBe('executing');
  });
  it('shows only the server-selected progress and folds an earlier failed attempt', async () => {
    const { result } = renderHook(() => useCompactionHarness());
    act(() => result.current.handleCompactionLifecycleEvent(compactionEvent('context.compaction.failed', {
      compactionId: 'old', mode: 'WarmPrefix', reason: 'summary_summary_over_budget_recovery_exhausted',
      error: 'summary_over_budget', durationMs: 245_000, occurredAt: new Date().toISOString(),
    })));
    act(() => result.current.handleCompactionLifecycleEvent(compactionEvent('context.compaction.started', {
      compactionId: 'unverified',
    })));
    jest.mocked(getCompactionStatus).mockResolvedValue({ activeCompaction: {
      compactionId: 'real', startedAt: new Date(Date.now() - 8000).toISOString(),
      stage: 'waiting', totalParts: 25, completedParts: 12, merging: false,
    } });
    await act(async () => result.current.handleCompactionLifecycleEvent(
      compactionEvent('context.compaction.started', { compactionId: 'real' })));
    const visible = result.current.mergeCompactionLifecycleTurns([]);
    expect(visible).toHaveLength(1);
    const compact = visible[0].assistant.timelineItems[0].compaction!;
    expect(compact).toMatchObject({ id: 'compaction:real', state: 'running', completedParts: 12, totalParts: 25 });
    expect(compact.previousFailures?.[0].id).toBe('compaction:old');
    expect(compact.previousFailures?.[0].reason).toContain('摘要仍然过长');
    expect(compact.previousFailures![0].endedAt! - compact.previousFailures![0].startedAt!).toBe(245_000);
    expect(result.current.compactionStatus).toContain('12/25');
    await act(async () => result.current.handleCompactionLifecycleEvent(
      compactionEvent('context.compaction.started', { compactionId: 'unverified' })));
    expect(result.current.mergeCompactionLifecycleTurns([])).toHaveLength(1);
    expect(result.current.compactionStatus).toContain('12/25');
  });

  it('manual compaction cannot take ownership of chat loading or submit twice', async () => {
    let finish!: (value: any) => void;
    jest.mocked(compactSession).mockImplementationOnce(() => new Promise(resolve => { finish = resolve; }));
    const { result } = renderHook(() => useCompactionHarness());
    let pending!: Promise<void>;
    act(() => { pending = result.current.handleCompactCommand(); });
    expect(result.current.loading).toBe(false);
    await act(async () => result.current.handleCompactCommand());
    expect(compactSession).toHaveBeenCalledTimes(1);
    const id = jest.mocked(compactSession).mock.calls[0][1].compactionId;
    await act(async () => {
      finish({ compactionId: id, compaction: { outcome: 'SkippedStaleCandidate' } });
      await pending;
    });
    expect(result.current.mergeCompactionLifecycleTurns([])).toHaveLength(0);
    expect(messageApi.info).toHaveBeenCalledWith(expect.stringContaining('已保留新消息'));
  });

  it('keeps flat warm-prefix measurements and durability on completion', () => {
    const { result } = renderHook(() => useCompactionHarness());
    act(() => result.current.handleCompactionLifecycleEvent(compactionEvent('context.compaction.completed', {
      outcome: 'Applied', beforeTokens: 885276, afterTokens: 350000, removedMessages: 837, durableCheckpoint: false,
    })));
    const item = result.current.mergeCompactionLifecycleTurns([])[0].assistant.timelineItems[0];
    expect(item.message).toContain('837');
    expect(item.compaction).toMatchObject({ beforeTokens: 885276, afterTokens: 350000, durableCheckpoint: false });
  });

  it('server confirms exact identity, then stops animation when no work is running', async () => {
    jest.useFakeTimers();
    jest.mocked(getCompactionStatus).mockResolvedValueOnce({ activeCompaction: { compactionId: 'live', startedAt: new Date().toISOString() } }).mockResolvedValue({ activeCompaction: null });
    const { result, unmount } = renderHook(() => useCompactionHarness());
    await act(async () => {});
    expect((result.current.turns[0] as any).assistant.timelineItems[0].compaction.state).toBe('running');
    await act(async () => { jest.advanceTimersByTime(10_000); });
    expect((result.current.turns[0] as any).assistant.timelineItems[0].compaction.state).toBe('unknown');
    expect(result.current.loading).toBe(false);
    unmount(); jest.useRealTimers();
  });
  it('late terminal repairs an unknown state after the server stopped', async () => {
    jest.mocked(getCompactionStatus).mockResolvedValue({ activeCompaction: { compactionId: 'live', startedAt: new Date().toISOString() } });
    const { result } = renderHook(() => useCompactionHarness());
    await act(async () => {});
    act(() => result.current.handleCompactionLifecycleEvent(compactionEvent('context.compaction.completed', { compactionId: 'live', occurredAt: new Date().toISOString() })));
    expect((result.current.turns[0] as any).assistant.timelineItems[0].compaction.state).toBe('completed');
  });
  it('history replay cannot switch the current conversation', () => {
    const { result } = renderHook(() => useCompactionHarness());
    const switchSession = jest.fn();
    act(() => result.current.bindCompactedSessionSwitch(switchSession));
    act(() => result.current.handleCompactionLifecycleEvent(compactionEvent('context.compaction.completed', { newSessionId: 'old-successor' }), { replay: true }));
    expect(switchSession).not.toHaveBeenCalled();
  });
  beforeEach(() => {
    jest.clearAllMocks();
    jest.mocked(getCompactionStatus).mockImplementation(() => new Promise(() => {}));
  });

    it('projects compaction lifecycle events into one stable turn', () => {
    // RC-6 守卫依赖 performance.now() 与手动切换时刻的差值；固定时钟避免
    // 环境启动过快（<2s）导致的时序 flake（既有潜在问题，与 CU-02 无关）。
    const perfSpy = jest
      .spyOn(performance, 'now')
      .mockReturnValue(10_000);
    const onSwitchSession = jest.fn();
    const { result } = renderHook(() => useCompactionHarness());

    act(() => result.current.bindCompactedSessionSwitch(onSwitchSession));
    act(() =>
      result.current.handleCompactionLifecycleEvent(
        compactionEvent('context.compaction.started'),
      ),
    );
    expect(result.current.turns).toHaveLength(1);
    expect(result.current.turns[0].assistant.status).toBe('executing');
    expect(result.current.loading).toBe(false);

    act(() =>
      result.current.handleCompactionLifecycleEvent(
        compactionEvent('context.compaction.completed', {
          newSessionId: 'session-2',
          newSessionTitle: '压缩后的会话',
        }),
      ),
    );
    expect(result.current.turns).toHaveLength(1);
    expect(result.current.turns[0].assistant.status).toBe('success');
    expect(result.current.loading).toBe(false);
        expect(onSwitchSession).toHaveBeenCalledWith('session-2', '压缩后的会话');
    perfSpy.mockRestore();
  });

  it('resets lifecycle turns without mutating ordinary turns', () => {
    const { result } = renderHook(() => useCompactionHarness());

    act(() =>
      result.current.handleCompactionLifecycleEvent(
        compactionEvent('context.compaction.started'),
        { notify: false },
      ),
    );
    expect(result.current.mergeCompactionLifecycleTurns([])).toHaveLength(1);

    act(() => result.current.resetCompaction());
    expect(result.current.mergeCompactionLifecycleTurns([])).toEqual([]);
    expect(messageApi.destroy).toHaveBeenCalledWith('compaction-status');
  });

  it('shows the original completion time when history is replayed', () => {
    const { result } = renderHook(() => useCompactionHarness());
    const occurredAt = '2026-09-14T03:43:33.553Z';
    act(() => result.current.handleCompactionLifecycleEvent(
      compactionEvent('context.compaction.completed', { occurredAt }),
      { notify: false, allowSessionSwitch: false },
    ));
    expect(result.current.compactionStatus).toBe(
      `上次压缩：${new Date(occurredAt).toLocaleString('zh-CN', { hour12: false })}`,
    );
    expect(messageApi.loading).not.toHaveBeenCalled();
  });

  it('does not invent a recent completion time for an undated history event', () => {
    const { result } = renderHook(() => useCompactionHarness());
    act(() => result.current.handleCompactionLifecycleEvent(
      compactionEvent('context.compaction.completed'),
      { notify: false, allowSessionSwitch: false },
    ));
    expect(result.current.compactionStatus).toBe('上次压缩：时间未知');
  });

  it.each(['completed', 'failed'])('does not revive a %s compaction on a late start', (terminal) => {
    const { result } = renderHook(() => useCompactionHarness());
    act(() => result.current.handleCompactionLifecycleEvent(
      compactionEvent(`context.compaction.${terminal}`),
      { notify: false, allowSessionSwitch: false },
    ));
    const status = result.current.compactionStatus;
    act(() => result.current.handleCompactionLifecycleEvent(
      compactionEvent('context.compaction.started'),
    ));
    expect(result.current.loading).toBe(false);
    expect(result.current.turns).toHaveLength(1);
    expect(result.current.turns[0].assistant.status).toBe(terminal === 'failed' ? 'error' : 'success');
    expect(result.current.compactionStatus).toBe(status);
    expect(messageApi.loading).not.toHaveBeenCalled();
    // A genuinely new operation still starts normally.
    act(() => result.current.handleCompactionLifecycleEvent(
      compactionEvent('context.compaction.started', { compactionId: 'compact-2' }),
    ));
    expect(result.current.loading).toBe(false);
    expect(result.current.turns).toHaveLength(2);
  });

  it('replay: ignores an orphan started entirely (no turn, no loading, no toast)', () => {
    const { result } = renderHook(() => useCompactionHarness());

    act(() =>
      result.current.handleCompactionLifecycleEvent(
        compactionEvent('context.compaction.started'),
        { replay: true, runningCompactionId: null },
      ),
    );

    // 没有终态的孤儿 started 不再冒充“正在压缩”：不建 turn、不 setLoading、不弹 toast。
    expect(result.current.turns).toHaveLength(0);
    expect(result.current.loading).toBe(false);
    expect(result.current.compactionStatus).toBeNull();
    expect(messageApi.loading).not.toHaveBeenCalled();
  });

  it('replay: a started matching runningCompactionId lights up silently and closes on its terminal', () => {
    const { result } = renderHook(() => useCompactionHarness());

    act(() =>
      result.current.handleCompactionLifecycleEvent(
        compactionEvent('context.compaction.started'),
        { replay: true, runningCompactionId: 'compact-1' },
      ),
    );
    // 真在跑的压缩：复活运行态是对的，但重放不弹 toast。
    expect(result.current.turns).toHaveLength(1);
    expect(result.current.turns[0].assistant.status).toBe('executing');
    expect(result.current.loading).toBe(false);
    expect(messageApi.loading).not.toHaveBeenCalled();

    act(() =>
      result.current.handleCompactionLifecycleEvent(
        compactionEvent('context.compaction.completed'),
        { replay: true, notify: false, allowSessionSwitch: false },
      ),
    );
    expect(result.current.turns[0].assistant.status).toBe('success');
    expect(result.current.loading).toBe(false);
  });

  it('live start awaits authority without changing chat loading or showing a toast', () => {
    const { result } = renderHook(() => useCompactionHarness());

    act(() =>
      result.current.handleCompactionLifecycleEvent(
        compactionEvent('context.compaction.started'),
      ),
    );

    expect(result.current.turns).toHaveLength(1);
    expect(result.current.turns[0].assistant.status).toBe('executing');
    expect(result.current.loading).toBe(false);
    expect(messageApi.loading).not.toHaveBeenCalled();
  });

  it('replay 帧上的新鲜 started 仍然点亮（短暂断线期间真的在压缩）', () => {
    // 按 id 的旧门控会在「无权限来源」时误杀真在运行的压缩，直到终态才可见；
    // 现在 replay 帧逐「确定新鲜」后点亮。
    const now = Date.parse('2026-09-19T22:00:00.000Z');
    const dateSpy = jest.spyOn(Date, 'now').mockReturnValue(now);
    try {
      const { result } = renderHook(() => useCompactionHarness());
      act(() =>
        result.current.handleCompactionLifecycleEvent(
          compactionEvent('context.compaction.started', {
            occurredAt: '2026-09-19T21:59:40.000Z',
            replay: true,
          }),
          { replay: true, notify: false, allowSessionSwitch: false },
        ),
      );
      expect(result.current.turns).toHaveLength(1);
      expect(result.current.turns[0].assistant.status).toBe('executing');
      expect(result.current.loading).toBe(false);
    } finally {
      dateSpy.mockRestore();
    }
  });

  it('ignores a stale started arriving on the live channel (no zombie card)', () => {
    // SSE 无游标时会从 sequence 0 全量重放历史，且 live 通道不带 replay 标记：
    // 8 天前的孤儿 started 必须被年龄门控拦下，不得点亮运行态。
    const now = Date.parse('2026-09-19T22:00:00.000Z');
    const dateSpy = jest.spyOn(Date, 'now').mockReturnValue(now);
    try {
      const { result } = renderHook(() => useCompactionHarness());
      act(() =>
        result.current.handleCompactionLifecycleEvent(
          compactionEvent('context.compaction.started', {
            occurredAt: '2026-09-11T14:16:16.000Z',
          }),
        ),
      );
      expect(result.current.turns).toHaveLength(0);
      expect(result.current.loading).toBe(false);
      expect(messageApi.loading).not.toHaveBeenCalled();
      // 后续终态事件仍按事实渲染，不回退成「假运行态」。
      act(() =>
        result.current.handleCompactionLifecycleEvent(
          compactionEvent('context.compaction.completed', {
            occurredAt: '2026-09-11T14:18:16.000Z',
          }),
          { notify: false, allowSessionSwitch: false },
        ),
      );
      expect(result.current.turns).toHaveLength(1);
      expect(result.current.turns[0].assistant.status).toBe('success');
    } finally {
      dateSpy.mockRestore();
    }
  });

  it('converges a running compaction to a terminal state after the liveness TTL', () => {
    jest.useFakeTimers();
    try {
      const { result } = renderHook(() => useCompactionHarness());

      act(() =>
        result.current.handleCompactionLifecycleEvent(
          compactionEvent('context.compaction.started'),
        ),
      );
      expect(result.current.loading).toBe(false);

      // 终态事件丢失：TTL 超时后必须收敛，禁止 duration:0 的 toast 永久悬挂。
      act(() => {
        jest.advanceTimersByTime(10 * 60 * 1000);
      });

      expect(result.current.turns).toHaveLength(1);
      expect(result.current.turns[0].assistant.status).toBe('cancelled');
      expect(result.current.loading).toBe(false);
      expect(result.current.compactionStatus).toBe('压缩状态待确认');
      expect(messageApi.destroy).toHaveBeenCalledWith('compaction-status');
    } finally {
      jest.useRealTimers();
    }
  });

  it('a single skipped compaction event (or SkippedNoCandidate completed) never creates a standalone card', () => {
    const { result } = renderHook(() => useCompactionHarness());
    act(() =>
      result.current.handleCompactionLifecycleEvent(
        compactionEvent('context.compaction.skipped', {
          compactionId: 'skip-1',
          sessionId: 'session-1',
          reason: 'candidate_owner_disposed',
          occurredAt: '2026-12-18T04:18:52.000Z',
        }),
      ),
    );
    expect(result.current.turns).toHaveLength(0);
    expect(result.current.mergeCompactionLifecycleTurns([])).toHaveLength(0);

    act(() =>
      result.current.handleCompactionLifecycleEvent(
        compactionEvent('context.compaction.completed', {
          compactionId: 'skip-2',
          sessionId: 'session-1',
          outcome: 'SkippedNoGain',
          occurredAt: '2026-12-18T04:19:52.000Z',
        }),
      ),
    );
    expect(result.current.turns).toHaveLength(0);
    expect(result.current.mergeCompactionLifecycleTurns([])).toHaveLength(0);
    expect(result.current.compactionStatus).toBe('未压缩：原上下文已保留');
  });

  it('deduplicates repeated compaction ids, folds multiple skipped events into the single latest completed card details', () => {
    const now = Date.parse('2026-12-18T04:43:10.000Z');
    const dateSpy = jest.spyOn(Date, 'now').mockReturnValue(now);
    try {
      const { result } = renderHook(() => useCompactionHarness());
      // 复现 13:47 现场：6 条 skipped（含重复 id）+ 2 条 completed（含重复 id）
      const skippedIds = ['skip-a', 'skip-b', 'skip-b', 'skip-c', 'skip-d', 'skip-e', 'skip-f'];
      act(() => {
        skippedIds.forEach((id, idx) => {
          result.current.handleCompactionLifecycleEvent(
            compactionEvent('context.compaction.skipped', {
              compactionId: id,
              sessionId: 'session-1',
              reason: `candidate_owner_disposed_${idx}`,
              occurredAt: new Date(Date.parse('2026-12-18T04:18:00.000Z') + idx * 60_000).toISOString(),
            }),
          );
        });
        result.current.handleCompactionLifecycleEvent(
          compactionEvent('context.compaction.completed', {
            compactionId: 'done-older',
            sessionId: 'session-1',
            outcome: 'Applied',
            occurredAt: '2026-12-18T04:40:00.000Z',
          }),
        );
        result.current.handleCompactionLifecycleEvent(
          compactionEvent('context.compaction.started', {
            compactionId: 'done-latest',
            sessionId: 'session-1',
            occurredAt: '2026-12-18T04:42:55.000Z',
          }),
        );
        result.current.handleCompactionLifecycleEvent(
          compactionEvent('context.compaction.completed', {
            compactionId: 'done-latest',
            sessionId: 'session-1',
            outcome: 'Applied',
            occurredAt: '2026-12-18T04:43:06.000Z',
          }),
        );
        // 同一 compactionId 重复投递不得产生第二张卡
        result.current.handleCompactionLifecycleEvent(
          compactionEvent('context.compaction.completed', {
            compactionId: 'done-latest',
            sessionId: 'session-1',
            outcome: 'Applied',
            occurredAt: '2026-12-18T04:43:06.000Z',
          }),
        );
      });

      expect(result.current.turns).toHaveLength(1);
      const merged = result.current.mergeCompactionLifecycleTurns([]);
      expect(merged).toHaveLength(1);
      const compact = (merged[0] as any).assistant.timelineItems[0].compaction;
      expect(compact.state).toBe('completed');
      expect(compact.id).toBe('compaction:done-latest');
      expect(compact.startedAt).toBe(Date.parse('2026-12-18T04:42:55.000Z'));
      expect(compact.endedAt).toBe(Date.parse('2026-12-18T04:43:06.000Z'));
      // 7 条入参去重后剩 6 条独立 skipped 记录，最新在前
      expect(compact.skippedRecords).toHaveLength(6);
      expect(compact.skippedRecords[0].id).toBe('skip-f');
    } finally {
      dateSpy.mockRestore();
    }
  });

  it('ignores compaction events belonging to a foreign session and resets cards when switching agents/sessions', () => {
    const { result, rerender } = renderHook(
      (props: { agentId: string; selectedSessionId: string | null }) =>
        useCompactionHarness(props),
      { initialProps: { agentId: 'whale', selectedSessionId: 'session-whale' } },
    );

    // 外来会话事件直接丢弃
    act(() => {
      result.current.handleCompactionLifecycleEvent(
        compactionEvent('context.compaction.completed', {
          compactionId: 'foreign-1',
          conversationId: 'session-other',
          sessionId: 'session-other',
          outcome: 'Applied',
          occurredAt: '2026-12-18T04:43:06.000Z',
        }),
      );
    });
    expect(result.current.turns).toHaveLength(0);
    expect(result.current.mergeCompactionLifecycleTurns([])).toHaveLength(0);

    // 本会话（鲸鲸）的 completed 正常保留
    act(() => {
      result.current.handleCompactionLifecycleEvent(
        compactionEvent('context.compaction.completed', {
          compactionId: 'whale-done',
          conversationId: 'session-whale',
          sessionId: 'session-whale',
          outcome: 'Applied',
          occurredAt: '2026-12-18T04:43:06.000Z',
        }),
      );
    });
    expect(result.current.turns).toHaveLength(1);
    expect(result.current.mergeCompactionLifecycleTurns([])).toHaveLength(1);

    // 切换到 DSH 助手（CLI 智能体，无压缩记录）：鲸鲸的整理卡必须清空，绝不串台
    rerender({ agentId: 'dsh-cli', selectedSessionId: 'session-dsh' });
    expect(result.current.turns).toHaveLength(0);
    expect(result.current.mergeCompactionLifecycleTurns([])).toHaveLength(0);
    expect(result.current.compactionStatus).toBeNull();
  });
  it('preserves the measured summary budget and the returned snapshot for the drawer', () => {
    const { result } = renderHook(() => useCompactionHarness());
    act(() => result.current.handleCompactionLifecycleEvent(compactionEvent('context.compaction.failed', {
      reason: 'summary_over_budget', summaryAttempts: [{ summaryTokens: 12345 }], summaryBudgetTokens: 8192,
    })));
    const facts = () => (result.current.turns.at(-1) as any).assistant.timelineItems[0].compaction;
    expect(facts()).toMatchObject({ summaryTokens: 12345, summaryBudgetTokens: 8192 });
    act(() => result.current.handleCompactionLifecycleEvent(compactionEvent('context.compaction.completed', {
      compactionId: 'new', compaction: { outcome: 'Applied', summaryMarkdown: '摘要事实' },
    })));
    expect(facts().summaryMarkdown).toBe('摘要事实');
  });
});
