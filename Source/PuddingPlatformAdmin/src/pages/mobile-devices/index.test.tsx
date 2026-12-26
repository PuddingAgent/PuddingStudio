import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { App } from 'antd';
import * as React from 'react';
import { useAccess } from '@umijs/max';
import {
  getAdminMobilePolicy,
  listAdminMobileDevices,
  revokeAdminMobileDevice,
  updateAdminMobilePolicy,
} from '@/services/mobileApi';
import MobileDevicesAdminPage from './index';

jest.mock('@umijs/max', () => ({
  useAccess: jest.fn(() => ({ canAdmin: true })),
}));

jest.mock('@ant-design/pro-components', () => ({
  PageContainer: ({
    children,
    title,
  }: {
    children?: import('react').ReactNode;
    title?: string;
  }) => (
    <div>
      <h1>{title}</h1>
      {children}
    </div>
  ),
}));

jest.mock('@/services/mobileApi', () => ({
  ...jest.requireActual('@/services/mobileApi'),
  listAdminMobileDevices: jest.fn(),
  revokeAdminMobileDevice: jest.fn(),
  getAdminMobilePolicy: jest.fn(),
  updateAdminMobilePolicy: jest.fn(),
}));

describe('MobileDevicesAdminPage', () => {
  beforeEach(() => {
    jest.clearAllMocks();
    (useAccess as jest.Mock).mockReturnValue({ canAdmin: true });
    (listAdminMobileDevices as jest.Mock).mockResolvedValue([
      {
        deviceId: 'adm_dev_1',
        userId: 'u_1',
        userName: 'admin',
        userDisplayName: '管理员',
        deviceName: 'Pixel 9 Pro',
        platform: 'Android',
        keyAlgorithm: 'sm2',
        keyFingerprint: 'AA:BB:CC:DD:EE:FF:00:11',
        status: 'active',
        online: true,
        lastIp: '10.0.0.8',
        lastSeenAtUtc: new Date().toISOString(),
        createdAtUtc: '2026-12-26T00:00:00Z',
      },
    ]);
    (getAdminMobilePolicy as jest.Mock).mockResolvedValue({
      enabled: true,
      qrLoginEnabled: true,
      defaultServerUrl: 'https://pudding.morenote.top',
      allowLegacyEd25519: false,
      accessTokenMinutes: 30,
      refreshTokenDays: 30,
      desktopEscalationDefaultSeconds: 60,
      appOfflineFeishuFallbackSeconds: 30,
    });
    (revokeAdminMobileDevice as jest.Mock).mockResolvedValue(undefined);
    (updateAdminMobilePolicy as jest.Mock).mockImplementation(async (p) => p);
  });

  it('非管理员展示 403 无权限结果', () => {
    (useAccess as jest.Mock).mockReturnValue({ canAdmin: false });
    render(
      <App>
        <MobileDevicesAdminPage />
      </App>,
    );
    expect(screen.getByText('403')).toBeTruthy();
    expect(listAdminMobileDevices).not.toHaveBeenCalled();
  });

  it('拒绝移动端无法使用的服务器地址', async () => {
    render(<App><MobileDevicesAdminPage /></App>);
    await screen.findByText('Pixel 9 Pro');
    fireEvent.click(screen.getByText('移动端接入与升级策略'));
    const input = await screen.findByPlaceholderText('https://pudding.morenote.top');
    for (const value of ['http://example.test', 'https://example.test/admin', 'https://example.test?x']) {
      fireEvent.change(input, { target: { value } });
      fireEvent.click(screen.getByTestId('admin-policy-save-btn'));
      expect(await screen.findByText(/请填写 HTTPS 地址/)).toBeTruthy();
    }
    expect(updateAdminMobilePolicy).not.toHaveBeenCalled();
  });

  it('管理员可查看全局设备台账、强制吊销并保存移动端接入策略', async () => {
    render(
      <App>
        <MobileDevicesAdminPage />
      </App>,
    );

    expect(await screen.findByText('Pixel 9 Pro')).toBeTruthy();
    expect(screen.getByText('SM2')).toBeTruthy();

    // 强制吊销
    fireEvent.click(screen.getByTestId('admin-revoke-device-adm_dev_1'));
    const confirmBtns = await screen.findAllByText('强制吊销');
    fireEvent.click(confirmBtns[confirmBtns.length - 1]);
    await waitFor(() =>
      expect(revokeAdminMobileDevice).toHaveBeenCalledWith('adm_dev_1'),
    );

    // 切换到策略页签并保存
    fireEvent.click(screen.getByText('移动端接入与升级策略'));
    const saveBtn = await screen.findByTestId('admin-policy-save-btn');
    fireEvent.click(saveBtn);
    await waitFor(() => expect(updateAdminMobilePolicy).toHaveBeenCalledTimes(1));
  });
});
