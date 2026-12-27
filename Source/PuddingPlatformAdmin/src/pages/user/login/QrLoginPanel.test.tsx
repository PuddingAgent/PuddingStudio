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

  it('未启用时说明绑定与开启步骤，只请求一次，提供密码登录入口', async () => {
    (createQrLogin as jest.Mock).mockRejectedValue({ response: { status: 403 } });
    const back = jest.fn();
    render(
      <React.StrictMode>
        <QrLoginPanel onAuthenticated={jest.fn()} onBackToPassword={back} />
      </React.StrictMode>,
    );
    await screen.findByText(/绑定手机并开启扫码登录/);
    await act(async () => { jest.advanceTimersByTime(10000); });
    expect(createQrLogin).toHaveBeenCalledTimes(1);
    expect(getQrLoginStatus).not.toHaveBeenCalled();
    expect(screen.queryByText('重试生成二维码')).toBeNull();
    fireEvent.click(screen.getByTestId('qr-login-back-btn'));
    expect(back).toHaveBeenCalledTimes(1);
  });

  it.each([401, 403, 404, 429])('轮询返回 %s 时停止重复请求并清除旧码', async (status) => {
    (createQrLogin as jest.Mock).mockResolvedValue({
      loginId: 'revoked', expiresAtUtc: new Date(Date.now() + 90000).toISOString(),
    });
    (getQrLoginStatus as jest.Mock).mockRejectedValue({ response: { status } });
    const complete = jest.fn();
    render(<QrLoginPanel onAuthenticated={complete} onBackToPassword={jest.fn()} />);
    await screen.findByTestId('qr-login-countdown');
    await act(async () => { jest.advanceTimersByTime(2100); });
    await act(async () => { jest.advanceTimersByTime(10000); });
    expect(getQrLoginStatus).toHaveBeenCalledTimes(1);
    expect(screen.queryByTestId('qr-login-countdown')).toBeNull();
    expect(complete).not.toHaveBeenCalled();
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

  it('慢请求跨过轮询间隔和父级重渲染时仅兑换一次', async () => {
    const complete = jest.fn();
    let confirm!: (result: unknown) => void;
    (createQrLogin as jest.Mock).mockResolvedValue({
      loginId: 'slow', expiresAtUtc: new Date(Date.now() + 90000).toISOString(),
    });
    (getQrLoginStatus as jest.Mock).mockImplementation(() => new Promise(resolve => { confirm = resolve; }));
    const view = render(<QrLoginPanel onAuthenticated={jest.fn()} onBackToPassword={jest.fn()} />);
    await screen.findByTestId('qr-login-countdown');
    await act(async () => { jest.advanceTimersByTime(2100); });
    view.rerender(<QrLoginPanel onAuthenticated={complete} onBackToPassword={jest.fn()} />);
    await act(async () => { jest.advanceTimersByTime(4100); });
    expect(getQrLoginStatus).toHaveBeenCalledTimes(1);
    await act(async () => { confirm({ status: 'confirmed', token: 'issued' }); });
    expect(complete).toHaveBeenCalledWith('issued');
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
