import {
  ArrowLeftOutlined,
  CheckCircleFilled,
  DownloadOutlined,
  KeyOutlined,
  LockOutlined,
  PlusOutlined,
  SafetyCertificateOutlined,
  ScanOutlined,
} from '@ant-design/icons';
import { Helmet, history, useModel } from '@umijs/max';
import {
  Alert,
  App,
  Button,
  Card,
  Flex,
  Form,
  Input,
  Modal,
  QRCode,
  Radio,
  Space,
  Spin,
  Tag,
  Typography,
  theme,
} from 'antd';
import React, { useEffect, useState } from 'react';
import {
  canUsePasskeys,
  registerPasskey,
  securityError,
  securityPost,
  securitySummary,
  type PasskeyInfo,
  type SecuritySummary,
  type Setup,
} from '@/services/accountSecurity';
import MobileDevicesCard from './MobileDevicesCard';

const { Text, Title, Paragraph } = Typography;
const titles = {
  password: '修改密码',
  setup: '开启两步验证',
  confirm: '扫描二维码并验证',
  codes: '请保存恢复码',
  disable: '关闭两步验证',
  add: '添加通行密钥',
  remove: '移除通行密钥',
};

type Action = keyof typeof titles;
type Fields = {
  repeat?: string;
  currentPassword: string;
  newPassword: string;
  displayName: string;
  code: string;
};

function downloadCodes(codes: string[]) {
  const blob = new Blob([codes.join('\r\n')], {
    type: 'text/plain;charset=utf-8',
  });
  const anchor = document.createElement('a');
  anchor.href = URL.createObjectURL(blob);
  anchor.download = 'PuddingStudio-recovery-codes.txt';
  anchor.click();
  window.setTimeout(() => URL.revokeObjectURL(anchor.href), 1000);
}

export default function AccountSecurity() {
  const { token } = theme.useToken();
  const { message } = App.useApp();
  const { initialState } = useModel('@@initialState');
  const [summary, setSummary] = useState<SecuritySummary>();
  const [loading, setLoading] = useState(true);
  const [action, setAction] = useState<Action>();
  const [device, setDevice] = useState<PasskeyInfo>();
  const [working, setWorking] = useState(false);
  const [setup, setSetup] = useState<Setup>();
  const [codes, setCodes] = useState<string[]>([]);
  const [recovery, setRecovery] = useState(false);
  const [error, setError] = useState('');

  const refresh = async () => {
    setLoading(true);
    try {
      setSummary(await securitySummary());
    } catch {
      setSummary(undefined);
    } finally {
      setLoading(false);
    }
  };
  useEffect(() => {
    void refresh();
  }, []);

  const close = () => {
    setAction(undefined);
    setDevice(undefined);
    setSetup(undefined);
    setRecovery(false);
    setCodes([]);
    setError('');
  };

  const submit = async ({
    currentPassword,
    newPassword,
    code,
    displayName,
  }: Fields) => {
    if (working) return;
    setWorking(true);
    setError('');
    try {
      switch (action) {
        case 'password':
          await securityPost('account/change-password', {
            currentPassword,
            newPassword,
          });
          message.success('密码已修改，下次请使用新密码登录。');
          break;
        case 'setup':
          setSetup(
            await securityPost<Setup>('account/mfa/totp/setup', {
              currentPassword,
            }),
          );
          setAction('confirm');
          return;
        case 'confirm': {
          const result = await securityPost<{ recoveryCodes: string[] }>(
            'account/mfa/totp/confirm',
            { code },
          );
          setSetup(undefined);
          setCodes(result.recoveryCodes);
          setAction('codes');
          void refresh();
          return;
        }
        case 'disable':
          await securityPost('account/mfa/totp/disable', {
            currentPassword,
            code,
            useRecoveryCode: recovery,
          });
          message.success('两步验证已关闭，原恢复码已失效。');
          break;
        case 'add':
          await registerPasskey(currentPassword, displayName.trim());
          message.success('通行密钥已添加。');
          break;
        case 'remove':
          if (!device) return;
          await securityPost(
            `account/passkeys/${encodeURIComponent(device.credentialId)}`,
            { currentPassword },
            'DELETE',
          );
          message.success('这把通行密钥已无法用于登录。');
          break;
        default:
          return;
      }
      close();
      void refresh();
    } catch (e) {
      setError(securityError(e));
    } finally {
      setWorking(false);
    }
  };

  const icon = { color: token.colorPrimary, fontSize: 20 };
  const heading = (symbol: React.ReactNode, title: string) => (
    <Space size={12}>
      {symbol}
      {title}
    </Space>
  );
  const unavailable = !canUsePasskeys();
  const local =
    location.hostname === '127.0.0.1' || location.hostname === '[::1]';
  const localhost = new URL(location.href);
  localhost.hostname = 'localhost';

  return (
    <main
      style={{
        minHeight: '100vh',
        background: token.colorBgLayout,
        padding: '24px 16px 72px',
      }}
    >
      <Helmet>
        <title>账号安全 · PuddingStudio</title>
      </Helmet>
      <Flex vertical gap={18} style={{ maxWidth: 760, margin: '0 auto' }}>
        <Flex align="center" justify="space-between" wrap gap={12}>
          <Button
            type="text"
            icon={<ArrowLeftOutlined />}
            onClick={() => history.push('/')}
          >
            返回工作台
          </Button>
          <Text type="secondary">{initialState?.currentUser?.name}</Text>
        </Flex>
        <Title level={2} style={{ margin: '4px 0 8px' }}>
          账号安全
        </Title>
        {loading && !summary ? (
          <Spin size="large" />
        ) : !summary ? (
          <Alert
            type="error"
            showIcon
            message="暂时无法读取安全设置，请检查连接。"
            action={<Button onClick={refresh}>重新加载</Button>}
          />
        ) : (
          <>
            <Card title={heading(<LockOutlined style={icon} />, '登录密码')}>
              <Flex justify="space-between" align="center" wrap gap={12}>
                <Text type="secondary">
                  请使用这个账号独有的密码，避免与其他网站共用。
                </Text>
                <Button onClick={() => setAction('password')}>修改密码</Button>
              </Flex>
            </Card>
            <Card
              title={heading(
                <SafetyCertificateOutlined style={icon} />,
                '两步验证',
              )}
              extra={
                summary.totpEnabled ? (
                  <Tag color="success" icon={<CheckCircleFilled />}>
                    已开启
                  </Tag>
                ) : (
                  <Tag>未开启</Tag>
                )
              }
            >
              <Flex vertical gap={14}>
                <Text>
                  使用密码登录时，还需输入 Google 身份验证器中的 6
                  位动态验证码。
                </Text>
                <Flex justify="space-between" align="center" gap={12} wrap>
                  <Text type="secondary">
                    {summary.totpEnabled
                      ? `剩余 ${summary.recoveryCodesRemaining} 个一次性恢复码`
                      : '准备好手机，在验证器中选择“扫描二维码”。'}
                  </Text>
                  {summary.totpEnabled ? (
                    <Button onClick={() => setAction('disable')}>
                      关闭两步验证
                    </Button>
                  ) : (
                    <Button
                      type="primary"
                      icon={<ScanOutlined />}
                      onClick={() => setAction('setup')}
                    >
                      开启两步验证
                    </Button>
                  )}
                </Flex>
              </Flex>
            </Card>
            <Card title={heading(<KeyOutlined style={icon} />, '通行密钥')}>
              <Flex vertical gap={18}>
                <Text>
                  用 Windows Hello、指纹、面容或设备 PIN
                  直接登录，无需输入账号密码和动态码。
                </Text>
                {summary.passkeys.map((item) => (
                  <Flex
                    key={item.credentialId}
                    align="center"
                    justify="space-between"
                    wrap
                    gap={12}
                    style={{
                      borderTop: `1px solid ${token.colorBorderSecondary}`,
                      paddingTop: 14,
                    }}
                  >
                    <Flex vertical gap={4} style={{ minWidth: 0 }}>
                      <Text strong style={{ overflowWrap: 'anywhere' }}>
                        {item.displayName}
                      </Text>
                      <Text type="secondary" style={{ fontSize: 13 }}>
                        添加于{' '}
                        {new Date(item.createdAtUtc).toLocaleDateString()} ·{' '}
                        {item.lastUsedAtUtc
                          ? `上次使用 ${new Date(item.lastUsedAtUtc).toLocaleString()}`
                          : '尚未使用'}
                      </Text>
                    </Flex>
                    <Button
                      danger
                      type="text"
                      onClick={() => {
                        setDevice(item);
                        setAction('remove');
                      }}
                    >
                      移除
                    </Button>
                  </Flex>
                ))}
                {local ? (
                  <Alert
                    showIcon
                    type="info"
                    message="请在本机使用 localhost 地址添加和使用通行密钥。"
                    action={
                      <Button
                        href={localhost.href}
                        target="_blank"
                        rel="noreferrer"
                      >
                        在浏览器中打开
                      </Button>
                    }
                  />
                ) : unavailable ? (
                  <Alert
                    showIcon
                    message="请用新版浏览器通过 HTTPS 打开，或在本机访问 localhost。"
                    action={
                      <Button onClick={() => location.reload()}>
                        重新检测
                      </Button>
                    }
                  />
                ) : (
                  <Flex align="center" justify="space-between" wrap gap={12}>
                    <Text type="secondary">
                      {summary.passkeys.length
                        ? '可为其他设备再添加一把。'
                        : '尚未添加通行密钥。'}
                    </Text>
                    <Button
                      icon={<PlusOutlined />}
                      onClick={() => setAction('add')}
                    >
                      添加通行密钥
                    </Button>
                  </Flex>
                )}
              </Flex>
            </Card>
            <MobileDevicesCard />
          </>
        )}
      </Flex>

      <Modal
        open={!!action}
        title={action && titles[action]}
        footer={null}
        destroyOnHidden
        onCancel={close}
        closable={!working && action !== 'codes'}
        maskClosable={false}
        keyboard={!working && action !== 'codes'}
      >
        {action === 'codes' ? (
          <Flex vertical gap={16}>
            <Alert
              type="success"
              showIcon
              message="两步验证已开启。这些恢复码只显示一次。"
              description="手机无法使用时，每个恢复码可以登录一次。请离线妥善保管，切勿分享。"
            />
            <div
              style={{
                display: 'grid',
                gridTemplateColumns: '1fr 1fr',
                gap: 10,
                padding: 16,
                background: token.colorFillQuaternary,
                textAlign: 'center',
                font: '600 16px/1.6 monospace',
                color: token.colorText,
              }}
            >
              {codes.map((c) => (
                <span key={c}>{c}</span>
              ))}
            </div>
            <Flex align="center" gap={12} wrap>
              <Text copyable={{ text: codes.join('\n') }}>复制全部</Text>
              <Button
                icon={<DownloadOutlined />}
                onClick={() => downloadCodes(codes)}
              >
                下载恢复码
              </Button>
              <Button type="primary" onClick={close}>
                我已保存
              </Button>
            </Flex>
          </Flex>
        ) : (
          action && (
            <Form<Fields>
              key={action}
              layout="vertical"
              onFinish={submit}
              disabled={working}
              initialValues={{
                displayName: /Windows/.test(navigator.userAgent)
                  ? 'Windows Hello'
                  : '我的通行密钥',
              }}
            >
              {action === 'remove' && (
                <Paragraph>
                  移除“{device?.displayName}”后，这把密钥将无法再登录此账号。
                </Paragraph>
              )}
              {action === 'disable' && (
                <Paragraph>关闭后，原有动态验证码和恢复码将失效。</Paragraph>
              )}
              {action === 'add' && (
                <Form.Item
                  name="displayName"
                  label="设备名称"
                  rules={[
                    {
                      required: true,
                      whitespace: true,
                      message: '请填写设备名称',
                    },
                  ]}
                >
                  <Input maxLength={64} />
                </Form.Item>
              )}
              {action !== 'confirm' && (
                <Form.Item
                  name="currentPassword"
                  label="当前密码"
                  rules={[{ required: true, message: '请输入当前密码' }]}
                >
                  <Input.Password autoComplete="current-password" autoFocus />
                </Form.Item>
              )}
              {action === 'password' && (
                <>
                  <Form.Item
                    name="newPassword"
                    label="新密码"
                    extra="至少 8 位，包含大小写字母和数字。"
                    rules={[
                      {
                        required: true,
                        pattern: /^(?=.*[a-z])(?=.*[A-Z])(?=.*\d).{8,}$/,
                        message: '请按要求设置新密码',
                      },
                    ]}
                  >
                    <Input.Password autoComplete="new-password" />
                  </Form.Item>
                  <Form.Item
                    name="repeat"
                    label="确认新密码"
                    dependencies={['newPassword']}
                    rules={[
                      ({ getFieldValue }) => ({
                        validator: (_, value) =>
                          value && value === getFieldValue('newPassword')
                            ? Promise.resolve()
                            : Promise.reject(new Error('两次密码不一致')),
                      }),
                    ]}
                  >
                    <Input.Password autoComplete="new-password" />
                  </Form.Item>
                </>
              )}
              {action === 'confirm' && setup && (
                <Flex
                  vertical
                  align="center"
                  gap={12}
                  style={{ marginBottom: 18 }}
                >
                  <Text>请在 10 分钟内用 Google 身份验证器扫码。</Text>
                  <QRCode
                    value={setup.otpAuthUri}
                    size={190}
                    bgColor="#fff"
                    color="#171827"
                  />
                  <Text type="secondary">无法扫码时，可手动输入下方密钥。</Text>
                  <Text code copyable style={{ overflowWrap: 'anywhere' }}>
                    {setup.manualKey}
                  </Text>
                </Flex>
              )}
              {action === 'disable' && (
                <Radio.Group
                  value={recovery}
                  onChange={(e) => setRecovery(e.target.value)}
                  style={{ marginBottom: 12 }}
                >
                  <Radio value={false}>动态验证码</Radio>
                  <Radio value>恢复码</Radio>
                </Radio.Group>
              )}
              {(action === 'confirm' || action === 'disable') && (
                <Form.Item
                  key={String(recovery)}
                  name="code"
                  label={recovery ? '恢复码' : '6 位动态验证码'}
                  preserve={false}
                  rules={[
                    {
                      required: true,
                      pattern: recovery
                        ? /^[A-Z2-7]{4}-[A-Z2-7]{4}$/i
                        : /^[0-9]{6}$/,
                      message: recovery
                        ? '请输入完整恢复码，包含横线'
                        : '请输入 6 位数字',
                    },
                  ]}
                >
                  <Input
                    autoComplete="one-time-code"
                    inputMode={recovery ? 'text' : 'numeric'}
                    placeholder={
                      recovery ? 'XXXX-XXXX' : '请输入验证器上显示的数字'
                    }
                    maxLength={recovery ? 9 : 6}
                  />
                </Form.Item>
              )}
              {error && (
                <Alert
                  type="error"
                  message={error}
                  showIcon
                  style={{ marginBottom: 16 }}
                />
              )}
              <Flex justify="end" gap={10}>
                <Button onClick={close}>取消</Button>
                <Button
                  type="primary"
                  htmlType="submit"
                  loading={working}
                  danger={action === 'remove' || action === 'disable'}
                >
                  {
                    {
                      password: '保存新密码',
                      setup: '下一步',
                      confirm: '验证并开启',
                      disable: '确认关闭',
                      add: '验证设备',
                      remove: '确认移除',
                    }[action]
                  }
                </Button>
              </Flex>
            </Form>
          )
        )}
      </Modal>
    </main>
  );
}
