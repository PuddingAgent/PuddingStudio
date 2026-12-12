import { PageContainer, ProTable } from '@ant-design/pro-components';
import type { ProColumns } from '@ant-design/pro-components';
import {
  Alert, Button, Spin,
  Badge,
  Radio,
  Select,
  Space,
  Tag,
  Timeline,
  Typography,
} from 'antd';
import {
  ClockCircleOutlined,
  SwapOutlined,
  ToolOutlined,
  CloseCircleOutlined,
  CheckCircleOutlined,
  TableOutlined,
  FieldTimeOutlined,
} from '@ant-design/icons';
import React, { useEffect, useState } from 'react';
import { listSessions, listWorkspaces, type SessionRecord, type SessionStatus, type WorkspaceWithPermDto } from '@/services/platform/api';

const { Text } = Typography;

const statusConfig: Record<SessionStatus, { badge: 'success' | 'processing' | 'default' | 'error' | 'warning'; label: string }> = {
  Active: { badge: 'processing', label: '活跃' },
  Idle: { badge: 'warning', label: '空闲' },
  Completed: { badge: 'success', label: '已完成' },
  Failed: { badge: 'error', label: '失败' },
  Frozen: { badge: 'default', label: '已冻结' },
};

const sessionTypeLabel: Record<string, string> = {
  ServiceSession: '服务会话',
  TaskSession: '任务会话',
  AuditSession: '审计会话',
};

/** Timeline 节点颜色映射：会话开始灰、Agent切换紫、工具调用青、失败红、完成绿 */
const getTimelineDotColor = (status: SessionStatus): string => {
  switch (status) {
    case 'Active': return 'var(--pudding-admin-accent)';
    case 'Completed': return '#22c55e';  // 完成 → 绿
    case 'Failed': return '#ef4444';     // 失败 → 红
    case 'Frozen': return '#9ca3af';     // 冻结 → 灰
    case 'Idle': return '#f97316';       // 空闲 → 橙(警告)
    default: return '#6b7280';
  }
};

const getTimelineIcon = (status: SessionStatus): React.ReactNode => {
  switch (status) {
    case 'Active': return <SwapOutlined />;
    case 'Completed': return <CheckCircleOutlined />;
    case 'Failed': return <CloseCircleOutlined />;
    case 'Idle': return <ClockCircleOutlined />;
    default: return <ClockCircleOutlined />;
  }
};

type ViewMode = 'table' | 'timeline';

const SessionPage: React.FC = () => {
  const [viewMode, setViewMode] = useState<ViewMode>('table');
  const [selectedWorkspace, setSelectedWorkspace] = useState<string | undefined>();
  const [selectedAgent, setSelectedAgent] = useState<string | undefined>();
  const [selectedStatus, setSelectedStatus] = useState<SessionStatus | undefined>();
  const [workspaceOptions, setWorkspaceOptions] = useState<{ label: string; value: string }[]>([]);

  const [attempt, setAttempt] = useState(0);
  const [workspaceError, setWorkspaceError] = useState('');
  const [agents, setAgents] = useState<string[]>([]);
  useEffect(() => {
    let cancelled = false;
    setWorkspaceError('');
    listWorkspaces().then((ws: WorkspaceWithPermDto[]) => {
      if (cancelled) return;
      setWorkspaceOptions(ws.map((w) => ({ label: w.name, value: w.workspaceId })));
      if (!ws.length) setWorkspaceError('没有可访问的工作区。');
      else setSelectedWorkspace((ws.find(w => w.workspaceId === 'default') ?? ws[0]).workspaceId);
    }).catch(() => { if (!cancelled) setWorkspaceError('工作区加载失败，请重试。'); });
    return () => { cancelled = true; };
  }, [attempt]);

  // The session service exposes per-workspace lists. Only fan out on an explicit request for all.
  const request = async (params: { workspaceId?: string; agent?: string; state?: SessionStatus }) => {
    const scopes = params.workspaceId ? [params.workspaceId] : workspaceOptions.map(w => w.value);
    const data = (await Promise.all(scopes.map(scope => listSessions(scope)))).flat();
    setAgents(Array.from(new Set(data.map(s => s.agentTemplateId).filter(Boolean))).sort());
    const filtered = data.filter(s => (!params.agent || s.agentTemplateId === params.agent)
      && (!params.state || s.status === params.state)).sort((a, b) =>
        new Date(b.lastActiveAt).getTime() - new Date(a.lastActiveAt).getTime());
    return { data: filtered, success: true, total: filtered.length };
  };
  const params = { workspaceId: selectedWorkspace, agent: selectedAgent, state: selectedStatus };

  // 表格列定义
  const columns: ProColumns<SessionRecord>[] = [
    {
      title: '会话编号',
      dataIndex: 'sessionId',
      copyable: true,
      width: 200,
      ellipsis: true,
      render: (_, record) => (
        <Text code style={{ fontSize: 12 }}>{record.sessionId}</Text>
      ),
    },
    {
      title: '工作区',
      dataIndex: 'workspaceId',
      ellipsis: true,
      width: 120,
    },
    {
      title: 'Agent 模板',
      dataIndex: 'agentTemplateId',
      ellipsis: true,
      width: 140,
    },
    {
      title: '渠道',
      dataIndex: 'channelId',
      width: 100,
      render: (val) => <Tag color="blue">{String(val)}</Tag>,
    },
    {
      title: '类型',
      dataIndex: 'sessionType',
      width: 100,
      render: (val) => sessionTypeLabel[String(val)] ?? String(val),
    },
    {
      title: '状态',
      dataIndex: 'status',
      width: 90,
      render: (_, record) => {
        const cfg = statusConfig[record.status] ?? { badge: 'default', label: record.status };
        return <Badge status={cfg.badge} text={cfg.label} />;
      },
    },
    {
      title: '用户',
      dataIndex: 'ownerUserId',
      ellipsis: true,
      width: 120,
    },
    {
      title: '创建时间',
      dataIndex: 'createdAt',
      valueType: 'dateTime',
      width: 170,
      render: (_, record) => new Date(record.createdAt).toLocaleString('zh-CN'),
    },
    {
      title: '最近活跃',
      dataIndex: 'lastActiveAt',
      valueType: 'dateTime',
      width: 170,
      render: (_, record) => new Date(record.lastActiveAt).toLocaleString('zh-CN'),
    },
  ];

  // 筛选器工具栏
  const filterBar = (
    <Space wrap>
      <Select
        placeholder="全部工作区"
        allowClear
        style={{ width: 180 }}
        value={selectedWorkspace}
        onChange={(val) => { setSelectedWorkspace(val); setSelectedAgent(undefined); setAgents([]); }}
        options={workspaceOptions}
      />
      <Select
        placeholder="筛选智能体"
        allowClear
        style={{ width: 180 }}
        value={selectedAgent}
        onChange={(val) => setSelectedAgent(val)}
        options={agents.map(value => ({ value, label: value }))}
      />
      <Select
        placeholder="筛选状态"
        allowClear
        style={{ width: 140 }}
        value={selectedStatus}
        onChange={(val) => setSelectedStatus(val)}
        options={[
          { label: '活跃', value: 'Active' },
          { label: '空闲', value: 'Idle' },
          { label: '已完成', value: 'Completed' },
          { label: '失败', value: 'Failed' },
          { label: '已冻结', value: 'Frozen' },
        ]}
      />
      <Radio.Group
        value={viewMode}
        onChange={(e) => setViewMode(e.target.value)}
        optionType="button"
        buttonStyle="solid"
        size="small"
      >
        <Radio.Button value="table"><TableOutlined /> 表格</Radio.Button>
        <Radio.Button value="timeline"><FieldTimeOutlined /> 时间线</Radio.Button>
      </Radio.Group>
    </Space>
  );

  return (
    <PageContainer
      header={{
        title: '会话记录',
        subTitle: '按工作区查看历史会话',
        extra: filterBar,
      }}
    >
      {workspaceError ? <Alert type="warning" message={workspaceError} action={<Button onClick={() => setAttempt(n => n + 1)}>重试</Button>} />
        : !workspaceOptions.length ? <Spin /> : viewMode === 'table' ? (
        <ProTable<SessionRecord, typeof params>
          rowKey="sessionId"
          columns={columns}
          request={request}
          params={params}
          search={false}
          pagination={{ pageSize: 20 }}
          options={{ reload: true, density: true }}
          cardBordered
          scroll={{ x: 1200 }}
        />
      ) : (
        <ProTable<SessionRecord, typeof params>
          rowKey="sessionId"
          columns={[]}
          request={request}
          params={params}
          search={false}
          pagination={{ pageSize: 20 }}
          options={{ reload: true }}
          cardBordered
          tableRender={(_, tableProps) => {
            const items = (tableProps?.dataSource ?? []) as SessionRecord[];
            if (items.length === 0) {
              return (
                <div style={{ textAlign: 'center', padding: 48, color: 'var(--pudding-admin-text-muted)' }}>
                  暂无会话记录
                </div>
              );
            }
            return (
              <div style={{ padding: '24px 32px' }}>
                <Timeline
                  mode="left"
                  items={items.map((session) => {
                    const cfg = statusConfig[session.status] ?? { badge: 'default' as const, label: session.status };
                    const dotColor = getTimelineDotColor(session.status);
                    return {
                      color: dotColor,
                      dot: <span style={{ color: dotColor, fontSize: 14 }}>{getTimelineIcon(session.status)}</span>,
                      children: (
                        <div
                          style={{
                            background: 'rgba(250,250,247,0.72)',
                            backdropFilter: 'blur(8px)',
                            borderRadius: 12,
                            padding: '12px 16px',
                            border: `1px solid ${dotColor}22`,
                            marginBottom: 4,
                          }}
                        >
                          <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginBottom: 4 }}>
                            <Text strong style={{ fontSize: 14 }}>
                              {session.title || session.sessionId.slice(0, 12)}
                            </Text>
                            <Badge status={cfg.badge} text={cfg.label} />
                          </div>
                          <Space size={12} wrap style={{ fontSize: 12 }}>
                            <Text type="secondary">
                              <Text code style={{ fontSize: 11 }}>{session.sessionId.slice(0, 16)}…</Text>
                            </Text>
                            <Text type="secondary">工作区 · {session.workspaceId}</Text>
                            <Text type="secondary">智能体 · {session.agentTemplateId}</Text>
                            <Text type="secondary">用户: {session.ownerUserId}</Text>
                            <Text type="secondary">
                              {new Date(session.createdAt).toLocaleString('zh-CN')}
                            </Text>
                          </Space>
                        </div>
                      ),
                    };
                  })}
                />
              </div>
            );
          }}
        />
      )}
    </PageContainer>
  );
};

export default SessionPage;
