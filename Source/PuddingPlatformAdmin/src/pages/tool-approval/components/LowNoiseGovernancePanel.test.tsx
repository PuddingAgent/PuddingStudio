import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import {
  dismissApprovalHotspot,
  listApprovalHotspots,
  listToolApprovalLeases,
  promoteApprovalHotspot,
  revokeToolApprovalLease,
} from '@/services/mobileApi';
import { getToolApprovalStats } from '@/services/platform/api';
import LowNoiseGovernancePanel, {
  computeAutoAllowRate,
} from './LowNoiseGovernancePanel';

jest.mock('@/services/mobileApi', () => ({
  ...jest.requireActual('@/services/mobileApi'),
  listApprovalHotspots: jest.fn(),
  promoteApprovalHotspot: jest.fn(),
  dismissApprovalHotspot: jest.fn(),
  listToolApprovalLeases: jest.fn(),
  revokeToolApprovalLease: jest.fn(),
}));

jest.mock('@/services/platform/api', () => ({
  ...jest.requireActual('@/services/platform/api'),
  getToolApprovalStats: jest.fn(),
}));

describe('LowNoiseGovernancePanel', () => {
  beforeEach(() => {
    jest.clearAllMocks();
    (getToolApprovalStats as jest.Mock).mockResolvedValue({
      ticketSubmittedCount: 100,
      ticketApprovedCount: 30,
      ticketDeniedCount: 5,
      ticketNeedHumanCount: 15,
      allowlistHitCount: 50,
      allowlistRuleCount: 20,
      enabledAllowlistRuleCount: 18,
      builtInAllowlistRuleCount: 10,
      dynamicAllowlistRuleCount: 10,
    });
    (listApprovalHotspots as jest.Mock).mockResolvedValue([
      {
        hotspotId: 'hs_1',
        workspaceId: 'default',
        toolName: 'shell',
        scope: 'pnpm test',
        manualApproveCount: 6,
        status: 'active',
      },
    ]);
    (listToolApprovalLeases as jest.Mock).mockResolvedValue([
      {
        leaseId: 'lease_1',
        workspaceId: 'default',
        agentName: '前端助手',
        toolName: 'shell',
        scopePattern: 'pnpm run *',
        leaseScope: 'agent_workspace_tool',
        expiresAtUtc: new Date(Date.now() + 25 * 60_000).toISOString(),
        createdAtUtc: '2026-12-26T09:00:00Z',
      },
    ]);
  });

  it('正确计算自动放行率', () => {
    expect(
      computeAutoAllowRate({
        ticketSubmittedCount: 10,
        ticketApprovedCount: 30,
        ticketDeniedCount: 5,
        ticketNeedHumanCount: 15,
        allowlistHitCount: 50,
        allowlistRuleCount: 10,
        enabledAllowlistRuleCount: 10,
        builtInAllowlistRuleCount: 5,
        dynamicAllowlistRuleCount: 5,
      }),
    ).toBe(80);
  });

  it('支持一键收编白名单、忽略热点与提前回收临时租约', async () => {
    const onRulePromoted = jest.fn();
    (promoteApprovalHotspot as jest.Mock).mockResolvedValue({ ruleId: 'r_new' });
    (dismissApprovalHotspot as jest.Mock).mockResolvedValue({ status: 'dismissed' });
    (revokeToolApprovalLease as jest.Mock).mockResolvedValue(undefined);

    render(<LowNoiseGovernancePanel onRulePromoted={onRulePromoted} />);

    expect(await screen.findByTestId('approval-hotspot-hs_1')).toBeTruthy();

    // 收编白名单
    fireEvent.click(screen.getByTestId('promote-hotspot-hs_1'));
    await waitFor(() =>
      expect(promoteApprovalHotspot).toHaveBeenCalledWith({
        hotspotId: 'hs_1',
        scope: 'pnpm test',
        workspaceId: 'default',
      }),
    );
    expect(onRulePromoted).toHaveBeenCalledTimes(1);

    // 等待收编状态释放后再忽略热点
    await waitFor(() => {
      const btn = screen.getByTestId('dismiss-hotspot-hs_1') as HTMLButtonElement;
      expect(btn.disabled).toBe(false);
      expect(btn.className).not.toContain('ant-btn-loading');
    });
    fireEvent.click(screen.getByTestId('dismiss-hotspot-hs_1'));
    await waitFor(() =>
      expect(dismissApprovalHotspot).toHaveBeenCalledWith('hs_1'),
    );

    // 提前回收租约
    fireEvent.click(screen.getByTestId('revoke-lease-lease_1'));
    const confirmBtn = await screen.findByText('确认回收');
    fireEvent.click(confirmBtn);
    await waitFor(() =>
      expect(revokeToolApprovalLease).toHaveBeenCalledWith('lease_1'),
    );
  });
});
