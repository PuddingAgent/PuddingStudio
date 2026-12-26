import {
  CheckCircleOutlined,
  ClockCircleOutlined,
  CloseOutlined,
  FireOutlined,
  ReloadOutlined,
  SafetyCertificateOutlined,
  StopOutlined,
} from '@ant-design/icons';
import {
  Alert,
  Button,
  Card,
  Col,
  Empty,
  Flex,
  Popconfirm,
  Row,
  Space,
  Statistic,
  Table,
  Tag,
  Typography,
  message,
} from 'antd';
import type { ColumnsType } from 'antd/es/table';
import React, { useCallback, useEffect, useMemo, useState } from 'react';
import {
  dismissApprovalHotspot,
  listApprovalHotspots,
  listToolApprovalLeases,
  promoteApprovalHotspot,
  revokeToolApprovalLease,
  type ApprovalHotspotDto,
  type ToolApprovalLeaseDto,
} from '@/services/mobileApi';
import {
  getToolApprovalStats,
  type ToolApprovalStatsDto,
} from '@/services/platform/api';
import { systemLabel } from '@/taskPresentation';

const { Text } = Typography;

export function computeAutoAllowRate(stats: ToolApprovalStatsDto | null): number | null {
  if (!stats) return null;
  const autoApproved =
    (stats.allowlistHitCount ?? 0) +
    (stats.ticketApprovedCount ?? 0) +
    (stats.implicitApprovedCount ?? 0);
  const manualOrDenied =
    (stats.ticketNeedHumanCount ?? 0) +
    (stats.ticketDeniedCount ?? 0) +
    (stats.implicitDeniedCount ?? 0);
  const total = autoApproved + manualOrDenied;
  if (total <= 0) return null;
  return Math.round((autoApproved / total) * 1000) / 10;
}

export function formatLeaseRemaining(lease: ToolApprovalLeaseDto): string {
  if (lease.leaseScope === 'current_task' && !lease.expiresAtUtc) {
    return '本任务期间有效';
  }
  if (!lease.expiresAtUtc) return '长期有效';
  const target = Date.parse(lease.expiresAtUtc);
  if (!Number.isFinite(target)) return lease.expiresAtUtc;
  const diffMin = Math.ceil((target - Date.now()) / 60_000);
  if (diffMin <= 0) return '即将过期';
  if (diffMin < 60) return `剩余 ${diffMin} 分钟`;
  const hours = Math.floor(diffMin / 60);
  const mins = diffMin % 60;
  return mins > 0 ? `剩余 ${hours} 小时 ${mins} 分钟` : `剩余 ${hours} 小时`;
}

export interface LowNoiseGovernancePanelProps {
  onRulePromoted?: () => void | Promise<void>;
}

const LowNoiseGovernancePanel: React.FC<LowNoiseGovernancePanelProps> = ({
  onRulePromoted,
}) => {
  const [stats, setStats] = useState<ToolApprovalStatsDto | null>(null);
  const [hotspots, setHotspots] = useState<ApprovalHotspotDto[]>([]);
  const [leases, setLeases] = useState<ToolApprovalLeaseDto[]>([]);
  const [loading, setLoading] = useState(false);
  const [errorText, setErrorText] = useState('');
  const [workingHotspotId, setWorkingHotspotId] = useState<string | null>(null);
  const [revokingLeaseId, setRevokingLeaseId] = useState<string | null>(null);

  const loadAll = useCallback(async () => {
    setLoading(true);
    setErrorText('');
    const [statsRes, hotspotsRes, leasesRes] = await Promise.allSettled([
      getToolApprovalStats(),
      listApprovalHotspots(),
      listToolApprovalLeases(),
    ]);

    if (statsRes.status === 'fulfilled') {
      setStats(statsRes.value);
    }
    if (hotspotsRes.status === 'fulfilled') {
      setHotspots(hotspotsRes.value);
    }
    if (leasesRes.status === 'fulfilled') {
      setLeases(leasesRes.value);
    }

    if (
      statsRes.status === 'rejected' &&
      hotspotsRes.status === 'rejected' &&
      leasesRes.status === 'rejected'
    ) {
      setErrorText('暂时无法获取低打扰健康度与临时放行租约数据，请稍后刷新。');
    }
    setLoading(false);
  }, []);

  useEffect(() => {
    void loadAll();
  }, [loadAll]);

  const activeHotspots = useMemo(
    () => hotspots.filter((item) => item.status === 'active'),
    [hotspots],
  );

  const activeLeases = useMemo(
    () =>
      leases.filter((item) => {
        if (item.revokedAtUtc) return false;
        if (!item.expiresAtUtc) return true;
        const parsed = Date.parse(item.expiresAtUtc);
        return !Number.isFinite(parsed) || parsed > Date.now();
      }),
    [leases],
  );

  const autoAllowRate = useMemo(() => computeAutoAllowRate(stats), [stats]);

  const handlePromote = async (item: ApprovalHotspotDto) => {
    setWorkingHotspotId(item.hotspotId);
    try {
      await promoteApprovalHotspot({
        hotspotId: item.hotspotId,
        scope: item.scope,
        workspaceId: item.workspaceId,
      });
      message.success(`已将「${systemLabel(item.toolName)}」收编进自动放行白名单`);
      await loadAll();
      await onRulePromoted?.();
    } catch {
      message.error('收编白名单失败，请稍后重试');
    } finally {
      setWorkingHotspotId(null);
    }
  };

  const handleDismiss = async (item: ApprovalHotspotDto) => {
    setWorkingHotspotId(item.hotspotId);
    try {
      await dismissApprovalHotspot(item.hotspotId);
      message.info('已忽略该高频打扰建议');
      await loadAll();
    } catch {
      message.error('忽略建议失败，请稍后重试');
    } finally {
      setWorkingHotspotId(null);
    }
  };

  const handleRevokeLease = async (lease: ToolApprovalLeaseDto) => {
    setRevokingLeaseId(lease.leaseId);
    try {
      await revokeToolApprovalLease(lease.leaseId);
      message.success('已提前回收该临时放行租约');
      await loadAll();
    } catch {
      message.error('回收临时放行租约失败');
    } finally {
      setRevokingLeaseId(null);
    }
  };

  const leaseColumns: ColumnsType<ToolApprovalLeaseDto> = [
    {
      title: '工具',
      dataIndex: 'toolName',
      width: 130,
      render: (toolName: string) => <Tag color="blue">{systemLabel(toolName)}</Tag>,
    },
    {
      title: '智能体 / 工作区',
      key: 'target',
      width: 200,
      render: (_, record) => (
        <Space direction="vertical" size={0}>
          <Text strong>{record.agentName || record.agentId || '全部智能体'}</Text>
          <Text type="secondary" style={{ fontSize: 12 }}>
            工作区：{record.workspaceId || '全局'}
          </Text>
        </Space>
      ),
    },
    {
      title: '放行范围',
      key: 'scope',
      render: (_, record) => (
        <Space direction="vertical" size={2}>
          <Tag color={record.leaseScope === 'current_task' ? 'purple' : 'cyan'}>
            {record.leaseScope === 'current_task' ? '当前任务周期' : '按工具与工作区作用域'}
          </Tag>
          {record.scopePattern && (
            <Text code style={{ fontSize: 12 }}>
              {record.scopePattern}
            </Text>
          )}
        </Space>
      ),
    },
    {
      title: '剩余有效时长',
      key: 'remaining',
      width: 170,
      render: (_, record) => (
        <Space size={6}>
          <ClockCircleOutlined style={{ color: '#1677ff' }} />
          <span>{formatLeaseRemaining(record)}</span>
        </Space>
      ),
    },
    {
      title: '创建时间',
      dataIndex: 'createdAtUtc',
      width: 170,
      render: (value?: string) => (value ? new Date(value).toLocaleString() : '-'),
    },
    {
      title: '操作',
      key: 'actions',
      width: 120,
      render: (_, record) => (
        <Popconfirm
          title="提前回收该临时放行租约？"
          description="回收后同类操作将立即重新进入审批流程。"
          okText="确认回收"
          cancelText="取消"
          okButtonProps={{ danger: true }}
          onConfirm={() => void handleRevokeLease(record)}
        >
          <Button
            size="small"
            danger
            icon={<StopOutlined />}
            loading={revokingLeaseId === record.leaseId}
            data-testid={`revoke-lease-${record.leaseId}`}
          >
            提前回收
          </Button>
        </Popconfirm>
      ),
    },
  ];

  return (
    <Space
      direction="vertical"
      size={16}
      style={{ width: '100%', marginBottom: 16 }}
      data-testid="low-noise-governance-panel"
    >
      {errorText && <Alert type="warning" showIcon message={errorText} />}

      <Card
        size="small"
        loading={loading && !stats && hotspots.length === 0}
        title={
          <Space size={8}>
            <SafetyCertificateOutlined style={{ color: '#52c41a' }} />
            <span>低打扰健康度看板</span>
          </Space>
        }
        extra={
          <Button
            size="small"
            icon={<ReloadOutlined />}
            loading={loading}
            onClick={() => void loadAll()}
          >
            刷新看板
          </Button>
        }
      >
        <Row gutter={[16, 16]}>
          <Col xs={12} sm={6}>
            <Statistic
              title="自动放行率"
              value={autoAllowRate ?? '-'}
              suffix={autoAllowRate !== null ? '%' : undefined}
              valueStyle={{
                color:
                  autoAllowRate !== null && autoAllowRate >= 85
                    ? '#3f8600'
                    : undefined,
              }}
            />
          </Col>
          <Col xs={12} sm={6}>
            <Statistic
              title="人工审批打扰次数"
              value={stats?.ticketNeedHumanCount ?? 0}
              suffix="次"
            />
          </Col>
          <Col xs={12} sm={6}>
            <Statistic
              title="待优化高频打扰热点"
              value={activeHotspots.length}
              suffix="项"
              valueStyle={{
                color: activeHotspots.length > 0 ? '#d46b08' : undefined,
              }}
            />
          </Col>
          <Col xs={12} sm={6}>
            <Statistic
              title="已启用白名单规则"
              value={stats?.enabledAllowlistRuleCount ?? 0}
              suffix="条"
            />
          </Col>
        </Row>

        <div style={{ marginTop: 16 }}>
          <Flex align="center" justify="space-between" style={{ marginBottom: 8 }}>
            <Space size={6}>
              <FireOutlined style={{ color: '#fa8c16' }} />
              <Text strong>高频人工打扰优化建议（近 24 小时）</Text>
            </Space>
            <Text type="secondary" style={{ fontSize: 12 }}>
              高频重复批准的操作可一键收编进白名单，持续降低打扰
            </Text>
          </Flex>
          {activeHotspots.length === 0 ? (
            <Empty
              image={Empty.PRESENTED_IMAGE_SIMPLE}
              description="当前没有待收编的高频打扰热点，自动审批策略运行平稳"
              style={{ margin: '8px 0' }}
            />
          ) : (
            <Space direction="vertical" size={8} style={{ width: '100%' }}>
              {activeHotspots.map((item) => (
                <Flex
                  key={item.hotspotId}
                  data-testid={`approval-hotspot-${item.hotspotId}`}
                  align="center"
                  justify="space-between"
                  wrap
                  gap={12}
                  style={{
                    padding: '10px 12px',
                    borderRadius: 8,
                    border: '1px solid rgba(250, 140, 22, 0.25)',
                    background: 'rgba(250, 140, 22, 0.05)',
                  }}
                >
                  <Space wrap size={8}>
                    <Tag color="orange">{systemLabel(item.toolName)}</Tag>
                    <Text strong>
                      近期已人工批准 {item.manualApproveCount} 次
                    </Text>
                    {item.scope && (
                      <Text code style={{ fontSize: 12 }}>
                        {item.scope}
                      </Text>
                    )}
                    {item.workspaceId && (
                      <Text type="secondary" style={{ fontSize: 12 }}>
                        工作区：{item.workspaceId}
                      </Text>
                    )}
                  </Space>
                  <Space size={8}>
                    <Button
                      size="small"
                      type="primary"
                      icon={<CheckCircleOutlined />}
                      loading={workingHotspotId === item.hotspotId}
                      disabled={workingHotspotId !== null}
                      onClick={() => void handlePromote(item)}
                      data-testid={`promote-hotspot-${item.hotspotId}`}
                    >
                      收编白名单
                    </Button>
                    <Button
                      size="small"
                      icon={<CloseOutlined />}
                      loading={workingHotspotId === item.hotspotId}
                      disabled={workingHotspotId !== null}
                      onClick={() => void handleDismiss(item)}
                      data-testid={`dismiss-hotspot-${item.hotspotId}`}
                    >
                      忽略
                    </Button>
                  </Space>
                </Flex>
              ))}
            </Space>
          )}
        </div>
      </Card>

      <Card
        size="small"
        title={
          <Space size={8}>
            <ClockCircleOutlined style={{ color: '#1677ff' }} />
            <span>生效中临时放行租约</span>
            <Tag color={activeLeases.length > 0 ? 'processing' : 'default'}>
              {activeLeases.length}
            </Tag>
          </Space>
        }
      >
        <Table<ToolApprovalLeaseDto>
          size="small"
          rowKey="leaseId"
          loading={loading && leases.length === 0}
          dataSource={activeLeases}
          columns={leaseColumns}
          pagination={activeLeases.length > 10 ? { pageSize: 10 } : false}
          scroll={{ x: 860 }}
          locale={{
            emptyText: '当前没有生效中的临时放行租约',
          }}
        />
      </Card>
    </Space>
  );
};

export default LowNoiseGovernancePanel;
