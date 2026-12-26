import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import { createQrLogin, getQrLoginStatus } from '@/services/mobileApi';
import QrLoginPanel from './QrLoginPanel';

jest.mock('@/services/mobileApi', () => ({
  ...jest.requireActual('@/services/mobileApi'),
  createQrLogin: jest.fn(),
  getQrLoginStatus: jest.fn(),
}));

describe('QrLoginPanel', () => {
  beforeEach(() => {
    jest.useFakeTimers();
    jest.clearAllMocks();
  });

  afterEach(() => {
    jest.useRealTimers();
  });

  it('生成 90s 二维码并在手机扫码确认后自动回调 onAuthenticated', async () => {
    const onAuthenticated = jest.fn();
    const onBack = jest.fn();

    (createQrLogin as jest.Mock).mockResolvedValue({
      v: 1,
      kind: 'pudding_web_login',
      server: 'https://pudding.morenote.top',
      loginId: 'qrl_42',
      challenge: 'ch_xyz',
      expiresAtUtc: new Date(Date.now() + 90_000).toISOString(),
    });
    (getQrLoginStatus as jest.Mock).mockResolvedValue({
      loginId: 'qrl_42',
      status: 'confirmed',
      token: 'jwt_sm2_token',
      deviceName: 'Pixel 9 Pro',
    });

    render(
      <QrLoginPanel
        onAuthenticated={onAuthenticated}
        onBackToPassword={onBack}
      />,
    );

    expect(await screen.findByTestId('qr-login-countdown')).toBeTruthy();
    expect(createQrLogin).toHaveBeenCalledTimes(1);

    await act(async () => {
      jest.advanceTimersByTime(2100);
    });

    await waitFor(() =>
      expect(onAuthenticated).toHaveBeenCalledWith('jwt_sm2_token'),
    );
    expect(screen.getByTestId('qr-login-confirmed')).toBeTruthy();
  });

  it('手机端拒绝后展示提示并允许返回账号密码登录', async () => {
    const onBack = jest.fn();
    (createQrLogin as jest.Mock).mockResolvedValue({
      v: 1,
      kind: 'pudding_web_login',
      server: 'https://pudding.morenote.top',
      loginId: 'qrl_99',
      challenge: 'ch_99',
      expiresAtUtc: new Date(Date.now() + 90_000).toISOString(),
    });
    (getQrLoginStatus as jest.Mock).mockResolvedValue({
      loginId: 'qrl_99',
      status: 'rejected',
    });

    render(
      <QrLoginPanel
        onAuthenticated={jest.fn()}
        onBackToPassword={onBack}
      />,
    );

    expect(await screen.findByTestId('qr-login-countdown')).toBeTruthy();

    await act(async () => {
      jest.advanceTimersByTime(2100);
    });

    expect(await screen.findByText('手机端已拒绝本次扫码登录请求')).toBeTruthy();
    fireEvent.click(screen.getByTestId('qr-login-back-btn'));
    expect(onBack).toHaveBeenCalledTimes(1);
  });
});
