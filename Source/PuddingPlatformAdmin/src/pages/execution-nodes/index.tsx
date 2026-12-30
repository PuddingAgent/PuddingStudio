import {
  ClusterOutlined,
  EditOutlined,
  PauseCircleOutlined,
  PlayCircleOutlined,
  PlusOutlined,
  ReloadOutlined,
  SearchOutlined,
  SettingOutlined,
  StopOutlined,
} from '@ant-design/icons';
import { PageContainer } from '@ant-design/pro-components';
import { useAccess, useLocation } from '@umijs/max';
import {
  Alert,
  App,
  Badge,
  Button,
  Card,
  Col,
  Descriptions,
  Empty,
  Flex,
  Form,
  Input,
  Radio,
  Row,
  Select,
  Space,
  Statistic,
  Table,
  Tag,
  Tooltip,
  Typography,
} from 'antd';
import type { ColumnsType } from 'antd/es/table';
import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { errorContent } from '@/components/RecoveryMessage';
import { ResponsiveModal as Modal } from '@/components/ResponsiveOverlay';
import { useViewportMode } from '@/hooks/useViewportMode';
import {
  listWorkspaceAgents,
  listWorkspaces,
  type WorkspaceAgentDto,
  type WorkspaceWithPermDto,
} from '@/services/platform/api';
import {
  extractNodeApiError,
  extractNodeCapabilityTags,
  formatNodeOsArch,
  formatRelativeHeartbeat,
  getNodeDisabledReason,
  getNodeStateMeta,
  listDistributedNodes,
  renameDistributedNode,
  setDistributedNodeDrain,
  type DistributedNodeDto,
  type DistributedNodeListResponse,
  type DistributedNodeState,
} from '@/services/platform/distributedNodesApi';
import JoinNodeModal from './JoinNodeModal';
import { type BindingAction, NodeBindingModal } from './NodeBindingModal';
import { NodeOpsGuideModal } from './NodeOpsGuideModal';
import { RevokeNodeModal } from './RevokeNodeModal';

const { Text } = Typography;

interface RenameFormValues {
  name: string;
}

type StatusFilter = 'all' | 'abnormal' | DistributedNodeState;

function matchesStatus(node: DistributedNodeDto, filter: StatusFilter) {
  if (filter === 'all') return true;
  const state = node.draining && node.state !== 'Revoked' ? 'Draining' : node.state;
  return filter === 'abnormal'
    ? ['Offline', 'Suspect', 'Fenced'].includes(state)
    : state === filter;
}

const ExecutionNodesPage: React.FC = () => {
  const access = useAccess();
  const canAdmin = Boolean(access?.canAdmin);
  const mobile = useViewportMode() === 'mobile';
  const { message } = App.useApp();
  const location = useLocation();

  const initialWorkspaceId = useMemo(() => {
    const params = new URLSearchParams(location.search);
    return params.get('workspaceId')?.trim() || '';
  }, [location.search]);

  const [workspaces, setWorkspaces] = useState<WorkspaceWithPermDto[]>([]);
  const [workspaceId, setWorkspaceId] = useState<string>(initialWorkspaceId);
  const [workspacesLoading, setWorkspacesLoading] = useState(true);

  const [nodeData, setNodeData] = useState<DistributedNodeListResponse | null>(null);
  const [agents, setAgents] = useState<WorkspaceAgentDto[] | null>(null);
  const [bindingAction, setBindingAction] = useState<BindingAction>();
  const latestLoad = useRef(0);
  const [loading, setLoading] = useState(false);
  const [loadFailedText, setLoadFailedText] = useState<string | null>(null);
  const [actionNodeId, setActionNodeId] = useState<string | null>(null);

  const [joinOpen, setJoinOpen] = useState(false);
  const [guide, setGuide] = useState<DistributedNodeDto>();
  const [revokeTarget, setRevokeTarget] = useState<DistributedNodeDto>();
  const [status, setStatus] = useState<StatusFilter>('all');
  const [search, setSearch] = useState('');
  const resetFilters = () => {
    setStatus('all');
    setSearch('');
  };
  const [renameTarget, setRenameTarget] = useState<DistributedNodeDto | null>(null);
  const [renaming, setRenaming] = useState(false);
  const [renameForm] = Form.useForm<RenameFormValues>();

  useEffect(() => {
    let active = true;
    setWorkspacesLoading(true);
    listWorkspaces()
      .then((list) => {
        if (!active) return;
        setWorkspaces(list);
        setWorkspaceId((current) => {
          if (current && list.some((w) => w.workspaceId === current)) {
            return current;
          }
          const preferred =
            list.find((w) => w.workspaceId === 'default') ?? list[0];
          return preferred?.workspaceId ?? current ?? 'default';
        });
      })
      .catch(() => {
        if (!active) return;
        setWorkspaceId((current) => current || 'default');
      })
      .finally(() => {
        if (active) setWorkspacesLoading(false);
      });
    return () => {
      active = false;
    };
  }, []);

  const loadNodes = useCallback(async () => {
    if (!workspaceId) return;
    const requestId = ++latestLoad.current;
    setLoading(true);
    setLoadFailedText(null);
    try {
      const [res, wsAgents] = await Promise.all([
        listDistributedNodes(workspaceId),
        listWorkspaceAgents(workspaceId).catch(() => null),
      ]);
      if (requestId !== latestLoad.current) return;
      setNodeData(res);
      setAgents(wsAgents);
    } catch (err) {
      if (requestId !== latestLoad.current) return;
      setLoadFailedText(extractNodeApiError(err, '读取工作节点列表失败，请重试。'));
    } finally {
      if (requestId === latestLoad.current) setLoading(false);
    }
  }, [workspaceId]);

  useEffect(() => {
    setBindingAction(undefined);
    setRevokeTarget(undefined);
    setGuide(undefined);
    setJoinOpen(false);
    resetFilters();
    setNodeData(null);
    setAgents(null);
    void loadNodes();
    return () => { latestLoad.current += 1; };
  }, [workspaceId, loadNodes]);

  const currentWorkspace = useMemo(
    () => workspaces.find((w) => w.workspaceId === workspaceId),
    [workspaces, workspaceId],
  );

  const agentNameMap = useMemo(() => {
    const map = new Map<string, string>();
    for (const item of agents ?? []) {
      map.set(item.agentId, item.displayName || item.name || item.agentId);
    }
    return map;
  }, [agents]);

  const nodes = nodeData?.nodes ?? [];
  const enabled = Boolean(nodeData?.enabled);
  const query = search.trim().toLowerCase();
  const filtered = nodes.filter((node) =>
    matchesStatus(node, status) && node.name.toLowerCase().includes(query),
  );

  const summary = useMemo(() => {
    const total = nodes.length;
    const online = nodes.filter((n) => n.state === 'Online' && !n.draining).length;
    const available = nodes.filter(
      (n) => n.selectable && n.state === 'Online' && !n.draining && !n.agentId,
    ).length;
    const occupied = nodes.filter((n) => Boolean(n.agentId) && n.state !== 'Revoked').length;
    return { total, online, available, occupied };
  }, [nodes]);

  const openRenameModal = (node: DistributedNodeDto) => {
    setRenameTarget(node);
    renameForm.setFieldsValue({ name: node.name });
  };

  const handleRenameSubmit = async () => {
    if (!renameTarget || !workspaceId) return;
    try {
      const values = await renameForm.validateFields();
      const trimmed = values.name.trim();
      setRenaming(true);
      await renameDistributedNode(workspaceId, renameTarget.nodeId, trimmed);
      message.success(`已将节点重命名为「${trimmed}」`);
      setRenameTarget(null);
      await loadNodes();
    } catch (err) {
      if (err && typeof err === 'object' && 'errorFields' in err) return;
      message.error(errorContent(extractNodeApiError(err, '节点重命名失败，请重试。')));
    } finally {
      setRenaming(false);
    }
  };

  const handleToggleDrain = async (node: DistributedNodeDto) => {
    if (!workspaceId) return;
    const nextDraining = !node.draining;
    setActionNodeId(node.nodeId);
    try {
      await setDistributedNodeDrain(workspaceId, node.nodeId, nextDraining);
      message.success(
        nextDraining
          ? `节点「${node.name}」已暂停派单`
          : `节点「${node.name}」已恢复派单`,
      );
      await loadNodes();
    } catch (err) {
      message.error(errorContent(extractNodeApiError(err, '更新节点派单状态失败，请重试。')));
    } finally {
      setActionNodeId(null);
    }
  };

  const columns: ColumnsType<DistributedNodeDto> = [
    {
      title: '节点名称',
      dataIndex: 'name',
      key: 'name',
      width: 160,
      render: (_, record) => (
        <Space direction="vertical" size={0}>
          <Text strong style={{ overflowWrap: 'anywhere' }}>{record.name}</Text>
          <Tooltip title={record.nodeId}>
            <Text type="secondary" style={{ fontSize: 12 }}>
              {record.nodeId.slice(0, 8)}
            </Text>
          </Tooltip>
        </Space>
      ),
    },
    {
      title: '系统 / 架构',
      key: 'osArch',
      width: 130,
      render: (_, record) => formatNodeOsArch(record),
    },
    {
      title: '能力摘要',
      key: 'capabilities',
      width: 150,
      render: (_, record) => {
        const tags = extractNodeCapabilityTags(record.capabilities);
        if (!tags.length) return <Text type="secondary">—</Text>;
        return (
          <Space size={[4, 4]} wrap>
            {tags.map((tag) => (
              <Tag key={tag} bordered={false} style={{ whiteSpace: 'normal', overflowWrap: 'anywhere' }}>
                {tag}
              </Tag>
            ))}
          </Space>
        );
      },
    },
    {
      title: '状态',
      key: 'state',
      width: 115,
      render: (_, record) => {
        const meta = getNodeStateMeta(record.state, record.draining);
        return (
          <Space size={6} wrap>
            <Badge status={meta.badgeStatus} text={meta.label} />
            {record.state === 'Online' &&
              !record.draining &&
              typeof record.rttMs === 'number' && (
                <Text type="secondary" style={{ fontSize: 12 }}>
                  {record.rttMs} ms
                </Text>
              )}
          </Space>
        );
      },
    },
    {
      title: '最后心跳',
      key: 'lastHeartbeat',
      width: 105,
      render: (_, record) => {
        const text = formatRelativeHeartbeat(record.lastHeartbeat);
        if (!record.lastHeartbeat) {
          return <Text type="secondary">{text}</Text>;
        }
        return (
          <Tooltip title={new Date(record.lastHeartbeat).toLocaleString('zh-CN')}>
            <span>{text}</span>
          </Tooltip>
        );
      },
    },
    {
      title: '绑定智能体',
      key: 'agentId',
      width: 160,
      render: (_, record) => {
        const unavailable = getNodeDisabledReason(record, { canAdmin });
        const busy = loading || Boolean(loadFailedText) || record.nodeId === actionNodeId;
        const label = record.agentId && (agentNameMap.get(record.agentId) ?? record.agentId);
        return (
          <Space size={[4, 0]} wrap>
            {label ? (
              <Tooltip title={record.agentId}>
                <Tag color="blue" style={{ maxWidth: 150, whiteSpace: 'normal', overflowWrap: 'anywhere' }}>{label}</Tag>
              </Tooltip>
            ) : <Tag color="green">空闲</Tag>}
            {canAdmin && enabled && (record.agentId ? (
              <Space size={2}>
                {(['改绑', '解绑'] as const).map((mode) => (
                  <Button
                    key={mode} size="small" type="link" disabled={busy}
                    aria-label={`${mode}智能体 · ${record.name}`}
                    onClick={() => setBindingAction({ mode, node: record })}
                  >{mode}</Button>
                ))}
              </Space>
            ) : (
              <Tooltip title={unavailable}>
                <Button
                  size="small" type="link" disabled={busy || !!unavailable}
                  aria-label={`绑定智能体 · ${record.name}`}
                  onClick={() => setBindingAction({ mode: '绑定', node: record })}
                >绑定</Button>
              </Tooltip>
            ))}
          </Space>
        );
      },
    },
    {
      title: '操作',
      key: 'actions',
      fixed: mobile ? false : 'right',
      width: 220,
      render: (_, record) => {
        const revoked = record.state === 'Revoked';
        const busy = loading || Boolean(loadFailedText) || actionNodeId === record.nodeId;
        const readOnlyTip = '仅管理员可执行此操作';
        return (
          <Space size={4} wrap>
            <Tooltip title={canAdmin ? '重命名节点' : readOnlyTip}>
              <Button
                size="small"
                icon={<EditOutlined />}
                disabled={!canAdmin || busy}
                onClick={() => openRenameModal(record)}
              >
                重命名
              </Button>
            </Tooltip>
            <Tooltip
              title={
                !canAdmin
                  ? readOnlyTip
                  : revoked
                    ? '节点已吊销'
                    : record.draining
                      ? '恢复接收新操作'
                      : '暂停派发新操作'
              }
            >
              <Button
                size="small"
                icon={record.draining ? <PlayCircleOutlined /> : <PauseCircleOutlined />}
                disabled={!canAdmin || revoked || busy}
                loading={actionNodeId === record.nodeId}
                onClick={() => void handleToggleDrain(record)}
              >
                {record.draining ? '恢复派单' : '暂停派单'}
              </Button>
            </Tooltip>
            <Button
              size="small"
              onClick={() => setGuide(record)}
            >
              升级/卸载指引
            </Button>
            <Tooltip title={!canAdmin ? readOnlyTip : revoked ? '节点已吊销' : '永久吊销节点'}>
              <Button
                size="small"
                danger
                icon={<StopOutlined />}
                disabled={!canAdmin || !enabled || revoked || busy}
                onClick={() => setRevokeTarget(record)}
              >
                吊销
              </Button>
            </Tooltip>
          </Space>
        );
      },
    },
  ];

  const joinDisabledReason = !canAdmin
    ? '仅系统管理员可生成加入命令'
    : !enabled
      ? '请先在站点配置中开启分布式工作节点'
      : undefined;

  return (
    <PageContainer
      header={{
        title: (
          <Space>
            <ClusterOutlined />
            <span>工作节点</span>
          </Space>
        ),
        subTitle: '管理当前工作区可调度的远端执行主机，每台节点同时仅绑定一个智能体',
        extra: [
          <Select
            key="workspace"
            aria-label="选择工作区"
            style={{ minWidth: 180 }}
            loading={workspacesLoading}
            value={workspaceId || undefined}
            disabled={Boolean(bindingAction || revokeTarget || guide || joinOpen)}
            onChange={(value) => setWorkspaceId(value)}
            options={workspaces.map((w) => ({
              label: w.name,
              value: w.workspaceId,
            }))}
            placeholder="选择工作区"
          />,
          <Button
            key="refresh"
            icon={<ReloadOutlined />}
            loading={loading}
            onClick={() => void loadNodes()}
          >
            刷新
          </Button>,
          <Tooltip key="pair" title={joinDisabledReason}>
            <Button
              type="primary"
              icon={<PlusOutlined />}
              disabled={Boolean(joinDisabledReason) || loading || !workspaceId}
              onClick={() => setJoinOpen(true)}
            >
              生成加入命令
            </Button>
          </Tooltip>,
        ],
      }}
    >
      <Space direction="vertical" size={16} style={{ width: '100%' }}>
        <Card
          size="small"
          title={
            <Space>
              <SettingOutlined />
              <span>站点设置 · 分布式工作节点开关</span>
            </Space>
          }
          extra={
            nodeData ? (
              <Tag
                color={enabled ? 'success' : 'default'}
                data-testid="distributed-nodes-enabled-tag"
              >
                {enabled ? '已启用' : '未启用（默认关闭）'}
              </Tag>
            ) : null
          }
        >
          <Descriptions size="small" column={{ xs: 1, sm: 2, md: 3 }}>
            <Descriptions.Item label="配置项">
              <Text code>Execution:DistributedNodes:Enabled</Text>
            </Descriptions.Item>
            <Descriptions.Item label="当前状态">
              {nodeData ? (
                enabled ? (
                  <Badge status="success" text="已启用 · 可接入远端工作节点" />
                ) : (
                  <Badge status="default" text="已关闭 · 仅使用本机节点" />
                )
              ) : (
                <Text type="secondary">读取中…</Text>
              )}
            </Descriptions.Item>
            <Descriptions.Item label="默认本机标识">
              <Text code>{nodeData?.local || 'local'}</Text>
            </Descriptions.Item>
          </Descriptions>
          {nodeData && !enabled && (
            <Alert
              type="info"
              showIcon
              style={{ marginTop: 12 }}
              message="分布式工作节点当前未启用"
              description="当前所有智能体均在本机运行。如需跨机器接入工作节点，请在站点配置文件 config/system.json 中将 Execution.DistributedNodes.Enabled 设为 true 并重启 Core。"
            />
          )}
        </Card>

        {!canAdmin && (
          <Alert
            type="info"
            showIcon
            data-testid="execution-nodes-readonly-banner"
            message="当前账号仅有只读权限"
            description="您可以查看工作节点与绑定情况。请联系管理员更改绑定或管理节点。"
          />
        )}

        {enabled && (
          <Row gutter={[12, 12]}>
            <Col xs={12} sm={6}>
              <Card size="small">
                <Statistic title="节点总数" value={summary.total} />
              </Card>
            </Col>
            <Col xs={12} sm={6}>
              <Card size="small">
                <Statistic
                  title="在线节点"
                  value={summary.online}
                  valueStyle={{ color: '#389e0d' }}
                />
              </Card>
            </Col>
            <Col xs={12} sm={6}>
              <Card size="small">
                <Statistic
                  title="空闲可选"
                  value={summary.available}
                  valueStyle={{ color: '#1677ff' }}
                />
              </Card>
            </Col>
            <Col xs={12} sm={6}>
              <Card size="small">
                <Statistic title="已绑定智能体" value={summary.occupied} />
              </Card>
            </Col>
          </Row>
        )}

        {loadFailedText && (
          <Alert
            type="error"
            showIcon
            message="无法读取工作节点"
            description={errorContent(loadFailedText)}
            action={
              <Button size="small" onClick={() => void loadNodes()}>
                重试
              </Button>
            }
          />
        )}

        <Card title="工作节点列表">
          {enabled && nodes.length > 0 && (
            <Flex wrap gap={12} align="center" justify="space-between" style={{ marginBottom: 16 }}>
              <Radio.Group
                aria-label="按节点状态筛选"
                value={status}
                onChange={(event) => setStatus(event.target.value)}
                options={[
                  { value: 'all', label: '全部' },
                  { value: 'Online', label: '在线' },
                  { value: 'Offline', label: '离线' },
                  { value: 'Draining', label: '暂停派单' },
                  { value: 'abnormal', label: '异常' },
                  { value: 'Revoked', label: '已吊销' },
                ]}
              />
              <Input
                allowClear
                prefix={<SearchOutlined />}
                aria-label="搜索节点名称"
                placeholder="搜索节点名称"
                value={search}
                onChange={(event) => setSearch(event.target.value)}
                style={{ width: 240, maxWidth: '100%' }}
              />
            </Flex>
          )}
          <Table<DistributedNodeDto>
            rowKey="nodeId"
            loading={loading}
            columns={columns}
            dataSource={filtered}
            pagination={false}
            scroll={{ x: 1040 }}
            locale={{
              emptyText: nodes.length > 0 ? (
                <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="没有符合当前筛选条件的节点">
                  <Button onClick={resetFilters}>清除筛选</Button>
                </Empty>
              ) : (
                <Empty
                  image={Empty.PRESENTED_IMAGE_SIMPLE}
                  description={
                    enabled
                      ? '当前工作区尚未接入远端工作节点'
                      : '分布式工作节点未启用，暂不显示远端节点'
                  }
                >
                  {enabled && canAdmin && (
                    <Button
                      type="primary"
                      icon={<PlusOutlined />}
                      onClick={() => setJoinOpen(true)}
                    >
                      生成加入命令
                    </Button>
                  )}
                </Empty>
              ),
            }}
          />
        </Card>
      </Space>

      {guide && <NodeOpsGuideModal node={guide} onClose={() => setGuide(undefined)} />}
      {revokeTarget && canAdmin && enabled && (
        <RevokeNodeModal
          workspaceId={workspaceId}
          node={revokeTarget}
          agentName={revokeTarget.agentId ? agentNameMap.get(revokeTarget.agentId) : undefined}
          onClose={() => setRevokeTarget(undefined)}
          onRefresh={() => {
            setRevokeTarget(undefined);
            void loadNodes();
          }}
        />
      )}
      {bindingAction && canAdmin && enabled && (
        <NodeBindingModal
          workspaceId={workspaceId}
          action={bindingAction}
          agents={agents}
          nodes={nodes}
          onClose={() => setBindingAction(undefined)}
          onRefresh={() => {
            setBindingAction(undefined);
            void loadNodes();
          }}
        />
      )}
      <JoinNodeModal
        open={joinOpen}
        workspaceId={workspaceId}
        workspaceName={currentWorkspace?.name}
        onClose={() => setJoinOpen(false)}
      />

      <Modal
        open={Boolean(renameTarget)}
        title="重命名工作节点"
        okText="保存"
        cancelText="取消"
        confirmLoading={renaming}
        onOk={() => void handleRenameSubmit()}
        onCancel={() => {
          if (!renaming) setRenameTarget(null);
        }}
        destroyOnHidden
      >
        <Form form={renameForm} layout="vertical" style={{ marginTop: 12 }}>
          <Form.Item
            name="name"
            label="节点名称"
            rules={[
              { required: true, whitespace: true, message: '请输入节点名称' },
              { max: 100, message: '节点名称不能超过 100 个字符' },
            ]}
          >
            <Input maxLength={100} placeholder="例如：Ubuntu 构建机" />
          </Form.Item>
        </Form>
      </Modal>
    </PageContainer>
  );
};

export default ExecutionNodesPage;
