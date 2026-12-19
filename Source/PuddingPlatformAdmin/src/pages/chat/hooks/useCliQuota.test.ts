import { act, renderHook, waitFor } from '@testing-library/react';
import { getCliQuota } from '@/services/platform/api';
import { resetCliQuotaStoreForTest, useCliQuota } from './useCliQuota';

type CliQuotaDto = import('@/services/platform/api').CliQuotaDto;

jest.mock('@/services/platform/api', () => ({
  getCliQuota: jest.fn(),
}));

const mockedGetCliQuota = getCliQuota as jest.Mock;

function quotaDto(pct = 11, overrides: Partial<CliQuotaDto> = {}): CliQuotaDto {
  return {
    tool: 'agy',
    driver: 'antigravity',
    isAvailable: true,
    groups: [
      {
        groupName: 'Gemini Models',
        limits: [
          {
            window: 'Weekly Limit Remaining',
            windowKind: 'weekly',
            remainingPercent: pct,
            isDisabled: false,
            resetAtUtc: '2026-12-21T06:03:56Z',
          },
        ],
      },
    ],
    queriedAtUtc: '2026-12-19T05:00:00Z',
    cacheExpiresAtUtc: '2026-12-19T05:03:00Z',
    fromCache: false,
    error: null,
    errorCode: null,
    ...overrides,
  };
}

describe('useCliQuota', () => {
  beforeEach(() => {
    jest.clearAllMocks();
    resetCliQuotaStoreForTest();
  });

  it('fetches on mount and triggers forced refresh when refreshSignal increments (turn completion)', async () => {
    mockedGetCliQuota.mockResolvedValueOnce(quotaDto(11));

    const { result, rerender } = renderHook(
      ({ signal }) => useCliQuota('antigravity', true, { refreshSignal: signal }),
      { initialProps: { signal: 0 } },
    );

    await waitFor(() =>
      expect(result.current.groups?.[0]?.limits[0]?.remainingPercent).toBe(11),
    );
    expect(mockedGetCliQuota).toHaveBeenCalledWith('agy', false);

    // 模拟 Agent 跑完一轮任务：refreshSignal 0 → 1，自动以 refresh=true 刷新
    mockedGetCliQuota.mockResolvedValueOnce(quotaDto(9));
    rerender({ signal: 1 });

    await waitFor(() =>
      expect(result.current.groups?.[0]?.limits[0]?.remainingPercent).toBe(9),
    );
    expect(mockedGetCliQuota).toHaveBeenLastCalledWith('agy', true);
    expect(mockedGetCliQuota).toHaveBeenCalledTimes(2);
  });

  it('syncs refreshed quota across subscribers (ChatMain + AgentProfilePopover)', async () => {
    mockedGetCliQuota.mockResolvedValueOnce(quotaDto(22));
    const hookA = renderHook(() => useCliQuota('agy', true));
    const hookB = renderHook(() =>
      useCliQuota('antigravity', true, { enablePolling: false }),
    );

    await waitFor(() =>
      expect(hookA.result.current.groups?.[0]?.limits[0]?.remainingPercent).toBe(22),
    );
    expect(hookB.result.current.groups?.[0]?.limits[0]?.remainingPercent).toBe(22);

    mockedGetCliQuota.mockResolvedValueOnce(quotaDto(15));
    await act(async () => {
      await hookA.result.current.refresh(true);
    });

    await waitFor(() =>
      expect(hookB.result.current.groups?.[0]?.limits[0]?.remainingPercent).toBe(15),
    );
  });

  it('degrades to undefined groups without fabricating on error', async () => {
    mockedGetCliQuota.mockRejectedValueOnce(new Error('网络异常'));
    const { result } = renderHook(() => useCliQuota('agy', true));

    await waitFor(() => expect(result.current.errorText).toBe('网络异常'));
    expect(result.current.groups).toBeUndefined();
    expect(result.current.loading).toBe(false);
  });

  it('does not fetch for unsupported tools', () => {
    const { result } = renderHook(() => useCliQuota('codex', true));
    expect(mockedGetCliQuota).not.toHaveBeenCalled();
    expect(result.current.groups).toBeUndefined();
  });
});
