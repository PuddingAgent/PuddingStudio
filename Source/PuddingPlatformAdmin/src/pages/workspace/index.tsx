import { errorContent } from '@/components/RecoveryMessage';
/**
 * Workspace 页面 — 去 Pro 模板化样板页
 *
 * 使用 Pudding wrapper 组件：PuddingPageHeader、PuddingToolbar、PuddingDataTable、PuddingStatusBadge、PuddingEntityCard。
 * 桌面端默认表格视图，卡片视图作为辅助。
 * 不使用 PageContainer、ProTable、DefaultFooter。
 */
import {
  DeleteOutlined,
  EnterOutlined,
  LogoutOutlined,
  PlusOutlined,
  ReloadOutlined,
  SettingOutlined,
  AppstoreOutlined,
  TableOutlined,
} from '@ant-design/icons';
import {
  App,
  Button,
  Col,
  Form,
  Input,
  Modal,
  Popconfirm,
  Row,
  Segmented,
  Select,
  Space,
  Tag,
  Tooltip,
  Typography,
} from 'antd';
import type { ColumnsType } from 'antd/es/table';
import dayjs from 'dayjs';
import React, { useCallback, useEffect, useMemo, useState } from 'react';
import { history, useModel } from '@umijs/max';
import { outLogin } from '@/services/ant-design-pro/api';
import {
  createWorkspace,
  deleteWorkspace,
  listWorkspaceAgents,
  listTeams,
  listWorkspaces,
  type CreateWorkspaceRequest,
  type WorkspaceWithPermDto,
} from '@/services/platform/api';
import {
  PuddingPageHeader,
  PuddingToolbar,
  PuddingDataTable,
  PuddingStatusBadge,
  PuddingEntityCard,
} from '@/components';
import type { PuddingStatusTone } from '@/components';
import {
  buildChatPath,
  buildWorkspaceSettingsPath,
  canManageWorkspaceAccess,
  clearRecentWorkspaceVisit,
  getCurrentUserCacheKey,
  getWorkspaceAccessLevelColor,
  getWorkspaceAccessLevelLabel,
  readRecentWorkspaceVisit,
} from '@/utils/workspaceNavigation';
import {
  WorkspacePathFormItems,
} from '@/components/WorkspacePathPicker';
import {
  buildCreateProjectBasePathPayload,
  extractApiErrorMessage,
} from '@/components/WorkspacePathPicker/pathValidation';
import { WorkspaceAccessSummary, WorkspacePermissionFields } from './WorkspacePermissions';
import styles from './styles';

const { Text } = Typography;

interface CreateWorkspaceFormValues extends Pick<CreateWorkspaceRequest, 'teamAccessPolicy' | 'companyAccessPolicy' | 'companySharingEnabled'> {
  name: string;
  description?: string;
  projectBasePath?: string;
  createDirectoryIfMissing?: boolean;
}

type ViewMode = 'table' | 'card';

interface WorkspaceStatus {
  tone: PuddingStatusTone;
  label: string;
}

/** 获取工作区状态映射 */
const getWorkspaceStatus = (workspace: WorkspaceWithPermDto): WorkspaceStatus => {
  if (workspace.isFrozen) return { tone: 'danger', label: '已冻结' };
  if (!workspace.isEnabled) return { tone: 'neutral', label: '已停用' };
  return { tone: 'success', label: '运行中' };
};

/** 工作区列表中的项目基路径：未配置显示「默认（系统目录）」 */
const renderProjectBasePath = (workspace: WorkspaceWithPermDto): React.ReactNode => {
  const path = workspace.projectBasePath?.trim();
  if (!path) {
    return (
      <Tooltip title={workspace.effectiveWorkspaceRoot || '使用系统默认工作区目录'}>
        <Text type="secondary">默认（系统目录）</Text>
      </Tooltip>
    );
  }
  return (
    <Tooltip title={path}>
      <Text code style={{ maxWidth: '100%' }} ellipsis>{path}</Text>
    </Tooltip>
  );
};

/** 桌面端默认表格，移动端默认卡片 */
const getInitialViewMode = (): ViewMode => {
  if (typeof window !== 'undefined' && window.matchMedia('(max-width: 767px)').matches) {
    return 'card';
  }
  return 'table';
};

const statusOptions = [
  { value: 'all', label: '全部状态' },
  { value: 'success', label: '运行中' },
  { value: 'danger', label: '已冻结' },
  { value: 'neutral', label: '已停用' },
];

function useSafeWorkspaceListUser(): {
  currentUser?: { name?: string; userid?: string; access?: string };
  setInitialState?: (updater: (prev: any) => any) => void;
} {
  try {
    if (typeof useModel === 'function') {
      const model = useModel('@@initialState') as
        | {
            initialState?: {
              currentUser?: { name?: string; userid?: string; access?: string };
            };
            setInitialState?: (updater: (prev: any) => any) => void;
          }
        | undefined;
      return {
        currentUser: model?.initialState?.currentUser,
        setInitialState: model?.setInitialState,
      };
    }
  } catch {
    // 兼容部分测试环境未挂载 @@initialState
  }
  return {};
}

const WorkspacePage: React.FC = () => {
  const { message } = App.useApp();
  const { currentUser, setInitialState } = useSafeWorkspaceListUser();
  const currentUserId = getCurrentUserCacheKey(currentUser);
  const isGlobalAdmin = currentUser?.access === 'admin';
  const [workspaces, setWorkspaces] = useState<WorkspaceWithPermDto[]>([]);
  const [agentCounts, setAgentCounts] = useState<Record<string, number | undefined>>({});
  const [loading, setLoading] = useState(false);
  const [viewMode, setViewMode] = useState<ViewMode>(getInitialViewMode);
  const [query, setQuery] = useState('');
  const [statusFilter, setStatusFilter] = useState('all');

  const [createOpen, setCreateOpen] = useState(false);
  const [createLoading, setCreateLoading] = useState(false);
  const [form] = Form.useForm<CreateWorkspaceFormValues>();

  const fetchData = useCallback(async () => {
    setLoading(true);
    try {
      const data = await listWorkspaces();
      setWorkspaces(data);
      const counts = await Promise.all(data.map(async (workspace) => {
        try {
          const agents = await listWorkspaceAgents(workspace.workspaceId);
          return [workspace.workspaceId, agents.length] as const;
        } catch {
          return [workspace.workspaceId, undefined] as const;
        }
      }));
      setAgentCounts(Object.fromEntries(counts));
    } catch {
      message.error('加载工作区列表失败');
    } finally {
      setLoading(false);
    }
  }, [message]);

  useEffect(() => { fetchData(); }, [fetchData]);

  /** 搜索与筛选 */
  const filteredWorkspaces = useMemo(() => {
    const normalizedQuery = query.trim().toLowerCase();
    return workspaces.filter((workspace) => {
      const matchesQuery =
        !normalizedQuery ||
        workspace.name?.toLowerCase().includes(normalizedQuery) ||
        workspace.workspaceId?.toLowerCase().includes(normalizedQuery);

      const status = getWorkspaceStatus(workspace).tone;
      const matchesStatus = statusFilter === 'all' || statusFilter === status;

      return matchesQuery && matchesStatus;
    });
  }, [query, statusFilter, workspaces]);

  const openCreateModal = useCallback(() => {
    form.resetFields();
    form.setFieldsValue({ teamAccessPolicy: 'Write', companyAccessPolicy: 'ReadOnly', companySharingEnabled: false });
    setCreateOpen(true);
  }, [form]);

  const handleCreate = async () => {
    try {
      const values = await form.validateFields();
      setCreateLoading(true);

      const teams = await listTeams();
      const defaultTeamId = teams[0]?.teamId;
      if (!defaultTeamId) {
        message.error('创建失败：系统尚未初始化可用分组');
        return;
      }

      const slugBase = values.name
        .trim()
        .toLowerCase()
        .replace(/[^a-z0-9]+/g, '-')
        .replace(/^-+|-+$/g, '')
        .slice(0, 48) || 'workspace';

      const request: CreateWorkspaceRequest = {
        workspaceId: `${slugBase}-${Date.now().toString().slice(-6)}`,
        teamId: defaultTeamId,
        name: values.name,
        description: values.description,
        teamAccessPolicy: values.teamAccessPolicy,
        companySharingEnabled: values.companySharingEnabled === true,
        companyAccessPolicy: values.companySharingEnabled ? values.companyAccessPolicy : 'None',
        ...buildCreateProjectBasePathPayload(values),
      };

      await createWorkspace(request);
      message.success(`工作区 "${values.name}" 创建成功`);
      setCreateOpen(false);
      history.push(buildWorkspaceSettingsPath(request.workspaceId));
    } catch (err: unknown) {
      if (err && typeof err === 'object' && 'errorFields' in err) return;
      message.error(errorContent(err, extractApiErrorMessage(err, '创建失败，请检查输入')));
    } finally {
      setCreateLoading(false);
    }
  };

  const handleDelete = async (ws: WorkspaceWithPermDto) => {
    try {
      await deleteWorkspace(ws.workspaceId);
      const recentVisit = readRecentWorkspaceVisit(currentUserId);
      if (recentVisit?.workspaceId === ws.workspaceId) clearRecentWorkspaceVisit();
      message.success(`工作区 "${ws.name}" 已删除`);
      fetchData();
    } catch {
      message.error('删除失败，请稍后重试');
    }
  };

  const handleSwitchAccount = useCallback(async () => {
    try {
      await outLogin();
    } catch {
      // 忽略登出异常
    }
    localStorage.removeItem('pudding_token');
    clearRecentWorkspaceVisit();
    setInitialState?.((prev: any) => ({ ...prev, currentUser: undefined }));
    history.push('/user/login');
  }, [setInitialState]);

  /** 表格列定义 */
  const columns: ColumnsType<WorkspaceWithPermDto> = useMemo(() => [
    {
      title: '工作区',
      dataIndex: 'name',
      render: (_, record) => (
        <div style={styles.nameCell}>
          <Space wrap>
            <span style={styles.name}>{record.name}</span>
            {record.workspaceId === 'default' && (
              <PuddingStatusBadge tone="accent">内置</PuddingStatusBadge>
            )}
            {record.currentUserAccessLevel && (
              <Tag color={getWorkspaceAccessLevelColor(record.currentUserAccessLevel)}>
                我的权限 · {getWorkspaceAccessLevelLabel(record.currentUserAccessLevel)}
              </Tag>
            )}
          </Space>
          {record.description && (
            <span style={styles.nameDescription}>{record.description}</span>
          )}
        </div>
      ),
    },
    {
      title: '访问权限',
      width: 205,
      render: (_, record) => <WorkspaceAccessSummary workspace={record} />,
    },
    {
      title: '项目基路径',
      dataIndex: 'projectBasePath',
      width: 260,
      ellipsis: { showTitle: false },
      render: (_, record) => renderProjectBasePath(record),
    },
    {
      title: '状态',
      width: 112,
      render: (_, record) => {
        const status = getWorkspaceStatus(record);
        return <PuddingStatusBadge tone={status.tone}>{status.label}</PuddingStatusBadge>;
      },
    },
    {
      title: '智能体',
      width: 88,
      align: 'right',
      render: (_, record) => agentCounts[record.workspaceId] ?? '—',
    },
    {
      title: '工作区 ID',
      dataIndex: 'workspaceId',
      width: 220,
      render: (value) => <Text code copyable={{ text: value }}>{value}</Text>,
    },
    {
      title: '创建时间',
      dataIndex: 'createdAt',
      width: 160,
      render: (value) => dayjs(value).format('YYYY-MM-DD'),
    },
    {
      title: '操作',
      key: 'actions',
      fixed: 'right',
      width: 144,
      render: (_, record) => (
        <Space size={4}>
          <Tooltip title={`进入 ${record.name} 对话`}>
            <Button
              aria-label={`进入 ${record.name} 对话`}
              icon={<EnterOutlined />}
              onClick={() => history.push(buildChatPath({ workspaceId: record.workspaceId }))}
            />
          </Tooltip>
          <Tooltip title={`设置 ${record.name}`}>
            <Button
              aria-label={`设置 ${record.name}`}
              icon={<SettingOutlined />}
              onClick={() => history.push(buildWorkspaceSettingsPath(record.workspaceId))}
            />
          </Tooltip>
          <Popconfirm
            title="确认删除此工作区？"
            description="此操作不可恢复，内置工作区无法删除。"
            onConfirm={() => handleDelete(record)}
            okText="删除"
            cancelText="取消"
            okButtonProps={{ danger: true }}
            disabled={
              record.workspaceId === 'default' ||
              !canManageWorkspaceAccess(record.currentUserAccessLevel, isGlobalAdmin)
            }
          >
            <Tooltip
              title={
                record.workspaceId === 'default'
                  ? '内置工作区不可删除'
                  : !canManageWorkspaceAccess(record.currentUserAccessLevel, isGlobalAdmin)
                    ? '需要工作空间管理权限'
                    : '删除'
              }
            >
              <Button
                aria-label={`删除 ${record.name}`}
                danger
                icon={<DeleteOutlined />}
                disabled={
                  record.workspaceId === 'default' ||
                  !canManageWorkspaceAccess(record.currentUserAccessLevel, isGlobalAdmin)
                }
              />
            </Tooltip>
          </Popconfirm>
        </Space>
      ),
    },
  ], [agentCounts, isGlobalAdmin]);

  const emptyText = useMemo(() => {
    if (workspaces.length === 0 && currentUser && !isGlobalAdmin) {
      return (
        <div style={styles.emptyState} data-testid="workspace-list-zero-empty">
          <div style={styles.emptyTitle}>当前账号暂无可用的工作空间</div>
          <div style={styles.emptyDescription}>
            当前账号：{currentUser.name || currentUser.userid}。请联系管理员将您加入对应团队，或授予工作空间成员访问权限。
          </div>
          <Space wrap>
            <Button type="primary" icon={<ReloadOutlined />} onClick={() => void fetchData()}>
              刷新权限
            </Button>
            <Button icon={<LogoutOutlined />} onClick={() => void handleSwitchAccount()}>
              切换账号 / 退出登录
            </Button>
          </Space>
        </div>
      );
    }
    return (
      <div style={styles.emptyState}>
        <div style={styles.emptyTitle}>暂无工作区</div>
        <div style={styles.emptyDescription}>
          创建一个工作区后，就可以组织多个智能体一起处理任务。
        </div>
        <Button type="primary" icon={<PlusOutlined />} onClick={openCreateModal}>
          新建工作区
        </Button>
      </div>
    );
  }, [currentUser, fetchData, handleSwitchAccount, isGlobalAdmin, openCreateModal, workspaces.length]);

  const renderTable = () => (
    <PuddingDataTable<WorkspaceWithPermDto>
      rowKey="workspaceId"
      columns={columns}
      dataSource={filteredWorkspaces}
      loading={loading}
      emptyText={emptyText}
      pagination={{ pageSize: 20, showSizeChanger: false }}
      scroll={{ x: 1360 }}
      style={styles.table}
    />
  );

  const renderCards = () => {
    if (filteredWorkspaces.length === 0 && !loading) {
      return (
        <div style={styles.emptyState}>
          <div style={styles.emptyTitle}>暂无工作区</div>
          <div style={styles.emptyDescription}>
            创建一个工作区后，就可以组织多个智能体一起处理任务。
          </div>
          <Button type="primary" icon={<PlusOutlined />} onClick={openCreateModal}>
            新建工作区
          </Button>
        </div>
      );
    }

    return (
      <div style={styles.cardGrid}>
        <Row gutter={[16, 16]}>
          {filteredWorkspaces.map((ws) => {
            const status = getWorkspaceStatus(ws);
            return (
              <Col xs={24} sm={12} lg={8} xl={6} key={ws.workspaceId}>
                <PuddingEntityCard
                  title={ws.name}
                  status={<PuddingStatusBadge tone={status.tone}>{status.label}</PuddingStatusBadge>}
                  description={ws.description}
                  meta={[
                    { label: '访问权限', value: <WorkspaceAccessSummary workspace={ws} /> },
                    { label: '我的权限', value: getWorkspaceAccessLevelLabel(ws.currentUserAccessLevel) },
                    { label: '智能体', value: agentCounts[ws.workspaceId] ?? '—' },
                    { label: '基路径', value: renderProjectBasePath(ws) },
                    { label: '成员', value: ws.memberCount ?? 0 },
                    { label: '创建', value: dayjs(ws.createdAt).format('YYYY-MM-DD') },
                  ]}
                  actions={
                    <>
                      <Button
                        type="primary"
                        icon={<EnterOutlined />}
                        block
                        onClick={() => history.push(buildChatPath({ workspaceId: ws.workspaceId }))}
                      >
                        进入对话
                      </Button>
                      <Button
                        icon={<SettingOutlined />}
                        block
                        onClick={() => history.push(buildWorkspaceSettingsPath(ws.workspaceId))}
                      >
                        设置
                      </Button>
                      <Popconfirm
                        title="确认删除此工作区？"
                        description="此操作不可恢复，内置工作区无法删除。"
                        onConfirm={() => handleDelete(ws)}
                        okText="删除"
                        cancelText="取消"
                        okButtonProps={{ danger: true }}
                      >
                        <Button
                          danger
                          icon={<DeleteOutlined />}
                          disabled={ws.workspaceId === 'default'}
                          aria-label={`删除 ${ws.name}`}
                        />
                      </Popconfirm>
                    </>
                  }
                />
              </Col>
            );
          })}
        </Row>
      </div>
    );
  };

  return (
    <section className="pa-workspaces" style={styles.page}>
      <PuddingPageHeader
        className="pa-workspaces-header"
        title="工作区"
        description="选择一个工作区，查看其中的智能体状态、开始对话或管理配置。"
        actions={
          (!currentUser || isGlobalAdmin) && (
            <Button type="primary" icon={<PlusOutlined />} onClick={openCreateModal}>
              新建工作区
            </Button>
          )
        }
      />

      <PuddingToolbar
        className="pa-workspaces-toolbar"
        leading={
          <Input.Search
            allowClear
            placeholder="搜索名称或工作区 ID"
            value={query}
            onChange={(event) => setQuery(event.target.value)}
          />
        }
        filters={
          <Select
            value={statusFilter}
            onChange={setStatusFilter}
            options={statusOptions}
            aria-label="按状态筛选工作区"
            style={{ minWidth: 120 }}
          />
        }
        actions={
          <Segmented
            value={viewMode}
            onChange={(value) => setViewMode(value as ViewMode)}
            options={[
              { label: '表格', value: 'table', icon: <TableOutlined /> },
              { label: '卡片', value: 'card', icon: <AppstoreOutlined /> },
            ]}
          />
        }
      />

      {viewMode === 'table' ? renderTable() : renderCards()}

      <Modal
        title="新建工作区"
        open={createOpen}
        onOk={handleCreate}
        onCancel={() => setCreateOpen(false)}
        confirmLoading={createLoading}
        okText="创建"
        cancelText="取消"
        width={520}
        destroyOnHidden
      >
        <Form form={form} layout="vertical" style={styles.createForm}>
          <Form.Item
            name="name"
            label="名称"
            rules={[
              { required: true, message: '请输入工作区名称' },
              { max: 128, message: '最多 128 个字符' },
            ]}
          >
            <Input autoFocus placeholder="例如：默认工作区" />
          </Form.Item>

          <Form.Item
            name="description"
            label="描述"
            extra="用于帮助成员理解这个工作区的用途。"
          >
            <Input.TextArea placeholder="可选" rows={3} maxLength={512} showCount />
          </Form.Item>

          <WorkspacePermissionFields canShare={isGlobalAdmin} />
          <WorkspacePathFormItems />
        </Form>
      </Modal>
    </section>
  );
};

const WorkspacePageWrapper: React.FC = () => (
  <App>
    <WorkspacePage />
  </App>
);

export default WorkspacePageWrapper;

