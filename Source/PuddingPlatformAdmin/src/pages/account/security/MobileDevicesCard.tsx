import {
  CheckCircleFilled,
  CloseCircleOutlined,
  CopyOutlined,
  DeleteOutlined,
  MobileOutlined,
  PlusOutlined,
  ReloadOutlined,
  SafetyCertificateOutlined,
} from '@ant-design/icons';
import {
  Alert,
  App,
  Badge,
  Button,
  Card,
  Collapse,
  Descriptions,
  Empty,
  Flex,
  Modal,
  Popconfirm,
  QRCode,
  Result,
  Space,
  Spin,
  Tag,
  Typography,
  theme,
} from 'antd';
import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  approveMobileEnrollment,
  createMobileEnrollment,
  getMobileEnrollmentWebStatus,
  listMyMobileDevices,
  rejectMobileEnrollment,
  revokeMyMobileDevice,
  setDeviceQrLogin,
  type MobileDeviceDto,
  type MobileEnrollmentPayload,
  type MobileEnrollmentWebStatus,
} from '@/services/mobileApi';
import { securityError } from '@/services/accountSecurity';

const { Text, Paragraph } = Typography;

const ENROLLMENT_POLL_INTERVAL_MS = 2000;

export function formatVerificationCode(code?: string): string {
  if (!code) return '--- ---';
  const clean = code.replace(/\s+/g, '');
  if (clean.length === 6) {
    return `${clean.slice(0, 3)} ${clean.slice(3)}`;
  }
  return clean;
}

export function formatRelativeHeartbeat(iso?: string): string {
  if (!iso) return '尚未上报';
  const ts = Date.parse(iso);
  if (!Number.isFinite(ts)) return iso;
  const diffSec = Math.max(0, Math.floor((Date.now() - ts) / 1000));
  if (diffSec < 60) return `${diffSec} 秒前`;
  if (diffSec < 3600) return `${Math.floor(diffSec / 60)} 分钟前`;
  if (diffSec < 86400) return `${Math.floor(diffSec / 3600)} 小时前`;
  return new Date(ts).toLocaleString();
}

export function formatAlgorithmTag(algorithm?: string): {
  label: string;
  color: string;
  legacy: boolean;
} {
  const normalized = (algorithm || 'sm2').toLowerCase();
  if (normalized === 'sm2') {
    return { label: 'SM2', color: 'geekblue', legacy: false };
  }
  return {
    label: `${algorithm || '旧算法'}（待升级）`,
    color: 'warning',
    legacy: true,
  };
}

export const MobileDevicesCard: React.FC = () => {
  const { token } = theme.useToken();
  const { message } = App.useApp();

  const [devices, setDevices] = useState<MobileDeviceDto[]>([]);
  const [loading, setLoading] = useState(true);
  const [loadError, setLoadError] = useState('');
  const [revokingId, setRevokingId] = useState<string | null>(null);
  const [changingLogin, setChangingLogin] = useState<string | null>(null);

  const changeDeviceLogin = async (device: MobileDeviceDto) => {
    if (changingLogin) return;
    setChangingLogin(device.deviceId);
    try {
      const saved = await setDeviceQrLogin(device.deviceId, !device.qrLoginEnabled);
      setDevices((items) => items.map((item) =>
        item.deviceId === saved.deviceId
          ? { ...item, qrLoginEnabled: saved.qrLoginEnabled }
          : item,
      ));
      message.success(saved.qrLoginEnabled ? '已开启此手机的扫码登录' : '已关闭此手机的扫码登录');
    } catch (error) {
      const status = (error as { response?: { status?: number } })?.response?.status;
      message.error(status === 403
        ? '暂时无法开启，请在网页中登录并联系管理员检查扫码登录设置。'
        : '未能更新扫码登录设置，请刷新设备列表后重试。');
      await loadDevices();
    } finally {
      setChangingLogin(null);
    }
  };

  // 绑定弹窗状态
  const [modalOpen, setModalOpen] = useState(false);
  const [creating, setCreating] = useState(false);
  const [modalError, setModalError] = useState('');
  const [enrollment, setEnrollment] = useState<MobileEnrollmentPayload | null>(null);
  const [webStatus, setWebStatus] = useState<MobileEnrollmentWebStatus | null>(null);
  const [secondsLeft, setSecondsLeft] = useState(120);
  const [deciding, setDeciding] = useState<'approve' | 'reject' | null>(null);

  const pollTimerRef = useRef<number | null>(null);

  const loadDevices = useCallback(async () => {
    setLoading(true);
    setLoadError('');
    try {
      const list = await listMyMobileDevices();
      setDevices(list);
    } catch (error) {
      setLoadError(securityError(error));
    } finally {
      setLoading(false);
    }
  }, []);

  useEffect(() => {
    void loadDevices();
  }, [loadDevices]);

  const stopPolling = useCallback(() => {
    if (pollTimerRef.current !== null) {
      window.clearInterval(pollTimerRef.current);
      pollTimerRef.current = null;
    }
  }, []);

  const startEnrollment = useCallback(async () => {
    stopPolling();
    setCreating(true);
    setModalError('');
    setWebStatus(null);
    setEnrollment(null);
    try {
      const payload = await createMobileEnrollment();
      setEnrollment(payload);
      const parsed = Date.parse(payload.expiresAtUtc);
      const initialSec = Number.isFinite(parsed)
        ? Math.max(0, Math.ceil((parsed - Date.now()) / 1000))
        : 120;
      setSecondsLeft(initialSec);
    } catch (error) {
      setModalError(securityError(error));
    } finally {
      setCreating(false);
    }
  }, [stopPolling]);

  const openBindModal = () => {
    setModalOpen(true);
    void startEnrollment();
  };

  const closeBindModal = () => {
    stopPolling();
    setModalOpen(false);
    setEnrollment(null);
    setWebStatus(null);
    setModalError('');
    setDeciding(null);
  };

  // 120s 倒计时
  useEffect(() => {
    if (!modalOpen || !enrollment) return;
    if (
      webStatus?.status === 'approved' ||
      webStatus?.status === 'rejected' ||
      webStatus?.status === 'expired'
    ) {
      return;
    }

    const computeLeft = () => {
      const parsed = Date.parse(enrollment.expiresAtUtc);
      if (!Number.isFinite(parsed)) return;
      const left = Math.max(0, Math.ceil((parsed - Date.now()) / 1000));
      setSecondsLeft(left);
    };

    computeLeft();
    const timer = window.setInterval(computeLeft, 1000);
    return () => window.clearInterval(timer);
  }, [modalOpen, enrollment, webStatus?.status]);

  const isExpired =
    webStatus?.status === 'expired' ||
    (!!enrollment &&
      secondsLeft <= 0 &&
      webStatus?.status !== 'approved' &&
      webStatus?.status !== 'rejected');

  // 轮询 web-status
  useEffect(() => {
    if (!modalOpen || !enrollment) return;
    const status = webStatus?.status;
    if (
      status === 'claimed' ||
      status === 'approved' ||
      status === 'rejected' ||
      status === 'expired' ||
      isExpired
    ) {
      stopPolling();
      return;
    }

    let cancelled = false;
    const poll = async () => {
      try {
        const next = await getMobileEnrollmentWebStatus(enrollment.enrollmentId);
        if (cancelled) return;
        setWebStatus(next);
        if (next.status === 'approved') {
          void loadDevices();
        }
      } catch {
        // 轮询瞬时抖动静默重试
      }
    };

    pollTimerRef.current = window.setInterval(() => {
      void poll();
    }, ENROLLMENT_POLL_INTERVAL_MS);

    return () => {
      cancelled = true;
      stopPolling();
    };
  }, [modalOpen, enrollment, webStatus?.status, isExpired, stopPolling, loadDevices]);

  const handleApprove = async () => {
    if (!enrollment || deciding) return;
    setDeciding('approve');
    setModalError('');
    try {
      const res = await approveMobileEnrollment(enrollment.enrollmentId);
      setWebStatus((prev) => ({
        ...(prev ?? { enrollmentId: enrollment.enrollmentId }),
        status: 'approved',
        issuedDeviceId: res?.deviceId ?? prev?.issuedDeviceId,
      }));
      message.success('移动设备绑定已确认授权');
      void loadDevices();
    } catch (error) {
      setModalError(securityError(error));
    } finally {
      setDeciding(null);
    }
  };

  const handleReject = async () => {
    if (!enrollment || deciding) return;
    setDeciding('reject');
    setModalError('');
    try {
      await rejectMobileEnrollment(enrollment.enrollmentId);
      setWebStatus((prev) => ({
        ...(prev ?? { enrollmentId: enrollment.enrollmentId }),
        status: 'rejected',
      }));
      message.info('已拒绝该设备的绑定请求');
    } catch (error) {
      setModalError(securityError(error));
    } finally {
      setDeciding(null);
    }
  };

  const handleRevoke = async (device: MobileDeviceDto) => {
    setRevokingId(device.deviceId);
    try {
      await revokeMyMobileDevice(device.deviceId);
      message.success(`已吊销设备「${device.deviceName}」`);
      await loadDevices();
    } catch (error) {
      message.error(securityError(error));
    } finally {
      setRevokingId(null);
    }
  };

  const qrValue = useMemo(() => {
    if (!enrollment) return '';
    return JSON.stringify(enrollment);
  }, [enrollment]);

  const manualCode = enrollment
    ? `${enrollment.enrollmentId}:${enrollment.challenge}`
    : '';

  const copyManualCode = async () => {
    if (!manualCode) return;
    try {
      await navigator.clipboard.writeText(manualCode);
      message.success('手动配对码已复制');
    } catch {
      message.info('请直接选中下方配对码复制');
    }
  };

  const activeDevices = useMemo(
    () => devices.filter((d) => d.status !== 'revoked'),
    [devices],
  );

  return (
    <>
      <Card
        data-testid="mobile-devices-card"
        title={
          <Flex align="center" justify="space-between" gap={8} wrap style={{ paddingBlock: 12 }}>
            <Space size={8}>
              <MobileOutlined style={{ color: token.colorPrimary, fontSize: 20 }} />
              <span>PuddingMobile</span>
            </Space>
            <Space>
              <Button
                size="small"
                icon={<ReloadOutlined />}
                onClick={() => void loadDevices()}
                loading={loading}
                disabled={!!changingLogin}
                aria-label="刷新移动设备列表"
              />
              <Button
                type="primary"
                icon={<PlusOutlined />}
                onClick={openBindModal}
                data-testid="mobile-bind-open-btn"
              >
                绑定新手机
              </Button>
            </Space>
          </Flex>
        }
      >
        <Flex vertical gap={16}>
          <Text type="secondary">
            绑定后可在手机上处理审批和提问。扫码登录默认关闭，请为信任的手机单独开启。
          </Text>

          {loadError && (
            <Alert
              type="warning"
              showIcon
              message="暂时无法获取已绑定的移动设备"
              description={loadError}
              action={
                <Button size="small" onClick={() => void loadDevices()}>
                  重试
                </Button>
              }
            />
          )}

          {loading && devices.length === 0 ? (
            <Flex justify="center" style={{ padding: '16px 0' }}>
              <Spin />
            </Flex>
          ) : activeDevices.length === 0 ? (
            <Empty
              image={Empty.PRESENTED_IMAGE_SIMPLE}
              description="尚未绑定 PuddingMobile 移动设备"
            />
          ) : (
            <Flex vertical gap={12}>
              {activeDevices.map((item) => {
                const alg = formatAlgorithmTag(item.keyAlgorithm);
                return (
                  <Flex
                    key={item.deviceId}
                    data-testid={`mobile-device-row-${item.deviceId}`}
                    align="center"
                    justify="space-between"
                    wrap
                    gap={12}
                    style={{
                      borderTop: `1px solid ${token.colorBorderSecondary}`,
                      paddingTop: 14,
                    }}
                  >
                    <Flex vertical gap={4} style={{ minWidth: 0, flex: '1 1 280px' }}>
                      <Space size={8} wrap>
                        <Text strong style={{ overflowWrap: 'anywhere' }}>
                          {item.deviceName}
                        </Text>
                        <Tag>{item.platform}</Tag>
                        <Tag color={alg.color}>{alg.label}</Tag>
                        {item.appVersion && (
                          <Text type="secondary" style={{ fontSize: 12 }}>
                            v{item.appVersion}
                          </Text>
                        )}
                      </Space>
                      <Space size={12} wrap style={{ fontSize: 13 }}>
                        <Text type="secondary">
                          公钥指纹：
                          <Text
                            code
                            copyable={{ text: item.keyFingerprint }}
                            style={{ fontSize: 12 }}
                          >
                            {item.keyFingerprint}
                          </Text>
                        </Text>
                        <Badge
                          status={item.online ? 'success' : 'default'}
                          text={
                            <Text type="secondary" style={{ fontSize: 12 }}>
                              {item.online ? '在线' : '离线'}（
                              {formatRelativeHeartbeat(item.lastSeenAtUtc)}）
                            </Text>
                          }
                        />
                      </Space>
                      {item.keyAlgorithm === 'sm2' && (
                        <Space wrap>
                          <Badge
                            status={item.qrLoginEnabled ? 'success' : 'default'}
                            text={item.qrLoginEnabled ? '扫码登录已开启' : '扫码登录已关闭'}
                          />
                          <Popconfirm
                            title={item.qrLoginEnabled ? '关闭此手机的扫码登录？' : '允许此手机扫码登录？'}
                            description={item.qrLoginEnabled
                              ? '关闭后仍可在手机上处理审批和提问。'
                              : `确认「${item.deviceName}」是你信任的手机。开启后，可在手机上验证身份并登录网页。`}
                            okText={item.qrLoginEnabled ? '确认关闭' : '确认开启'}
                            cancelText="取消"
                            onConfirm={() => changeDeviceLogin(item)}
                          >
                            <Button
                              size="small"
                              type="link"
                              data-testid={`mobile-qr-login-${item.deviceId}`}
                              loading={changingLogin === item.deviceId}
                              disabled={!!changingLogin || !!revokingId || loading}
                            >
                              {item.qrLoginEnabled ? '关闭扫码登录' : '开启扫码登录'}
                            </Button>
                          </Popconfirm>
                        </Space>
                      )}
                    </Flex>
                    <Popconfirm
                      title="确认吊销此移动设备？"
                      description="吊销后该设备令牌立即失效并断开推送连接，需重新扫码绑定。"
                      okText="确认吊销"
                      cancelText="取消"
                      okButtonProps={{ danger: true }}
                      onConfirm={() => void handleRevoke(item)}
                    >
                      <Button
                        danger
                        type="text"
                        icon={<DeleteOutlined />}
                        loading={revokingId === item.deviceId}
                        disabled={!!changingLogin}
                        data-testid={`mobile-device-revoke-${item.deviceId}`}
                      >
                        吊销
                      </Button>
                    </Popconfirm>
                  </Flex>
                );
              })}
            </Flex>
          )}
        </Flex>
      </Card>

      <Modal
        open={modalOpen}
        title="绑定新手机"
        footer={null}
        destroyOnHidden
        onCancel={closeBindModal}
        maskClosable={false}
        width={460}
      >
        {creating ? (
          <Flex vertical align="center" gap={12} style={{ padding: '28px 0' }}>
            <Spin size="large" />
            <Text type="secondary">正在生成一次性配对码，有效期为 2 分钟…</Text>
          </Flex>
        ) : webStatus?.status === 'approved' ? (
          <Result
            status="success"
            title="绑定成功"
            subTitle={`「${webStatus.deviceName || '移动设备'}」已绑定。需要扫码登录时，请在设备列表中点击「开启扫码登录」。`}
            extra={
              <Button type="primary" onClick={closeBindModal}>
                完成
              </Button>
            }
          />
        ) : webStatus?.status === 'rejected' ? (
          <Result
            status="warning"
            icon={<CloseCircleOutlined />}
            title="已拒绝绑定"
            subTitle="本次配对请求已取消，如需绑定可重新生成二维码。"
            extra={
              <Space>
                <Button onClick={closeBindModal}>关闭</Button>
                <Button type="primary" onClick={() => void startEnrollment()}>
                  重新生成二维码
                </Button>
              </Space>
            }
          />
        ) : webStatus?.status === 'claimed' && !isExpired ? (
          <Flex vertical gap={16} data-testid="mobile-enroll-claimed">
            <Alert
              type="info"
              showIcon
              icon={<SafetyCertificateOutlined />}
              message="请核对手机屏幕上的 6 位确认码"
              description="确认以下 6 位数字与设备信息完全一致后，再点击「确认授权」。"
            />
            <div
              data-testid="mobile-enroll-verification-code"
              style={{
                padding: '18px 12px',
                borderRadius: 10,
                background: token.colorFillQuaternary,
                textAlign: 'center',
                fontSize: 34,
                fontWeight: 800,
                letterSpacing: 6,
                fontFamily: 'ui-monospace, SFMono-Regular, Menlo, monospace',
                color: token.colorPrimary,
              }}
            >
              {formatVerificationCode(webStatus.verificationCode)}
            </div>
            <Descriptions size="small" column={1} bordered>
              <Descriptions.Item label="设备名称">
                {webStatus.deviceName || '未知设备'}
              </Descriptions.Item>
              <Descriptions.Item label="系统平台">
                {webStatus.platform || '-'}
                {webStatus.appVersion ? ` · v${webStatus.appVersion}` : ''}
              </Descriptions.Item>
              <Descriptions.Item label="密钥算法">
                <Tag color={formatAlgorithmTag(webStatus.keyAlgorithm).color}>
                  {formatAlgorithmTag(webStatus.keyAlgorithm).label}
                </Tag>
              </Descriptions.Item>
              <Descriptions.Item label="SM2 公钥指纹">
                <Text code>{webStatus.keyFingerprint || '-'}</Text>
              </Descriptions.Item>
            </Descriptions>
            {modalError && <Alert type="error" showIcon message={modalError} />}
            <Flex justify="end" gap={10}>
              <Button
                danger
                loading={deciding === 'reject'}
                disabled={deciding !== null}
                onClick={() => void handleReject()}
                data-testid="mobile-enroll-reject-btn"
              >
                拒绝
              </Button>
              <Button
                type="primary"
                icon={<CheckCircleFilled />}
                loading={deciding === 'approve'}
                disabled={deciding !== null}
                onClick={() => void handleApprove()}
                data-testid="mobile-enroll-approve-btn"
              >
                确认授权
              </Button>
            </Flex>
          </Flex>
        ) : (
          <Flex vertical align="center" gap={14} data-testid="mobile-enroll-pending">
            {modalError && (
              <Alert
                type="error"
                showIcon
                message={modalError}
                style={{ width: '100%' }}
                action={
                  <Button size="small" onClick={() => void startEnrollment()}>
                    重试
                  </Button>
                }
              />
            )}
            {enrollment && (
              <>
                <Paragraph style={{ marginBottom: 0, textAlign: 'center' }}>
                  请打开 <strong>PuddingMobile</strong> 点击「扫一扫」扫描下方二维码。
                </Paragraph>
                <Text type="secondary">服务地址 {enrollment.server}</Text>
                <QRCode
                  value={qrValue}
                  size={210}
                  bgColor="#ffffff"
                  color="#171827"
                  status={isExpired ? 'expired' : 'active'}
                  onRefresh={() => void startEnrollment()}
                />
                <Text type={isExpired ? 'danger' : 'secondary'}>
                  {isExpired
                    ? '二维码已过期，请点击刷新重新生成。'
                    : `二维码有效期剩余 ${secondsLeft} 秒 · 等待手机扫码中…`}
                </Text>
                <Collapse
                  size="small"
                  ghost
                  style={{ width: '100%' }}
                  items={[
                    {
                      key: 'manual',
                      label: '无法扫码？展开手动配对码',
                      children: (
                        <Flex vertical gap={8}>
                          <Text
                            code
                            data-testid="mobile-enroll-manual-code"
                            style={{
                              overflowWrap: 'anywhere',
                              wordBreak: 'break-all',
                            }}
                          >
                            {manualCode}
                          </Text>
                          <Button
                            size="small"
                            icon={<CopyOutlined />}
                            onClick={() => void copyManualCode()}
                          >
                            复制手动配对码
                          </Button>
                        </Flex>
                      ),
                    },
                  ]}
                />
              </>
            )}
            <Flex justify="end" style={{ width: '100%' }}>
              <Button onClick={closeBindModal}>取消</Button>
            </Flex>
          </Flex>
        )}
      </Modal>
    </>
  );
};

export default MobileDevicesCard;
