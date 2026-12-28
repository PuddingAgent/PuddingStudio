import {
  CheckCircleFilled,
  MobileOutlined,
  ReloadOutlined,
  SafetyCertificateOutlined,
} from '@ant-design/icons';
import { Alert, Button, Flex, QRCode, Spin, Typography } from 'antd';
import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { securityError } from '@/services/accountSecurity';
import {
  createQrLogin,
  getQrLoginStatus,
  type QrLoginStartPayload,
  type QrLoginStatus,
} from '@/services/mobileApi';

const { Text } = Typography;

const QR_LOGIN_POLL_MS = 2000;

function httpStatus(error: unknown) {
  return (error as { response?: { status?: number } })?.response?.status;
}

function qrLoginError(error: unknown, polling = false) {
  const status = httpStatus(error);
  switch (status) {
    case 401:
      return polling
        ? '当前浏览器无法继续验证，请允许使用 Cookie 后重新生成二维码。'
        : '服务器拒绝了扫码请求，请先用账号密码登录，或联系管理员检查访问设置。';
    case 403:
      return '扫码登录未启用。请先用账号密码登录，在「账号安全」绑定手机并开启扫码登录。如果仍无法开启，请联系管理员。';
    case 404:
    case 409:
      return polling
        ? '二维码已失效，请重新生成或使用账号密码登录。'
        : '此站点暂不支持扫码登录，请使用账号密码登录。';
    case 429:
      return '扫码请求过于频繁，请稍后重试或使用账号密码登录。';
    default:
      return undefined;
  }
}

export interface QrLoginPanelProps {
  disabled?: boolean;
  onAuthenticated: (token: string) => void | Promise<void>;
  onBackToPassword: () => void;
}

export const QrLoginPanel: React.FC<QrLoginPanelProps> = ({
  disabled,
  onAuthenticated,
  onBackToPassword,
}) => {
  const [payload, setPayload] = useState<QrLoginStartPayload | null>(null);
  const [status, setStatus] = useState<QrLoginStatus>('pending');
  const [deviceName, setDeviceName] = useState<string>();
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState('');
  const [unavailable, setUnavailable] = useState(false);
  const [secondsLeft, setSecondsLeft] = useState(90);

  const consumedRef = useRef(false);
  const authenticated = useRef(onAuthenticated);
  useEffect(() => { authenticated.current = onAuthenticated; }, [onAuthenticated]);
  const pollTimerRef = useRef<number | null>(null);

  const stopPolling = useCallback(() => {
    if (pollTimerRef.current !== null) {
      window.clearInterval(pollTimerRef.current);
      pollTimerRef.current = null;
    }
  }, []);

  const startQrLogin = useCallback(async () => {
    stopPolling();
    consumedRef.current = false;
    setPayload(null);
    setLoading(true);
    setError('');
    setUnavailable(false);
    setStatus('pending');
    setDeviceName(undefined);
    try {
      const next = await createQrLogin();
      setPayload(next);
      const parsed = Date.parse(next.expiresAtUtc);
      const left = Number.isFinite(parsed)
        ? Math.max(0, Math.ceil((parsed - Date.now()) / 1000))
        : 90;
      setSecondsLeft(left);
    } catch (e) {
      setPayload(null);
      setError(qrLoginError(e) ?? securityError(e));
      setUnavailable(httpStatus(e) === 403);
    } finally {
      setLoading(false);
    }
  }, [stopPolling]);

  useEffect(() => {
    // Only the active mount should issue a one-time challenge in Strict Mode.
    let active = true;
    void Promise.resolve().then(() => {
      if (active) void startQrLogin();
    });
    return () => {
      active = false;
      stopPolling();
    };
  }, [startQrLogin, stopPolling]);

  // 90s 倒计时
  useEffect(() => {
    if (!payload || status !== 'pending') return;
    const tick = () => {
      const parsed = Date.parse(payload.expiresAtUtc);
      if (!Number.isFinite(parsed)) return;
      const left = Math.max(0, Math.ceil((parsed - Date.now()) / 1000));
      setSecondsLeft(left);
      if (left <= 0) {
        setStatus('expired');
      }
    };
    tick();
    const timer = window.setInterval(tick, 1000);
    return () => window.clearInterval(timer);
  }, [payload, status]);

  // 轮询登录状态
  useEffect(() => {
    if (!payload || status !== 'pending') {
      stopPolling();
      return;
    }

    let cancelled = false;
    let pending = false;
    const poll = async () => {
      // The successful response redeems the browser token exactly once.
      if (pending || consumedRef.current) return;
      pending = true;
      try {
        const res = await getQrLoginStatus(payload.loginId);
        if (cancelled) return;
        if (res.deviceName) setDeviceName(res.deviceName);
        if (res.status === 'confirmed' && res.token) {
          stopPolling();
          setStatus('confirmed');
          if (!consumedRef.current) {
            consumedRef.current = true;
            await authenticated.current(res.token);
          }
          return;
        }
        if (
          res.status === 'rejected' ||
          res.status === 'expired' ||
          res.status === 'consumed'
        ) {
          stopPolling();
          setStatus(res.status);
          if (res.message) setError(res.message);
        }
      } catch (e) {
        if (cancelled || consumedRef.current) return;
        const reason = qrLoginError(e, true);
        if (!reason) return; // Transient network failures can recover on the next poll.
        stopPolling();
        setPayload(null);
        setError(reason);
        setUnavailable(httpStatus(e) === 403);
      } finally {
        pending = false;
      }
    };

    pollTimerRef.current = window.setInterval(() => {
      void poll();
    }, QR_LOGIN_POLL_MS);

    return () => {
      cancelled = true;
      stopPolling();
    };
  }, [payload, status, stopPolling]);

  const qrValue = useMemo(() => (payload ? JSON.stringify(payload) : ''), [payload]);
  const expired = status === 'expired' || status === 'consumed' || (status === 'pending' && secondsLeft <= 0);

  return (
    <Flex
      vertical
      align="center"
      gap={14}
      data-testid="qr-login-panel"
      style={{ paddingTop: 4 }}
    >
      {error && (
        <Alert
          type="error"
          showIcon
          message={error}
          style={{ width: '100%' }}
        />
      )}

      {loading ? (
        <Flex vertical align="center" gap={10} style={{ padding: '28px 0' }}>
          <Spin size="large" />
          <Text type="secondary">正在生成登录二维码…</Text>
        </Flex>
      ) : status === 'confirmed' ? (
        <Flex
          vertical
          align="center"
          gap={10}
          style={{ padding: '24px 0' }}
          data-testid="qr-login-confirmed"
        >
          <CheckCircleFilled style={{ fontSize: 36, color: '#52c41a' }} />
          <Text strong>
            {deviceName
              ? `「${deviceName}」已确认登录`
              : '已扫码确认，正在进入工作台…'}
          </Text>
          <Text type="secondary">正在验证设备，请稍候…</Text>
        </Flex>
      ) : status === 'rejected' ? (
        <Flex vertical align="center" gap={12} style={{ width: '100%' }}>
          <Alert
            type="warning"
            showIcon
            message="手机端已拒绝本次扫码登录请求"
            style={{ width: '100%' }}
          />
          <Button
            type="primary"
            icon={<ReloadOutlined />}
            onClick={() => void startQrLogin()}
            disabled={disabled}
          >
            重新生成二维码
          </Button>
        </Flex>
      ) : payload ? (
        <>
          <Text type="secondary" style={{ textAlign: 'center', fontSize: 13 }}>
            <SafetyCertificateOutlined style={{ marginRight: 6 }} />
            用已开启扫码登录的 <strong>PuddingMobile</strong> 扫码，在手机上确认登录
          </Text>
          <QRCode
            value={qrValue}
            size={196}
            bgColor="#ffffff"
            color="#171827"
            status={expired ? 'expired' : 'active'}
            onRefresh={() => void startQrLogin()}
          />
          <Text
            type={expired ? 'danger' : 'secondary'}
            style={{ fontSize: 12 }}
            data-testid="qr-login-countdown"
          >
            {expired
              ? status === 'consumed'
                ? '二维码已使用，若未登录请重新生成'
                : '二维码已过期，请点击刷新重新生成'
              : `有效期剩余 ${secondsLeft} 秒`}
          </Text>
          {expired && (
            <Button
              size="small"
              icon={<ReloadOutlined />}
              onClick={() => void startQrLogin()}
              disabled={disabled}
            >
              刷新二维码
            </Button>
          )}
        </>
      ) : unavailable ? null : (
        <Button
          type="primary"
          icon={<ReloadOutlined />}
          onClick={() => void startQrLogin()}
          disabled={disabled}
        >
          重试生成二维码
        </Button>
      )}

      <Button
        type="link"
        icon={<MobileOutlined />}
        disabled={disabled}
        onClick={onBackToPassword}
        data-testid="qr-login-back-btn"
      >
        返回账号密码登录
      </Button>
    </Flex>
  );
};

export default QrLoginPanel;
