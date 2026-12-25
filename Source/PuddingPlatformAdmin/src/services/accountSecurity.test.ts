import { request } from '@umijs/max';
import { passkeyLogin, registerPasskey, securityError } from './accountSecurity';

jest.mock('@umijs/max', () => ({ request: jest.fn() }));

const send = request as jest.Mock;

class TestCredential {
  static parseCreationOptionsFromJSON = jest.fn((value) => value);
  static parseRequestOptionsFromJSON = jest.fn((value) => value);
  toJSON() {
    return { id: 'credential', response: {} };
  }
}

describe('通行密钥', () => {
  const original = Object.getOwnPropertyDescriptor(window, 'PublicKeyCredential');
  const credentials = Object.getOwnPropertyDescriptor(navigator, 'credentials');
  const create = jest.fn();
  const get = jest.fn();

  beforeEach(() => {
    Object.defineProperty(window, 'PublicKeyCredential', {
      configurable: true, value: TestCredential,
    });
    Object.defineProperty(navigator, 'credentials', {
      configurable: true, value: { create, get },
    });
    send.mockResolvedValueOnce({ challengeId: 'ticket', publicKey: { challenge: 'nonce' } });
  });

  afterEach(() => {
    if (original) Object.defineProperty(window, 'PublicKeyCredential', original);
    else Reflect.deleteProperty(window, 'PublicKeyCredential');
    if (credentials) Object.defineProperty(navigator, 'credentials', credentials);
    else Reflect.deleteProperty(navigator, 'credentials');
    jest.resetAllMocks();
    TestCredential.parseCreationOptionsFromJSON.mockImplementation((value) => value);
    TestCredential.parseRequestOptionsFromJSON.mockImplementation((value) => value);
  });

  it('只在申请注册时提交当前密码', async () => {
    create.mockResolvedValueOnce(new TestCredential());
    await registerPasskey('current', 'laptop');
    expect(send.mock.calls[0][1].data).toEqual({ currentPassword: 'current', displayName: 'laptop' });
    expect(create).toHaveBeenCalledWith({ publicKey: { challenge: 'nonce' } });
    expect(send.mock.calls[1][0]).toBe('/api/account/passkeys/register/verify');
    expect(send.mock.calls[1][1].data).toEqual({
      challengeId: 'ticket', credential: new TestCredential().toJSON(),
    });
  });

  it('使用设备签名免输账号密码登录', async () => {
    get.mockResolvedValueOnce(new TestCredential());
    send.mockResolvedValueOnce({ status: 'ok' });
    await expect(passkeyLogin()).resolves.toEqual({ status: 'ok' });
    expect(send.mock.calls[0][1].data).toEqual({});
    expect(send.mock.calls[1][0]).toBe('/api/login/passkey/verify');
    expect(send.mock.calls[1][1].data.challengeId).toBe('ticket');
  });

  it('取消设备验证后不向后端提交，且不显示浏览器内部错误', async () => {
    const error = new DOMException('internal details', 'NotAllowedError');
    get.mockRejectedValueOnce(error);
    await expect(passkeyLogin()).rejects.toBe(error);
    expect(send).toHaveBeenCalledTimes(1);
    expect(securityError(error)).toContain('重试');
    expect(securityError(error)).not.toContain('internal details');
  });
});
