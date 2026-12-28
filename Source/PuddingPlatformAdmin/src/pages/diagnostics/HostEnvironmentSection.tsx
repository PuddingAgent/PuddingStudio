import { errorContent } from '@/components/RecoveryMessage';
import {
  DesktopOutlined,
  HddOutlined,
  ReloadOutlined,
  WarningOutlined,
} from '@ant-design/icons';
import {
  Alert,
  Button,
  Card,
  Col,
  Progress,
  Row,
  Segmented,
  Select,
  Space,
  Spin,
  Switch,
  Table,
  Tag,
  Typography,
} from 'antd';
import type { ColumnsType } from 'antd/es/table';
import React, { useCallback, useEffect, useRef, useState } from 'react';
import { getHostMetrics } from './api';
import {
  formatBytes,
  formatPercent,
  formatProcessStartTime,
  formatUptime,
  getDiskProgressStatus,
  getUsageStrokeColor,
} from './hostMetricsUtils';
import type { HostMetricsSnapshot, HostProcessItem } from './types';

const { Text, Title } = Typography;

const AUTO_REFRESH_INTERVAL_MS = 10_000;

export type HostEnvironmentSectionProps = {
  /** 父页面手动点击刷新时递增，用于触发同步刷新 */
  refreshSignal?: number;
};

const HostEnvironmentSection: React.FC<HostEnvironmentSectionProps> = ({
  refreshSignal = 0,
}) => {
  const [snapshot, setSnapshot] = useState<HostMetricsSnapshot | null>(null);
  const [loading, setLoading] = useState(true);
  const [loadProblem, setLoadProblem] = useState<string | null>(null);
  const [sortBy, setSortBy] = useState<'memory' | 'cpu'>('memory');
  const [topN, setTopN] = useState<number>(10);
  const [autoRefresh, setAutoRefresh] = useState<boolean>(true);
  const mountedRef = useRef(true);

  const fetchMetrics = useCallback(
    async (silent = false) => {
      if (!silent) {
        setLoading(true);
      }
      try {
        const data = await getHostMetrics({ topN, sortBy });
        if (!mountedRef.current) return;
        setSnapshot(data);
        setLoadProblem(null);
      } catch (e: any) {
        if (!mountedRef.current) return;
        setLoadProblem(e?.message || '获取本机环境指标失败');
      } finally {
        if (mountedRef.current && !silent) {
          setLoading(false);
        }
      }
    },
    [topN, sortBy],
  );

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
    };
  }, []);

  useEffect(() => {
    fetchMetrics(false);
  }, [fetchMetrics, refreshSignal]);

  useEffect(() => {
    if (!autoRefresh) return undefined;
    const timer = window.setInterval(() => {
      fetchMetrics(true);
    }, AUTO_REFRESH_INTERVAL_MS);
    return () => {
      window.clearInterval(timer);
    };
  }, [autoRefresh, fetchMetrics]);

  const activeProcesses: HostProcessItem[] = (() => {
    if (!snapshot?.processes.available) return [];
    if (sortBy === 'cpu') {
      return snapshot.processes.topByCpu?.length
        ? snapshot.processes.topByCpu
        : snapshot.processes.topProcesses || [];
    }
    return snapshot.processes.topByMemory?.length
      ? snapshot.processes.topByMemory
      : snapshot.processes.topProcesses || [];
  })();

  const hasDegradedDimension = Boolean(
    snapshot &&
      (!snapshot.cpu.available ||
        !snapshot.memory.available ||
        !snapshot.disks.available ||
        !snapshot.processes.available),
  );

  const processColumns: ColumnsType<HostProcessItem> = [
    {
      title: 'PID',
      dataIndex: 'pid',
      key: 'pid',
      width: 130,
      render: (pid: number, record) => (
        <Space size={6}>
          <Text code>{pid}</Text>
          {record.isCurrentProcess && <Tag color="blue">当前进程</Tag>}
        </Space>
      ),
    },
    {
      title: '进程名称',
      dataIndex: 'name',
      key: 'name',
      ellipsis: true,
    },
    {
      title: '内存占用',
      dataIndex: 'workingSetBytes',
      key: 'workingSetBytes',
      width: 130,
      align: 'right',
      render: (bytes: number) => formatBytes(bytes),
    },
    {
      title: 'CPU 占用',
      dataIndex: 'cpuPercent',
      key: 'cpuPercent',
      width: 110,
      align: 'right',
      render: (pct: number | null | undefined) => formatPercent(pct),
    },
    {
      title: '启动时间',
      dataIndex: 'startedAtUtc',
      key: 'startedAtUtc',
      width: 180,
      render: (iso: string | null | undefined) => (
        <Text type="secondary">{formatProcessStartTime(iso)}</Text>
      ),
    },
  ];

  return (
    <div style={{ marginTop: 24 }} data-testid="host-environment-section">
      <div
        style={{
          display: 'flex',
          flexWrap: 'wrap',
          justifyContent: 'space-between',
          alignItems: 'center',
          gap: 12,
          marginBottom: 16,
        }}
      >
        <Space wrap>
          <Title level={5} style={{ margin: 0 }}>
            <DesktopOutlined style={{ marginRight: 8 }} />
            本机环境
          </Title>
          {snapshot && (
            <Text type="secondary" style={{ fontSize: 12 }}>
              {snapshot.platform.osDescription} · {snapshot.platform.osArchitecture} ·
              运行时长 {formatUptime(snapshot.platform.uptimeSeconds)}
            </Text>
          )}
        </Space>

        <Space wrap size={12}>
          {snapshot && (
            <Text type="secondary" style={{ fontSize: 12 }}>
              更新于 {formatProcessStartTime(snapshot.collectedAtUtc)}
            </Text>
          )}
          <Space size={6}>
            <Text type="secondary" style={{ fontSize: 12 }}>
              自动刷新
            </Text>
            <Switch
              size="small"
              checked={autoRefresh}
              onChange={setAutoRefresh}
              aria-label="自动刷新本机环境指标"
            />
          </Space>
          <Button
            size="small"
            icon={<ReloadOutlined spin={loading} />}
            onClick={() => fetchMetrics(false)}
          >
            刷新
          </Button>
        </Space>
      </div>

      {loadProblem && (
        <Alert
          type="warning"
          showIcon
          closable
          onClose={() => setLoadProblem(null)}
          message={errorContent(loadProblem)}
          style={{ marginBottom: 16 }}
        />
      )}

      {hasDegradedDimension && (
        <Alert
          type="info"
          showIcon
          message="当前运行环境部分系统探针不可用，已自动降级展示可用指标。"
          style={{ marginBottom: 16 }}
        />
      )}

      <Spin spinning={loading && !snapshot}>
        <Row gutter={[16, 16]}>
          {/* ── CPU 卡片 ── */}
          <Col xs={24} md={12}>
            <Card
              size="small"
              title="CPU 占用"
              extra={
                snapshot && (
                  <Tag color={snapshot.cpu.available ? 'blue' : 'default'}>
                    {snapshot.cpu.available
                      ? `${snapshot.cpu.logicalProcessorCount} 逻辑核`
                      : '暂不可用'}
                  </Tag>
                )
              }
            >
              {snapshot ? (
                <>
                  <div
                    style={{
                      display: 'flex',
                      justifyContent: 'space-between',
                      marginBottom: 6,
                    }}
                  >
                    <Text>整机 CPU</Text>
                    <Text strong data-testid="host-cpu-percent">
                      {snapshot.cpu.available
                        ? formatPercent(snapshot.cpu.systemUsagePercent)
                        : '暂不可用'}
                    </Text>
                  </div>
                  <Progress
                    percent={
                      snapshot.cpu.available
                        ? Number((snapshot.cpu.systemUsagePercent ?? 0).toFixed(1))
                        : 0
                    }
                    showInfo={false}
                    strokeColor={getUsageStrokeColor(snapshot.cpu.systemUsagePercent)}
                    size="small"
                  />
                  <div
                    style={{
                      display: 'flex',
                      flexWrap: 'wrap',
                      justifyContent: 'space-between',
                      gap: 8,
                      marginTop: 10,
                    }}
                  >
                    <Text type="secondary" style={{ fontSize: 12 }}>
                      本进程 CPU：{formatPercent(snapshot.cpu.processUsagePercent)}
                    </Text>
                    {snapshot.cpu.loadAverage1m !== null &&
                      snapshot.cpu.loadAverage1m !== undefined && (
                        <Text type="secondary" style={{ fontSize: 12 }}>
                          1 分钟负载：{snapshot.cpu.loadAverage1m}
                        </Text>
                      )}
                  </div>
                </>
              ) : (
                <Text type="secondary">正在采集 CPU 指标…</Text>
              )}
            </Card>
          </Col>

          {/* ── 内存卡片 ── */}
          <Col xs={24} md={12}>
            <Card
              size="small"
              title="内存占用"
              extra={
                snapshot && (
                  <Tag color={snapshot.memory.available ? 'blue' : 'default'}>
                    {snapshot.memory.available
                      ? formatBytes(snapshot.memory.totalBytes)
                      : '暂不可用'}
                  </Tag>
                )
              }
            >
              {snapshot ? (
                <>
                  <div
                    style={{
                      display: 'flex',
                      justifyContent: 'space-between',
                      marginBottom: 6,
                    }}
                  >
                    <Text>物理内存</Text>
                    <Text strong data-testid="host-memory-percent">
                      {snapshot.memory.available
                        ? `${formatPercent(snapshot.memory.usedPercent)}（已用 ${formatBytes(snapshot.memory.usedBytes)} / 可用 ${formatBytes(snapshot.memory.availableBytes)}）`
                        : '物理内存探针暂不可用'}
                    </Text>
                  </div>
                  <Progress
                    percent={
                      snapshot.memory.available
                        ? Number((snapshot.memory.usedPercent ?? 0).toFixed(1))
                        : 0
                    }
                    showInfo={false}
                    strokeColor={getUsageStrokeColor(snapshot.memory.usedPercent)}
                    size="small"
                  />
                  <div
                    style={{
                      display: 'flex',
                      flexWrap: 'wrap',
                      justifyContent: 'space-between',
                      gap: 8,
                      marginTop: 10,
                    }}
                  >
                    <Text type="secondary" style={{ fontSize: 12 }}>
                      本进程工作集：{formatBytes(snapshot.memory.processWorkingSetBytes)}
                    </Text>
                    {snapshot.memory.processPrivateMemoryBytes !== null &&
                      snapshot.memory.processPrivateMemoryBytes !== undefined && (
                        <Text type="secondary" style={{ fontSize: 12 }}>
                          本进程私有内存：
                          {formatBytes(snapshot.memory.processPrivateMemoryBytes)}
                        </Text>
                      )}
                  </div>
                </>
              ) : (
                <Text type="secondary">正在采集内存指标…</Text>
              )}
            </Card>
          </Col>

          {/* ── 磁盘空间卡片 ── */}
          <Col span={24}>
            <Card
              size="small"
              title={
                <Space>
                  <HddOutlined />
                  <span>硬盘空间</span>
                  {snapshot && snapshot.disks.lowSpaceCount > 0 && (
                    <Tag color="red" icon={<WarningOutlined />}>
                      {snapshot.disks.lowSpaceCount} 个磁盘空间不足
                    </Tag>
                  )}
                </Space>
              }
            >
              {!snapshot ? (
                <Text type="secondary">正在采集磁盘指标…</Text>
              ) : !snapshot.disks.available ? (
                <Text type="secondary">磁盘指标当前不可用</Text>
              ) : snapshot.disks.drives.length === 0 ? (
                <Text type="secondary">未检测到可读磁盘</Text>
              ) : (
                <Row gutter={[16, 12]}>
                  {snapshot.disks.drives.map((drive) => (
                    <Col xs={24} sm={12} lg={8} key={drive.name}>
                      <div
                        data-testid={`disk-item-${drive.name}`}
                        style={{
                          padding: 10,
                          borderRadius: 6,
                          border: `1px solid ${drive.isLowSpace ? '#fecaca' : '#f0f0f0'}`,
                          backgroundColor: drive.isLowSpace ? '#fef2f2' : undefined,
                        }}
                      >
                        <div
                          style={{
                            display: 'flex',
                            justifyContent: 'space-between',
                            alignItems: 'center',
                            marginBottom: 6,
                          }}
                        >
                          <Space size={6}>
                            <Text strong>{drive.name}</Text>
                            {drive.volumeLabel && (
                              <Text type="secondary" style={{ fontSize: 12 }}>
                                {drive.volumeLabel}
                              </Text>
                            )}
                            {drive.driveFormat && <Tag>{drive.driveFormat}</Tag>}
                          </Space>
                          {drive.isLowSpace ? (
                            <Tag color="red">空间不足</Tag>
                          ) : (
                            <Text type="secondary" style={{ fontSize: 12 }}>
                              已用 {formatPercent(drive.usedPercent)}
                            </Text>
                          )}
                        </div>
                        <Progress
                          percent={Number(drive.usedPercent.toFixed(1))}
                          showInfo={false}
                          status={getDiskProgressStatus(drive)}
                          strokeColor={
                            drive.isLowSpace
                              ? '#ef4444'
                              : getUsageStrokeColor(drive.usedPercent)
                          }
                          size="small"
                        />
                        <div
                          style={{
                            display: 'flex',
                            justifyContent: 'space-between',
                            marginTop: 6,
                            fontSize: 12,
                          }}
                        >
                          <Text type="secondary">
                            可用 {formatBytes(drive.freeBytes)}（
                            {formatPercent(drive.freePercent)}）
                          </Text>
                          <Text type="secondary">
                            总计 {formatBytes(drive.totalBytes)}
                          </Text>
                        </div>
                      </div>
                    </Col>
                  ))}
                </Row>
              )}
            </Card>
          </Col>

          {/* ── 进程资源占用 Top 表 ── */}
          <Col span={24}>
            <Card
              size="small"
              title={
                <Space>
                  <span>进程资源占用 Top {topN}</span>
                  {snapshot?.processes.available && (
                    <Text type="secondary" style={{ fontSize: 12, fontWeight: 400 }}>
                      共 {snapshot.processes.totalProcessCount} 个进程
                    </Text>
                  )}
                </Space>
              }
              extra={
                <Space wrap size={8}>
                  <Segmented
                    size="small"
                    value={sortBy}
                    onChange={(val) => setSortBy(val as 'memory' | 'cpu')}
                    options={[
                      { label: '按内存', value: 'memory' },
                      { label: '按 CPU', value: 'cpu' },
                    ]}
                  />
                  <Select
                    size="small"
                    value={topN}
                    style={{ width: 92 }}
                    onChange={setTopN}
                    options={[
                      { label: 'Top 5', value: 5 },
                      { label: 'Top 10', value: 10 },
                      { label: 'Top 20', value: 20 },
                    ]}
                  />
                </Space>
              }
            >
              {!snapshot ? (
                <Text type="secondary">正在采集进程列表…</Text>
              ) : !snapshot.processes.available ? (
                <Text type="secondary">进程列表当前不可用</Text>
              ) : (
                <Table<HostProcessItem>
                  size="small"
                  rowKey="pid"
                  columns={processColumns}
                  dataSource={activeProcesses}
                  pagination={false}
                  scroll={{ x: 640 }}
                  locale={{ emptyText: '暂无进程数据' }}
                />
              )}
            </Card>
          </Col>
        </Row>
      </Spin>
    </div>
  );
};

export default HostEnvironmentSection;
