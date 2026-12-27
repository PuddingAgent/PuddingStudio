import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { App } from 'antd';
import * as React from 'react';
import {
  approveMobileEnrollment,
  createMobileEnrollment,
  getMobileEnrollmentWebStatus,
  listMyMobileDevices,
  revokeMyMobileDevice,
  setDeviceQrLogin,
} from '@/services/mobileApi';
import MobileDevicesCard from './MobileDevicesCard';

jest.mock('@/services/mobileApi', () => ({
  ...jest.requireActual('@/services/mobileApi'),
  listMyMobileDevices: jest.fn(),
  createMobileEnrollment: jest.fn(),
  getMobileEnrollmentWebStatus: jest.fn(),
  approveMobileEnrollment: jest.fn(),
  rejectMobileEnrollment: jest.fn(),
  revokeMyMobileDevice: jest.fn(),
  setDeviceQrLogin: jest.fn(),
}));

describe('MobileDevicesCard', () => {
  beforeEach(() => {
    jest.useFakeTimers();
    jest.clearAllMocks();
  });

  afterEach(() => {
    jest.useRealTimers();
  });

  it('只在明确确认后为所选手机开启或关闭扫码登录', async () => {
    (listMyMobileDevices as jest.Mock).mockResolvedValue(['A', 'B'].map((deviceId) => ({
      deviceId, deviceName: deviceId, status: 'active', platform: 'Android',
      keyAlgorithm: 'sm2', keyFingerprint: '11:22', qrLoginEnabled: false,
    })));
    (setDeviceQrLogin as jest.Mock).mockImplementation(async (deviceId, enabled) => ({
      deviceId, qrLoginEnabled: enabled,
    }));
    render(<App><MobileDevicesCard /></App>);
    const toggle = await screen.findByTestId('mobile-qr-login-A');
    fireEvent.click(toggle);
    expect(setDeviceQrLogin).not.toHaveBeenCalled();
    fireEvent.click(await screen.findByText('确认开启'));
    await screen.findByText('扫码登录已开启');
    expect(setDeviceQrLogin).toHaveBeenCalledWith('A', true);
    expect(screen.getByTestId('mobile-qr-login-B').textContent).toBe('开启扫码登录');
    fireEvent.click(toggle);
    fireEvent.click(await screen.findByText('确认关闭'));
    await waitFor(() => expect(screen.getAllByText('扫码登录已关闭')).toHaveLength(2));
    expect(setDeviceQrLogin).toHaveBeenLastCalledWith('A', false);
  });

  it('展示已绑定 SM2 设备并完成扫码 → 6 位核对码 → 确认授权流程', async () => {
    (listMyMobileDevices as jest.Mock).mockResolvedValue([
      {
        deviceId: 'dev_1',
        deviceName: 'Pixel 9 Pro',
        platform: 'Android',
        appVersion: '1.2.0',
        keyAlgorithm: 'sm2',
        keyFingerprint: 'A1:B2:C3:D4:E5:F6:07:18',
        status: 'active',
        online: true,
        lastSeenAtUtc: new Date().toISOString(),
        createdAtUtc: '2026-12-26T00:00:00Z',
      },
    ]);
    (createMobileEnrollment as jest.Mock).mockResolvedValue({
      v: 1,
      kind: 'pudding_device_enroll',
      server: 'https://pudding.morenote.top',
      enrollmentId: 'enr_100',
      challenge: 'nonce_abc',
      keyAlgorithm: 'sm2',
      expiresAtUtc: new Date(Date.now() + 120_000).toISOString(),
    });
    (getMobileEnrollmentWebStatus as jest.Mock).mockResolvedValue({
      enrollmentId: 'enr_100',
      status: 'claimed',
      verificationCode: '482910',
      deviceName: 'iPhone 16 Pro',
      platform: 'iOS',
      keyAlgorithm: 'sm2',
      keyFingerprint: '9C:10:4E:88:21:0A:11:22',
    });
    (approveMobileEnrollment as jest.Mock).mockResolvedValue({
      status: 'approved',
      deviceId: 'dev_2',
    });

    render(
      <App>
        <MobileDevicesCard />
      </App>,
    );

    expect(await screen.findByText('Pixel 9 Pro')).toBeTruthy();
    expect(screen.getByText('SM2')).toBeTruthy();
    expect(screen.getByText('A1:B2:C3:D4:E5:F6:07:18')).toBeTruthy();

    // 打开绑定弹窗
    fireEvent.click(screen.getByTestId('mobile-bind-open-btn'));
    expect(await screen.findByTestId('mobile-enroll-pending')).toBeTruthy();
    expect(createMobileEnrollment).toHaveBeenCalledTimes(1);

    // 推进 2s 轮询触发 claimed
    await act(async () => {
      jest.advanceTimersByTime(2100);
    });

    expect(await screen.findByTestId('mobile-enroll-claimed')).toBeTruthy();
    expect(screen.getByTestId('mobile-enroll-verification-code').textContent).toBe('482 910');
    expect(screen.getByText('iPhone 16 Pro')).toBeTruthy();

    // 点击确认授权
    fireEvent.click(screen.getByTestId('mobile-enroll-approve-btn'));
    await waitFor(() =>
      expect(approveMobileEnrollment).toHaveBeenCalledWith('enr_100'),
    );
    expect(await screen.findByText('绑定成功')).toBeTruthy();
    expect(setDeviceQrLogin).not.toHaveBeenCalled();
  });

  it('核对码超时后不再提供授权，并显示重新扫码入口', async () => {
    (listMyMobileDevices as jest.Mock).mockResolvedValue([]);
    (createMobileEnrollment as jest.Mock).mockResolvedValue({
      server: 'https://pudding.morenote.top', enrollmentId: 'short', challenge: 'nonce',
      expiresAtUtc: new Date(Date.now() + 5000).toISOString(),
    });
    (getMobileEnrollmentWebStatus as jest.Mock).mockResolvedValue({
      enrollmentId: 'short', status: 'claimed', verificationCode: '001234', keyAlgorithm: 'sm2',
    });
    render(<App><MobileDevicesCard /></App>);
    fireEvent.click(await screen.findByTestId('mobile-bind-open-btn'));
    await screen.findByTestId('mobile-enroll-pending');
    await act(async () => { jest.advanceTimersByTime(2100); });
    expect(await screen.findByText('001 234')).toBeTruthy();
    await act(async () => { jest.advanceTimersByTime(4000); });
    expect(screen.queryByTestId('mobile-enroll-approve-btn')).toBeNull();
    expect(screen.getByText(/二维码已过期/)).toBeTruthy();
  });

  it('点击吊销并确认后调用 revokeMyMobileDevice', async () => {
    (listMyMobileDevices as jest.Mock).mockResolvedValue([
      {
        deviceId: 'dev_9',
        deviceName: 'Mate 70',
        platform: 'HarmonyOS',
        keyAlgorithm: 'sm2',
        keyFingerprint: '11:22:33:44:55:66:77:88',
        status: 'active',
        online: false,
        createdAtUtc: '2026-12-26T00:00:00Z',
      },
    ]);
    (revokeMyMobileDevice as jest.Mock).mockResolvedValue(undefined);

    render(
      <App>
        <MobileDevicesCard />
      </App>,
    );

    const revokeBtn = await screen.findByTestId('mobile-device-revoke-dev_9');
    fireEvent.click(revokeBtn);
    const confirmBtn = await screen.findByText('确认吊销');
    fireEvent.click(confirmBtn);

    await waitFor(() =>
      expect(revokeMyMobileDevice).toHaveBeenCalledWith('dev_9'),
    );
  });
});
