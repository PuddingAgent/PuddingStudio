import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import HostEnvironmentSection from './HostEnvironmentSection';

const mockGetHostMetrics = jest.fn();

jest.mock('./api', () => ({
  getHostMetrics: (...args: unknown[]) => mockGetHostMetrics(...args),
}));

const sampleSnapshot = {
  collectedAtUtc: '2026-12-28T12:00:00Z',
  platform: {
    osDescription: 'Microsoft Windows 11',
    osArchitecture: 'X64',
    processArchitecture: 'X64',
    frameworkDescription: '.NET 10.0',
    logicalProcessorCount: 16,
    uptimeSeconds: 7500,
  },
  cpu: {
    available: true,
    systemUsagePercent: 34.5,
    processUsagePercent: 2.3,
    logicalProcessorCount: 16,
    loadAverage1m: null,
    source: 'windows-get-system-times',
    unavailableReason: null,
  },
  memory: {
    available: true,
    totalBytes: 32 * 1024 * 1024 * 1024,
    availableBytes: 12 * 1024 * 1024 * 1024,
    usedBytes: 20 * 1024 * 1024 * 1024,
    usedPercent: 62.5,
    processWorkingSetBytes: 256 * 1024 * 1024,
    processPrivateMemoryBytes: 300 * 1024 * 1024,
    source: 'windows-global-memory-status',
    unavailableReason: null,
  },
  disks: {
    available: true,
    drives: [
      {
        name: 'C:\\',
        volumeLabel: 'System',
        driveFormat: 'NTFS',
        driveType: 'Fixed',
        totalBytes: 500 * 1024 * 1024 * 1024,
        freeBytes: 150 * 1024 * 1024 * 1024,
        usedBytes: 350 * 1024 * 1024 * 1024,
        usedPercent: 70.0,
        freePercent: 30.0,
        isLowSpace: false,
        alertReason: null,
      },
      {
        name: 'D:\\',
        volumeLabel: 'Data',
        driveFormat: 'NTFS',
        driveType: 'Fixed',
        totalBytes: 100 * 1024 * 1024 * 1024,
        freeBytes: 3 * 1024 * 1024 * 1024,
        usedBytes: 97 * 1024 * 1024 * 1024,
        usedPercent: 97.0,
        freePercent: 3.0,
        isLowSpace: true,
        alertReason: 'low-free-percent-and-bytes',
      },
    ],
    lowSpaceCount: 1,
    lowPercentThreshold: 10,
    lowFreeBytesThreshold: 5 * 1024 * 1024 * 1024,
    unavailableReason: null,
  },
  processes: {
    available: true,
    totalProcessCount: 145,
    sampledProcessCount: 145,
    topN: 10,
    sortBy: 'memory',
    currentProcessId: 4001,
    topProcesses: [
      {
        pid: 4001,
        name: 'PuddingAgent',
        workingSetBytes: 512 * 1024 * 1024,
        cpuPercent: 2.3,
        totalProcessorTimeSeconds: 18.5,
        startedAtUtc: '2026-12-28T10:00:00Z',
        isCurrentProcess: true,
      },
      {
        pid: 5002,
        name: 'dotnet-worker',
        workingSetBytes: 256 * 1024 * 1024,
        cpuPercent: 18.7,
        totalProcessorTimeSeconds: 95.0,
        startedAtUtc: '2026-12-28T09:00:00Z',
        isCurrentProcess: false,
      },
    ],
    topByMemory: [
      {
        pid: 4001,
        name: 'PuddingAgent',
        workingSetBytes: 512 * 1024 * 1024,
        cpuPercent: 2.3,
        totalProcessorTimeSeconds: 18.5,
        startedAtUtc: '2026-12-28T10:00:00Z',
        isCurrentProcess: true,
      },
      {
        pid: 5002,
        name: 'dotnet-worker',
        workingSetBytes: 256 * 1024 * 1024,
        cpuPercent: 18.7,
        totalProcessorTimeSeconds: 95.0,
        startedAtUtc: '2026-12-28T09:00:00Z',
        isCurrentProcess: false,
      },
    ],
    topByCpu: [
      {
        pid: 5002,
        name: 'dotnet-worker',
        workingSetBytes: 256 * 1024 * 1024,
        cpuPercent: 18.7,
        totalProcessorTimeSeconds: 95.0,
        startedAtUtc: '2026-12-28T09:00:00Z',
        isCurrentProcess: false,
      },
      {
        pid: 4001,
        name: 'PuddingAgent',
        workingSetBytes: 512 * 1024 * 1024,
        cpuPercent: 2.3,
        totalProcessorTimeSeconds: 18.5,
        startedAtUtc: '2026-12-28T10:00:00Z',
        isCurrentProcess: true,
      },
    ],
    unavailableReason: null,
  },
  warnings: [],
};

describe('HostEnvironmentSection', () => {
  beforeEach(() => {
    mockGetHostMetrics.mockReset();
  });

  it('renders CPU, memory, disk low-space alert, and process Top table', async () => {
    mockGetHostMetrics.mockResolvedValue(sampleSnapshot);

    render(<HostEnvironmentSection />);

    await waitFor(() => {
      expect(screen.getByTestId('host-cpu-percent').textContent).toContain('34.5%');
    });

    expect(screen.getByTestId('host-memory-percent').textContent).toContain('62.5%');
    expect(screen.getByText('1 个磁盘空间不足')).toBeTruthy();
    expect(screen.getByText('空间不足')).toBeTruthy();
    expect(screen.getByText('PuddingAgent')).toBeTruthy();
    expect(screen.getByText('当前进程')).toBeTruthy();
    expect(mockGetHostMetrics).toHaveBeenCalledWith({ topN: 10, sortBy: 'memory' });

    fireEvent.click(screen.getByText('按 CPU'));
    await waitFor(() => {
      expect(mockGetHostMetrics).toHaveBeenCalledWith({ topN: 10, sortBy: 'cpu' });
    });
  });

  it('shows graceful degradation notice when probes are unavailable', async () => {
    mockGetHostMetrics.mockResolvedValue({
      ...sampleSnapshot,
      cpu: {
        ...sampleSnapshot.cpu,
        available: false,
        systemUsagePercent: null,
        source: 'unavailable',
        unavailableReason: 'Probe not supported',
      },
      memory: {
        ...sampleSnapshot.memory,
        available: false,
        totalBytes: null,
        availableBytes: null,
        usedBytes: null,
        usedPercent: null,
        source: 'unavailable',
        unavailableReason: 'Memory unavailable',
      },
    });

    render(<HostEnvironmentSection />);

    await waitFor(() => {
      expect(
        screen.getByText('当前运行环境部分系统探针不可用，已自动降级展示可用指标。'),
      ).toBeTruthy();
    });
    expect(screen.getByTestId('host-cpu-percent').textContent).toContain('暂不可用');
    expect(screen.getByTestId('host-memory-percent').textContent).toContain(
      '物理内存探针暂不可用',
    );
  });

  it('displays warning alert when request fails without crashing', async () => {
    mockGetHostMetrics.mockRejectedValue(new Error('network timeout'));

    render(<HostEnvironmentSection />);

    await waitFor(() => {
      expect(screen.getByRole('alert')).toBeTruthy();
    });
  });
});
