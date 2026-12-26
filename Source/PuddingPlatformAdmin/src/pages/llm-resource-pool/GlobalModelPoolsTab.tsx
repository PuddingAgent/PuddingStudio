import React, { useCallback, useEffect, useState } from 'react';
import {
  Alert,
  App,
  Button,
  Card,
  Empty,
  Popconfirm,
  Space,
  Switch,
  Tag,
  Tooltip,
  Typography,
} from 'antd';
import {
  DeleteOutlined,
  EditOutlined,
  PlusOutlined,
  ReloadOutlined,
} from '@ant-design/icons';
import {
  createGlobalModelPool,
  deleteGlobalModelPool,
  listGlobalModelPools,
  listUnifiedModelCatalog,
  modelPoolError,
  updateGlobalModelPool,
  type ModelPool,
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
} from '@/components/model-pools/modelPoolMeta';

export const GlobalModelPoolsTab: React.FC = () => {
  const { message } = App.useApp();
  const [pools, setPools] = useState<ModelPool[]>([]);
  const [catalog, setCatalog] = useState<UnifiedModel[]>([]);
  const [loading, setLoading] = useState(false);
  const [saving, setSaving] = useState(false);
  const [notice, setNotice] = useState('');
  const [drawerNotice, setDrawerNotice] = useState('');
  const [drawerOpen, setDrawerOpen] = useState(false);
  const [editorMode, setEditorMode] = useState<PoolEditorMode>('create-global');
  const [editingPool, setEditingPool] = useState<ModelPool | null>(null);

  const loadData = useCallback(async () => {
    setLoading(true);
    setNotice('');
    try {
      const [poolData, catalogData] = await Promise.all([
        listGlobalModelPools(),
        listUnifiedModelCatalog(),
      ]);
      setPools(poolData);
      setCatalog(catalogData);
    } catch (cause) {
      setNotice(modelPoolError(cause));
    } finally {
      setLoading(false);
    }
  }, []);

  useEffect(() => {
    void loadData();
  }, [loadData]);

  const openCreate = () => {
    setEditorMode('create-global');
    setEditingPool(null);
    setDrawerNotice('');
    setDrawerOpen(true);
  };

  const openEdit = (pool: ModelPool) => {
    setEditorMode('edit-global');
    setEditingPool(pool);
    setDrawerNotice('');
    setDrawerOpen(true);
  };

  const handleSave = async (pool: ModelPool) => {
    setSaving(true);
    setDrawerNotice('');
    try {
      if (editorMode === 'edit-global') {
        await updateGlobalModelPool(pool.poolId, pool);
        message.success(`已更新全局模型池「${pool.name}」`);
      } else {
        await createGlobalModelPool(pool);
        message.success(`已创建全局模型池「${pool.name}」`);
      }
      setDrawerOpen(false);
      await loadData();
    } catch (cause) {
      const text = modelPoolError(cause);
      setDrawerNotice(text);
      message.error(text);
    } finally {
      setSaving(false);
    }
  };

  const handleToggleEnabled = async (pool: ModelPool, isEnabled: boolean) => {
    setSaving(true);
    setNotice('');
    try {
      await updateGlobalModelPool(pool.poolId, { ...pool, isEnabled });
      message.success(isEnabled ? '已启用模型池' : '已停用模型池');
      await loadData();
    } catch (cause) {
      const text = modelPoolError(cause);
      setNotice(text);
      message.error(text);
    } finally {
      setSaving(false);
    }
  };

  const handleDelete = async (pool: ModelPool) => {
    setSaving(true);
    setNotice('');
    try {
      await deleteGlobalModelPool(pool.poolId);
      message.success(`已删除全局模型池「${pool.name}」`);
      await loadData();
    } catch (cause) {
      const text = modelPoolError(cause);
      setNotice(text);
      message.error(text);
    } finally {
      setSaving(false);
    }
  };

  return (
    <Space direction="vertical" style={{ width: '100%' }} size="middle">
      <Space wrap>
        <Button type="primary" icon={<PlusOutlined />} onClick={openCreate}>
          新建全局模型池
        </Button>
        <Button
          icon={<ReloadOutlined />}
          loading={loading}
          onClick={() => void loadData()}
        >
          刷新列表
        </Button>
        <Typography.Text type="secondary">
          统一目录当前共收录 {catalog.length} 个模型（API + CLI），系统默认池可编辑或停用但不可删除
        </Typography.Text>
      </Space>

      {notice && (
        <Alert
          showIcon
          type="warning"
          message={notice}
          closable
          onClose={() => setNotice('')}
        />
      )}

      {!loading && pools.length === 0 ? (
        <Empty description="暂无全局模型池" />
      ) : (
        <Space direction="vertical" style={{ width: '100%' }} size="middle">
          {pools.map((pool) => (
            <Card
              key={pool.poolId}
              size="small"
              title={
                <Space wrap>
                  <strong>{pool.name}</strong>
                  <Typography.Text code>{pool.poolId}</Typography.Text>
                  {pool.isSystem && <Tag color="blue">系统默认池</Tag>}
                  <Tag color={pool.isEnabled ? 'green' : 'default'}>
                    {pool.isEnabled ? '已启用' : '已停用'}
                  </Tag>
                  <Tag color={pool.allowCodeWrite ? 'volcano' : 'default'}>
                    {pool.allowCodeWrite ? '允许代码写入' : '仅只读阶段'}
                  </Tag>
                </Space>
              }
              extra={
                <Space wrap>
                  <Switch
                    size="small"
                    checked={pool.isEnabled}
                    disabled={saving}
                    aria-label={`启停模型池 ${pool.name}`}
                    onChange={(checked) => handleToggleEnabled(pool, checked)}
                  />
                  <Button
                    size="small"
                    icon={<EditOutlined />}
                    onClick={() => openEdit(pool)}
                  >
                    编辑
                  </Button>
                  {pool.isSystem ? (
                    <Tooltip title="系统默认池不可删除，可通过开关停用或编辑成员">
                      <Button
                        size="small"
                        danger
                        disabled
                        icon={<DeleteOutlined />}
                      >
                        删除
                      </Button>
                    </Tooltip>
                  ) : (
                    <Popconfirm
                      title={`确认删除全局模型池「${pool.name}」？`}
                      okText="删除"
                      cancelText="取消"
                      onConfirm={() => handleDelete(pool)}
                    >
                      <Button
                        size="small"
                        danger
                        disabled={saving}
                        icon={<DeleteOutlined />}
                      >
                        删除
                      </Button>
                    </Popconfirm>
                  )}
                </Space>
              }
            >
              {pool.description && (
                <Typography.Paragraph style={{ marginBottom: 8 }}>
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

              {pool.members?.length > 0 ? (
                <Space
                  direction="vertical"
                  size={4}
                  style={{ width: '100%', marginTop: 4 }}
                >
                  {pool.members.map((member) => {
                    const paramSummary = formatModelParametersSummary(
                      member.parameters,
                    );
                    return (
                      <Space key={member.memberId} wrap size={6}>
                        <Tag color={member.enabled ? 'blue' : 'default'}>
                          P{member.priority}
                        </Tag>
                        <Typography.Text code>{member.memberId}</Typography.Text>
                        <span>
                          {formatModelRef(
                            member.sourceKind,
                            member.providerId,
                            member.modelId,
                          )}
                        </span>
                        <Typography.Text type="secondary">
                          权重 {member.weight} · 并发 {member.maxConcurrent}
                          {!member.enabled ? ' · 已停用' : ''}
                        </Typography.Text>
                        {paramSummary && (
                          <Tag color="purple">{paramSummary}</Tag>
                        )}
                      </Space>
                    );
                  })}
                </Space>
              ) : (
                <Typography.Text type="secondary">
                  尚未配置成员模型，点击“编辑”可跨 API 与 CLI 添加成员。
                </Typography.Text>
              )}
            </Card>
          ))}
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
    </Space>
  );
};
