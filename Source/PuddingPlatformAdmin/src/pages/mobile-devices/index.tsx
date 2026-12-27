import {
  DeleteOutlined,
  MobileOutlined,
  ReloadOutlined,
  SafetyCertificateOutlined,
  SaveOutlined,
  SettingOutlined,
} from '@ant-design/icons';
import { PageContainer } from '@ant-design/pro-components';
import { useAccess } from '@umijs/max';
import {
  Alert,
  App,
  Badge,
  Button,
  Card,
  Col,
  Form,
  Input,
  InputNumber,
  Popconfirm,
  Result,
  Row,
  Select,
  Space,
  Switch,
  Table,
  Tabs,
  Tag,
  Typography,
} from 'antd';
import type { ColumnsType } from 'antd/es/table';
import React, { useCallback, useEffect, useMemo, useState } from 'react';
import {
  DEFAULT_MOBILE_POLICY,
  getAdminMobilePolicy,
  listAdminMobileDevices,
  revokeAdminMobileDevice,
  updateAdminMobilePolicy,
  type MobileDeviceDto,
  type MobilePolicyDto,
} from '@/services/mobileApi';
import { securityError } from '@/services/accountSecurity';
import {
  formatAlgorithmTag,
  formatRelativeHeartbeat,
} from '../account/security/MobileDevicesCard';

const { Text, Paragraph } = Typography;

const MobileDevicesAdminPage: React.FC = () => {
  const access = useAccess();
  const { message } = App.useApp();

  const [devices, setDevices] = useState<MobileDeviceDto[]>([]);
  const [devicesLoading, setDevicesLoading] = useState(false);
  const [devicesError, setDevicesError] = useState('');
  const [keyword, setKeyword] = useState('');
  const [statusFilter, setStatusFilter] = useState<string>('all');
  const [revokingId, setRevokingId] = useState<string | null>(null);

  const [policyForm] = Form.useForm<MobilePolicyDto>();
  const [policyLoading, setPolicyLoading] = useState(false);
  const [policySaving, setPolicySaving] = useState(false);
  const [policyError, setPolicyError] = useState('');

  const loadDevices = useCallback(async () => {
    setDevicesLoading(true);
    setDevicesError('');
    try {
      const list = await listAdminMobileDevices({
        status: statusFilter === 'all' ? undefined : statusFilter,
        keyword: keyword.trim() || undefined,
      });
      setDevices(list);
    } catch (error) {
      setDevicesError(securityError(error));
    } finally {
      setDevicesLoading(false);
    }
  }, [statusFilter, keyword]);

  const loadPolicy = useCallback(async () => {
    setPolicyLoading(true);
    setPolicyError('');
    try {
      const policy = await getAdminMobilePolicy();
      policyForm.setFieldsValue(policy);
    } catch (error) {
      setPolicyError(securityError(error));
      policyForm.setFieldsValue(DEFAULT_MOBILE_POLICY);
    } finally {
      setPolicyLoading(false);
    }
  }, [policyForm]);

  useEffect(() => {
    if (!access.canAdmin) return;
    void loadDevices();
  }, [access.canAdmin, loadDevices]);

  useEffect(() => {
    if (!access.canAdmin) return;
    void loadPolicy();
  }, [access.canAdmin, loadPolicy]);

  const filteredDevices = useMemo(() => {
    const q = keyword.trim().toLowerCase();
    return devices.filter((d) => {
      if (statusFilter !== 'all' && d.status !== statusFilter) return false;
      if (!q) return true;
      return [
        d.deviceName,
        d.userName,
        d.userDisplayName,
        d.userId,
        d.platform,
        d.keyFingerprint,
        d.lastIp,
      ]
        .filter(Boolean)
        .some((v) => String(v).toLowerCase().includes(q));
    });
  }, [devices, keyword, statusFilter]);

  if (!access.canAdmin) {
    return (
      <PageContainer title="移动端与设备治理">
        <Result
          status="403"
          title="403"
          subTitle="仅系统管理员可访问移动端设备台账与接入策略配置。"
        />
      </PageContainer>
    );
  }

  const handleForceRevoke = async (record: MobileDeviceDto) => {
    setRevokingId(record.deviceId);
    try {
      await revokeAdminMobileDevice(record.deviceId);
      message.success(`已强制吊销设备「${record.deviceName}」`);
      await loadDevices();
    } catch (error) {
      message.error(securityError(error));
    } finally {
      setRevokingId(null);
    }
  };

  const handleSavePolicy = async (values: MobilePolicyDto) => {
    setPolicySaving(true);
    setPolicyError('');
    try {
      const updated = await updateAdminMobilePolicy({
        ...DEFAULT_MOBILE_POLICY,
        ...values,
        defaultServerUrl: (
          values.defaultServerUrl || DEFAULT_MOBILE_POLICY.defaultServerUrl
        ).trim(),
      });
      policyForm.setFieldsValue(updated);
      message.success('移动端接入与升级策略已保存');
    } catch (error) {
      const text = securityError(error);
      setPolicyError(text);
      message.error(text);
    } finally {
      setPolicySaving(false);
    }
  };

  const columns: ColumnsType<MobileDeviceDto> = [
    {
      title: '归属账号',
      key: 'user',
      width: 160,
      render: (_, record) => (
        <Space direction="vertical" size={0}>
          <Text strong>{record.userDisplayName || record.userName || record.userId || '-'}</Text>
          {record.userName && record.userDisplayName && (
            <Text type="secondary" style={{ fontSize: 12 }}>
              {record.userName}
            </Text>
          )}
        </Space>
      ),
    },
    {
      title: '设备名称 / 平台',
      key: 'device',
      width: 210,
      render: (_, record) => (
        <Space direction="vertical" size={2}>
          <Text strong>{record.deviceName}</Text>
          <Space size={6}>
            <Tag>{record.platform}</Tag>
            {record.appVersion && (
              <Text type="secondary" style={{ fontSize: 12 }}>
                v{record.appVersion}
              </Text>
            )}
          </Space>
        </Space>
      ),
    },
    {
      title: '密钥算法与指纹',
      key: 'crypto',
      width: 240,
      render: (_, record) => {
        const alg = formatAlgorithmTag(record.keyAlgorithm);
        return (
          <Space direction="vertical" size={2}>
            <Tag color={alg.color}>{alg.label}</Tag>
            <Text code copyable={{ text: record.keyFingerprint }} style={{ fontSize: 12 }}>
              {record.keyFingerprint}
            </Text>
          </Space>
        );
      },
    },
    {
      title: '在线态 / 最后心跳与 IP',
      key: 'heartbeat',
      width: 200,
      render: (_, record) => (
        <Space direction="vertical" size={2}>
          <Badge
            status={
              record.status === 'revoked'
                ? 'error'
                : record.online
                  ? 'success'
                  : 'default'
            }
            text={
              record.status === 'revoked'
                ? '已吊销'
                : record.online
                  ? `在线 · ${formatRelativeHeartbeat(record.lastSeenAtUtc)}`
                  : `离线 · ${formatRelativeHeartbeat(record.lastSeenAtUtc)}`
            }
          />
          <Text type="secondary" style={{ fontSize: 12 }}>
            IP：{record.lastIp || '-'}
          </Text>
        </Space>
      ),
    },
    {
      title: '状态',
      dataIndex: 'status',
      width: 96,
      render: (status: string) =>
        status === 'revoked' ? (
          <Tag color="error">已吊销</Tag>
        ) : (
          <Tag color="success">已启用</Tag>
        ),
    },
    {
      title: '绑定时间',
      dataIndex: 'createdAtUtc',
      width: 170,
      render: (v?: string) => (v ? new Date(v).toLocaleString() : '-'),
    },
    {
      title: '操作',
      key: 'actions',
      width: 120,
      render: (_, record) =>
        record.status === 'revoked' ? (
          <Text type="secondary">已作废</Text>
        ) : (
          <Popconfirm
            title={`强制吊销「${record.deviceName}」？`}
            description="吊销后该设备全部刷新令牌和 WebSocket 连接将立即失效。"
            okText="强制吊销"
            cancelText="取消"
            okButtonProps={{ danger: true }}
            onConfirm={() => void handleForceRevoke(record)}
          >
            <Button
              size="small"
              danger
              icon={<DeleteOutlined />}
              loading={revokingId === record.deviceId}
              data-testid={`admin-revoke-device-${record.deviceId}`}
            >
              强制吊销
            </Button>
          </Popconfirm>
        ),
    },
  ];

  return (
    <PageContainer
      title="移动端与设备治理"
      subTitle="统一管理全局国密 SM2 移动设备绑定台账、强制吊销以及全渠道接入与升级兜底策略"
    >
      <Tabs
        defaultActiveKey="devices"
        items={[
          {
            key: 'devices',
            label: (
              <Space size={6}>
                <MobileOutlined />
                <span>全局已绑定设备台账</span>
              </Space>
            ),
            children: (
              <Card>
                <Space
                  wrap
                  style={{
                    width: '100%',
                    justifyContent: 'space-between',
                    marginBottom: 16,
                  }}
                >
                  <Space wrap>
                    <Input.Search
                      allowClear
                      placeholder="搜索账号、设备名、平台、指纹或 IP"
                      value={keyword}
                      onChange={(e) => setKeyword(e.target.value)}
                      onSearch={() => void loadDevices()}
                      style={{ width: 280 }}
                      data-testid="admin-devices-search"
                    />
                    <Select
                      value={statusFilter}
                      onChange={setStatusFilter}
                      style={{ width: 130 }}
                      options={[
                        { label: '全部状态', value: 'all' },
                        { label: '仅已启用', value: 'active' },
                        { label: '仅已吊销', value: 'revoked' },
                      ]}
                    />
                  </Space>
                  <Button
                    icon={<ReloadOutlined />}
                    onClick={() => void loadDevices()}
                    loading={devicesLoading}
                  >
                    刷新台账
                  </Button>
                </Space>

                {devicesError && (
                  <Alert
                    type="warning"
                    showIcon
                    message="加载移动设备台账失败"
                    description={devicesError}
                    style={{ marginBottom: 16 }}
                  />
                )}

                <Table<MobileDeviceDto>
                  rowKey="deviceId"
                  loading={devicesLoading}
                  dataSource={filteredDevices}
                  columns={columns}
                  pagination={{ pageSize: 20, showSizeChanger: true }}
                  scroll={{ x: 1080 }}
                />
              </Card>
            ),
          },
          {
            key: 'policy',
            label: (
              <Space size={6}>
                <SettingOutlined />
                <span>移动端接入与升级策略</span>
              </Space>
            ),
            children: (
              <Card
                loading={policyLoading}
                title={
                  <Space size={8}>
                    <SafetyCertificateOutlined />
                    <span>接入、令牌与焦点升级策略</span>
                  </Space>
                }
              >
                {policyError && (
                  <Alert
                    type="warning"
                    showIcon
                    message="读取或保存移动端策略异常"
                    description={policyError}
                    style={{ marginBottom: 16 }}
                  />
                )}

                <Form<MobilePolicyDto>
                  form={policyForm}
                  layout="vertical"
                  initialValues={DEFAULT_MOBILE_POLICY}
                  onFinish={(vals) => void handleSavePolicy(vals)}
                  style={{ maxWidth: 760 }}
                >
                  <Row gutter={16}>
                    <Col xs={24} sm={12}>
                      <Form.Item
                        name="enabled"
                        label="开启移动 App 接入"
                        valuePropName="checked"
                        extra="关闭后将拒绝新设备绑定与移动推送通道。"
                      >
                        <Switch checkedChildren="已开启" unCheckedChildren="已停用" />
                      </Form.Item>
                    </Col>
                    <Col xs={24} sm={12}>
                      <Form.Item
                        name="qrLoginEnabled"
                        label="允许 App 扫码登录"
                        valuePropName="checked"
                        extra="开启后，用户还需在账号安全中为已绑定的手机单独开启扫码登录。关闭后，所有手机都无法扫码登录。"
                      >
                        <Switch checkedChildren="已开启" unCheckedChildren="已停用" />
                      </Form.Item>
                    </Col>
                  </Row>

                  <Form.Item
                    name="defaultServerUrl"
                    label="默认对外服务域名"
                    rules={[
                      { required: true, message: '请填写默认对外服务域名' },
                      {
                        async validator(_, value: string) {
                          if (!value) return;
                          const text = value.trim();
                          if (/^https:\/\/[^/?#@\\\s]+\/?$/i.test(text)) {
                            try {
                              const url = new URL(text);
                              if (url.hostname && !url.username && !url.password) return;
                            } catch {
                              // Fall through to the same actionable validation message.
                            }
                          }
                          throw new Error('请填写 HTTPS 地址，仅包含域名和可选端口，例如 https://pudding.morenote.top');
                        },
                      },
                    ]}
                    extra="写入绑定二维码与扫码登录二维码的默认服务端地址（推荐 https://pudding.morenote.top）。"
                  >
                    <Input placeholder="https://pudding.morenote.top" />
                  </Form.Item>

                  <Row gutter={16}>
                    <Col xs={24} sm={12}>
                      <Form.Item
                        name="accessTokenMinutes"
                        label="登录有效期（分钟）"
                        rules={[{ required: true, message: '请输入有效期' }]}
                      >
                        <InputNumber min={1} max={1440} precision={0} style={{ width: '100%' }} />
                      </Form.Item>
                    </Col>
                    <Col xs={24} sm={12}>
                      <Form.Item
                        name="refreshTokenDays"
                        label="自动续期时限（天）"
                        rules={[{ required: true, message: '请输入有效天数' }]}
                      >
                        <InputNumber min={1} max={365} precision={0} style={{ width: '100%' }} />
                      </Form.Item>
                    </Col>
                  </Row>

                  <Row gutter={16}>
                    <Col xs={24} sm={12}>
                      <Form.Item
                        name="desktopEscalationDefaultSeconds"
                        label="桌面超时升级默认秒数"
                        rules={[{ required: true, message: '请输入秒数' }]}
                        extra="智能提醒档位下，桌面端失焦且超过此时长未响应时自动升级推向手机 App。"
                      >
                        <InputNumber min={0} max={3600} precision={0} addonAfter="秒" style={{ width: '100%' }} />
                      </Form.Item>
                    </Col>
                    <Col xs={24} sm={12}>
                      <Form.Item
                        name="appOfflineFeishuFallbackSeconds"
                        label="手机离线多久后转发到飞书"
                        rules={[{ required: true, message: '请输入阈值秒数' }]}
                        extra="手机离线且桌面端无人处理时，通过已绑定的飞书账号提醒。"
                      >
                        <InputNumber min={1} max={3600} precision={0} addonAfter="秒" style={{ width: '100%' }} />
                      </Form.Item>
                    </Col>
                  </Row>

                  <Paragraph type="secondary">仅支持使用国密 SM2 的设备。旧版客户端请先升级，再重新扫码绑定。</Paragraph>

                  <Space>
                    <Button
                      type="primary"
                      htmlType="submit"
                      icon={<SaveOutlined />}
                      loading={policySaving}
                      data-testid="admin-policy-save-btn"
                    >
                      保存策略
                    </Button>
                    <Button
                      onClick={() => policyForm.setFieldsValue(DEFAULT_MOBILE_POLICY)}
                      disabled={policySaving}
                    >
                      恢复默认推荐值
                    </Button>
                  </Space>
                </Form>
              </Card>
            ),
          },
        ]}
      />
    </PageContainer>
  );
};

export default MobileDevicesAdminPage;
