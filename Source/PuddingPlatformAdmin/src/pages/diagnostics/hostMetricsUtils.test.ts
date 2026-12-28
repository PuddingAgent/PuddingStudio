import {
  formatBytes,
  formatPercent,
  formatProcessStartTime,
  formatUptime,
  getDiskProgressStatus,
  getUsageStrokeColor,
} from './hostMetricsUtils';

describe('hostMetricsUtils', () => {
  it('formats bytes cleanly across units', () => {
    expect(formatBytes(null)).toBe('-');
    expect(formatBytes(undefined)).toBe('-');
    expect(formatBytes(-1)).toBe('-');
    expect(formatBytes(0)).toBe('0 B');
    expect(formatBytes(512)).toBe('512 B');
    expect(formatBytes(1024)).toBe('1.0 KB');
    expect(formatBytes(1536 * 1024)).toBe('1.5 MB');
    expect(formatBytes(16 * 1024 * 1024 * 1024)).toBe('16.0 GB');
    expect(formatBytes(250 * 1024 * 1024 * 1024)).toBe('250 GB');
  });

  it('formats percentages and clamps out-of-range inputs', () => {
    expect(formatPercent(null)).toBe('-');
    expect(formatPercent(0)).toBe('0.0%');
    expect(formatPercent(42.56)).toBe('42.6%');
    expect(formatPercent(120)).toBe('100.0%');
    expect(formatPercent(-5)).toBe('0.0%');
  });

  it('formats uptime durations into compact Chinese text', () => {
    expect(formatUptime(null)).toBe('-');
    expect(formatUptime(120)).toBe('2分钟');
    expect(formatUptime(3 * 3600 + 15 * 60)).toBe('3小时 15分钟');
    expect(formatUptime(2 * 86400 + 5 * 3600 + 9 * 60)).toBe('2天 5小时 9分钟');
  });

  it('formats ISO timestamps safely', () => {
    expect(formatProcessStartTime(null)).toBe('-');
    expect(formatProcessStartTime('not-a-date')).toBe('-');
    expect(formatProcessStartTime('2026-12-28T10:20:30Z')).toMatch(
      /^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$/,
    );
  });

  it('selects stroke colors and disk progress statuses by thresholds', () => {
    expect(getUsageStrokeColor(null)).toBe('#9ca3af');
    expect(getUsageStrokeColor(30)).toBe('#22c55e');
    expect(getUsageStrokeColor(80)).toBe('#f59e0b');
    expect(getUsageStrokeColor(95)).toBe('#ef4444');

    expect(getDiskProgressStatus({ isLowSpace: true, usedPercent: 60 })).toBe('exception');
    expect(getDiskProgressStatus({ isLowSpace: false, usedPercent: 92 })).toBe('exception');
    expect(getDiskProgressStatus({ isLowSpace: false, usedPercent: 78 })).toBe('active');
    expect(getDiskProgressStatus({ isLowSpace: false, usedPercent: 40 })).toBe('normal');
  });
});
