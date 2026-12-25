import { request } from '@umijs/max';

export type PasskeyInfo = {
  credentialId: string;
  displayName: string;
  createdAtUtc: string;
  lastUsedAtUtc?: string;
};

export type SecuritySummary = {
  totpEnabled: boolean;
  recoveryCodesRemaining: number;
  passkeys: PasskeyInfo[];
};

export type Setup = { otpAuthUri: string; manualKey: string };
type Challenge<T> = { challengeId: string; publicKey: T };

export const securitySummary = () =>
  request<SecuritySummary>('/api/account/security', { skipErrorHandler: true });

export function securityPost<T = { status: string }>(
  path: string,
  data: object,
  method: 'POST' | 'DELETE' = 'POST',
) {
  return request<T>(`/api/${path}`, { method, data, skipErrorHandler: true });
}

export const canUsePasskeys = () =>
  typeof window !== 'undefined' && window.isSecureContext &&
  typeof window.PublicKeyCredential?.parseRequestOptionsFromJSON === 'function' &&
  typeof window.PublicKeyCredential?.parseCreationOptionsFromJSON === 'function' &&
  typeof window.PublicKeyCredential.prototype.toJSON === 'function';

export function securityError(error: unknown): string {
  if (error instanceof DOMException) {
    if (error.name === 'InvalidStateError') return '这台设备已添加过通行密钥，请换一台设备再试。';
    if (error.name === 'SecurityError') return '浏览器无法验证当前网址，请从已配置的安全网址重新打开。';
    return '设备验证已取消或未完成，请重试或使用其他方式。';
  }
  const response = (error as { response?: { status: number; data?: { message?: string } } })?.response;
  if (response && response.status < 500 && typeof response.data?.message === 'string')
    return response.data.message;
  return '未能完成操作，请检查连接后重试。';
}

export async function registerPasskey(currentPassword: string, displayName: string) {
  const options = await securityPost<Challenge<PublicKeyCredentialCreationOptionsJSON>>(
    'account/passkeys/register/options', { currentPassword, displayName },
  );
  const credential = await navigator.credentials.create({
    publicKey: PublicKeyCredential.parseCreationOptionsFromJSON(options.publicKey),
  });
  if (!(credential instanceof PublicKeyCredential)) throw new DOMException('Cancelled', 'AbortError');
  return securityPost('account/passkeys/register/verify', {
    challengeId: options.challengeId, credential: credential.toJSON(),
  });
}

export async function passkeyLogin() {
  const options = await securityPost<Challenge<PublicKeyCredentialRequestOptionsJSON>>(
    'login/passkey/options', {},
  );
  const credential = await navigator.credentials.get({
    publicKey: PublicKeyCredential.parseRequestOptionsFromJSON(options.publicKey),
  });
  if (!(credential instanceof PublicKeyCredential)) throw new DOMException('Cancelled', 'AbortError');
  return securityPost<API.LoginResult>('login/passkey/verify', {
    challengeId: options.challengeId, credential: credential.toJSON(),
  });
}
