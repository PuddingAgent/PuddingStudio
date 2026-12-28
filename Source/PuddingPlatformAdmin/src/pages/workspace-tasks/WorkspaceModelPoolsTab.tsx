import { ResponsiveModal as Modal } from '@/components/ResponsiveOverlay';
import React, { useCallback, useEffect, useMemo, useState } from 'react';
import {
  Alert,
  App,
  Button,
  Card,
  Empty,
  Popconfirm,
  Space,
  Spin,
  Table,
  Tag,
  Tooltip,
  Typography,
} from 'antd';
import type { ColumnsType } from 'antd/es/table';
import {
  DeleteOutlined,
  EditOutlined,
  EyeOutlined,
  PlusOutlined,
  ReloadOutlined,
  RollbackOutlined,
} from '@ant-design/icons';
import {
  createWorkspaceModelPool,
  deleteWorkspaceModelPool,
  listGlobalModelPools,
  listUnifiedModelCatalog,
  listWorkspaceModelPools,
  modelPoolError,
  previewWorkspaceModelPoolCandidates,
  updateWorkspaceModelPool,
  type ModelPool,
  type ModelPoolCandidatePreview,
  type UnifiedModel,
} from '@/services/modelPoolApi';
import {
  ModelPoolEditorDrawer,
  type PoolEditorMode,
} from '@/components/model-pools/ModelPoolEditorDrawer';
import {
  formatAcquisitionMode,
  formatModelParametersSummary,
  formatModelRef,
  formatRoutingStrategy,
  formatSourceKind,
} from '@/components/model-pools/modelPoolMeta';

interface Props {
  workspace: string;
  readOnly: boolean;
  onChanged?: () => void;
}

export const WorkspaceModelPoolsTab: React.FC<Props> = ({
  workspace,
  readOnly,
  onChanged,
}) => {
  const { message } = App.useApp();
  const [effectivePools, setEffectivePools] = useState<ModelPool[]>([]);
  const [globalPools, setGlobalPools] = useState<ModelPool[]>([]);
  const [catalog, setCatalog] = useState<UnifiedModel[]>([]);
  const [loading, setLoading] = useState(false);
  const [saving, setSaving] = useState(false);
  const [notice, setNotice] = useState('');
  const [drawerNotice, setDrawerNotice] = useState('');
  const [drawerOpen, setDrawerOpen] = useState(false);
  const [editorMode, setEditorMode] =
    useState<PoolEditorMode>('create-workspace');
  const [editingPool, setEditingPool] = useState<ModelPool | null>(null);

  const [previewPool, setPreviewPool] = useState<ModelPool | null>(null);
  const [previewLoading, setPreviewLoading] = useState(false);
  const [previewNotice, setPreviewNotice] = useState('');
  const [candidates, setCandidates] = useState<ModelPoolCandidatePreview[]>([]);

  const globalPoolIds = useMemo(
    () => new Set(globalPools.map((p) => p.poolId)),
    [globalPools],
  );

  const loadData = useCallback(async () => {
    setLoading(true);
    setNotice('');
    try {
      const [wsPools, gPools, modelCatalog] = await Promise.all([
        listWorkspaceModelPools(workspace),
        listGlobalModelPools(),
        listUnifiedModelCatalog(),
      ]);
      setEffectivePools(Array.isArray(wsPools) ? wsPools : []);
      setGlobalPools(Array.isArray(gPools) ? gPools : []);
      setCatalog(Array.isArray(modelCatalog) ? modelCatalog : []);
    } catch (cause) {
      setNotice(modelPoolError(cause));
    } finally {
      setLoading(false);
    }
  }, [workspace]);

  useEffect(() => {
    void loadData();
  }, [loadData]);

  const openCreate = () => {
    setEditorMode('create-workspace');
    setEditingPool(null);
    setDrawerNotice('');
    setDrawerOpen(true);
  };

  const openOverride = (pool: ModelPool) => {
    setEditorMode('override-global');
    setEditingPool({ ...pool, scope: 'workspace', version: 0 });
    setDrawerNotice('');
    setDrawerOpen(true);
  };

  const openEdit = (pool: ModelPool) => {
    setEditorMode('edit-workspace');
    setEditingPool(pool);
    setDrawerNotice('');
    setDrawerOpen(true);
  };

  const handleSave = async (pool: ModelPool) => {
    if (readOnly || saving) return;
    setSaving(true);
    setDrawerNotice('');
    try {
      if (editorMode === 'edit-workspace') {
        await updateWorkspaceModelPool(workspace, pool.poolId, pool);
        message.success(`已更新工作区模型池「${pool.name}」`);
      } else {
        await createWorkspaceModelPool(workspace, { ...pool, version: 0 });
        message.success(
          editorMode === 'override-global'
            ? `已为当前工作区覆盖全局池「${pool.name}」`
            : `已新建工作区专属池「${pool.name}」`,
        );
      }
      setDrawerOpen(false);
      await loadData();
      onChanged?.();
    } catch (cause) {
      const text = modelPoolError(cause);
      setDrawerNotice(text);
      message.error(text);
    } finally {
      setSaving(false);
    }
  };

  const handleDeleteOrRestore = async (pool: ModelPool, isOverride: boolean) => {
    if (readOnly || saving) return;
    setSaving(true);
    setNotice('');
    try {
      await deleteWorkspaceModelPool(workspace, pool.poolId, pool.version);
      message.success(
        isOverride
          ? `已恢复「${pool.name}」继承全局默认配置`
          : `已删除工作区专属池「${pool.name}」`,
      );
      await loadData();
      onChanged?.();
    } catch (cause) {
      const text = modelPoolError(cause);
      setNotice(text);
      message.error(text);
    } finally {
      setSaving(false);
    }
  };

  const openCandidatePreview = async (pool: ModelPool) => {
    setPreviewPool(pool);
    setCandidates([]);
    setPreviewNotice('');
    setPreviewLoading(true);
    try {
      const result = await previewWorkspaceModelPoolCandidates(
        workspace,
        pool.poolId,
      );
      setCandidates(Array.isArray(result) ? result : []);
    } catch (cause) {
      setPreviewNotice(modelPoolError(cause));
    } finally {
      setPreviewLoading(false);
    }
  };

  const candidateColumns: ColumnsType<ModelPoolCandidatePreview> = [
    {
      title: '顺位',
      width: 64,
      render: (_, __, index) => index + 1,
    },
    {
      title: '成员标识',
      dataIndex: 'memberId',
      render: (value: string) => <Typography.Text code>{value}</Typography.Text>,
    },
    {
      title: '通道来源',
      dataIndex: 'sourceKind',
      width: 110,
      render: (_, record) => (
        <Tag color={record.sourceKind === 'cli' ? 'geekblue' : 'green'}>
          {formatSourceKind(record.sourceKind)}
        </Tag>
      ),
    },
    {
      title: '提供方 / 模型',
      render: (_, record) => `${record.providerId} / ${record.modelId}`,
    },
    {
      title: '有效并发上限',
      dataIndex: 'maxConcurrent',
      width: 120,
      render: (value: number) => `${value}`,
    },
  ];

  return (
    <Space direction="vertical" style={{ width: '100%' }} size="middle">
      <Space wrap>
        <Button
          type="primary"
          icon={<PlusOutlined />}
          disabled={readOnly || saving}
          onClick={openCreate}
        >
          新建工作区专属池
        </Button>
        <Button
          icon={<ReloadOutlined />}
          loading={loading}
          onClick={() => void loadData()}
        >
          刷新
        </Button>
      </Space>

      {notice && (
        <Alert
          showIcon
          type="warning"
          message={notice}
          action={
            <Button size="small" onClick={() => void loadData()}>
              重新加载
            </Button>
          }
        />
      )}

      {loading && effectivePools.length === 0 ? (
        <Spin />
      ) : effectivePools.length === 0 ? (
        <Empty description="当前工作区暂无可用模型池" />
      ) : (
        <Space direction="vertical" style={{ width: '100%' }} size="middle">
          {effectivePools.map((pool) => {
            const isWorkspaceRow = pool.scope === 'workspace';
            const isOverride = isWorkspaceRow && globalPoolIds.has(pool.poolId);
            const isExclusive = isWorkspaceRow && !isOverride;
            return (
              <Card key={pool.poolId} size="small">
                <Space wrap style={{ marginBottom: 6 }}>
                  <strong>{pool.name}</strong>
                  <Typography.Text code>{pool.poolId}</Typography.Text>
                  {!isWorkspaceRow && <Tag color="blue">继承全局</Tag>}
                  {isOverride && <Tag color="gold">已覆盖全局</Tag>}
                  {isExclusive && <Tag color="purple">工作区专属</Tag>}
                  {pool.isSystem && <Tag>系统默认</Tag>}
                  <Tag color={pool.isEnabled ? 'green' : 'default'}>
                    {pool.isEnabled ? '已启用' : '已停用'}
                  </Tag>
                  <Tag color={pool.allowCodeWrite ? 'volcano' : 'default'}>
                    {pool.allowCodeWrite ? '允许代码写入' : '仅只读阶段'}
                  </Tag>
                </Space>

                {pool.description && (
                  <Typography.Paragraph style={{ marginBottom: 6 }}>
                    {pool.description}
                  </Typography.Paragraph>
                )}

                <Space wrap style={{ marginBottom: 8 }}>
                  <Tag>路由：{formatRoutingStrategy(pool.routingStrategy)}</Tag>
                  <Tag>
                    获取：{formatAcquisitionMode(pool.agentAcquisitionMode)}
                  </Tag>
                  <Tag>最大并发：{pool.maxConcurrent}</Tag>
                  {pool.excludedModelPatterns?.length > 0 && (
                    <Tag color="orange">
                      排除：{pool.excludedModelPatterns.join('、')}
                    </Tag>
                  )}
                </Space>

                <div style={{ marginBottom: 10 }}>
                  {pool.members?.length > 0 ? (
                    <Space direction="vertical" size={4}>
                      {pool.members.map((member) => {
                        const paramsText = formatModelParametersSummary(
                          member.parameters,
                        );
                        return (
                          <Space key={member.memberId} wrap size={6}>
                            <Tag color={member.enabled ? 'blue' : 'default'}>
                              P{member.priority}
                            </Tag>
                            <span>
                              {formatModelRef(
                                member.sourceKind,
                                member.providerId,
                                member.modelId,
                              )}
                            </span>
                            <Typography.Text type="secondary">
                              并发 {member.maxConcurrent} · 权重 {member.weight}
                              {!member.enabled ? ' · 已停用' : ''}
                            </Typography.Text>
                            {paramsText && (
                              <Tag color="purple">{paramsText}</Tag>
                            )}
                          </Space>
                        );
                      })}
                    </Space>
                  ) : (
                    <Typography.Text type="secondary">
                      尚未配置模型成员
                    </Typography.Text>
                  )}
                </div>

                <Space wrap>
                  {!isWorkspaceRow ? (
                    <Tooltip title="全局默认池由所有工作区共享；在此编辑会为当前工作区保存一份同标识覆盖副本，不影响其他工作区。">
                      <Button
                        size="small"
                        icon={<EditOutlined />}
                        disabled={readOnly || saving}
                        onClick={() => openOverride(pool)}
                      >
                        编辑（复制并覆盖全局池）
                      </Button>
                    </Tooltip>
                  ) : (
                    <>
                      <Button
                        size="small"
                        icon={<EditOutlined />}
                        disabled={readOnly || saving}
                        onClick={() => openEdit(pool)}
                      >
                        编辑工作区池
                      </Button>
                      <Popconfirm
                        title={
                          isOverride
                            ? `恢复「${pool.name}」继承全局默认？`
                            : `删除工作区专属池「${pool.name}」？`
                        }
                        okText={isOverride ? '恢复默认' : '删除'}
                        cancelText="取消"
                        onConfirm={() =>
                          handleDeleteOrRestore(pool, isOverride)
                        }
                      >
                        <Button
                          size="small"
                          danger={!isOverride}
                          icon={
                            isOverride ? (
                              <RollbackOutlined />
                            ) : (
                              <DeleteOutlined />
                            )
                          }
                          disabled={readOnly || saving}
                        >
                          {isOverride ? '恢复继承全局默认' : '删除工作区池'}
                        </Button>
                      </Popconfirm>
                    </>
                  )}
                  <Button
                    size="small"
                    icon={<EyeOutlined />}
                    onClick={() => void openCandidatePreview(pool)}
                  >
                    预览静态候选
                  </Button>
                </Space>
              </Card>
            );
          })}
        </Space>
      )}

      <ModelPoolEditorDrawer
        open={drawerOpen}
        mode={editorMode}
        initialPool={editingPool}
        catalog={catalog}
        saving={saving}
        notice={drawerNotice}
        onCancel={() => setDrawerOpen(false)}
        onSave={handleSave}
      />

      <Modal
        open={!!previewPool}
        width={680}
        title={
          previewPool
            ? `静态候选预览 — ${previewPool.name}`
            : '静态候选预览'
        }
        footer={
          <Button onClick={() => setPreviewPool(null)}>关闭</Button>
        }
        onCancel={() => setPreviewPool(null)}
      >
        <Typography.Paragraph type="secondary" style={{ marginBottom: 12 }}>
          仅展示排除停用、缺失、不可用及通配符命中后的静态候选顺位与并发上限，不含实时占用与配额状态。
        </Typography.Paragraph>
        {previewNotice && (
          <Alert
            showIcon
            type="warning"
            message={previewNotice}
            style={{ marginBottom: 12 }}
          />
        )}
        <Table<ModelPoolCandidatePreview>
          rowKey="memberId"
          size="small"
          loading={previewLoading}
          columns={candidateColumns}
          dataSource={candidates}
          pagination={false}
          locale={{ emptyText: '当前没有可用静态候选模型' }}
        />
      </Modal>
    </Space>
  );
};
