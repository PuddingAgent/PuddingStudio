import { Alert, App, Button, Select, Space, Typography } from 'antd';
import React, { useState } from 'react';
import { ResponsiveModal } from '@/components/ResponsiveOverlay';
import { NodeCliWarning } from '@/components/WorkNodeSelect/NodeCliWarning';
import { RemoteNodeSelect } from '@/components/WorkNodeSelect/RemoteNodeSelect';
import type { WorkspaceAgentDto } from '@/services/platform/api';
import {
  agentNodeDriver,
  type DistributedNodeDto,
  extractNodeApiError,
  isRemoteNodeSelectable,
  listDistributedNodes,
  LOCAL_NODE_VALUE,
  missingNodeCli,
  rebindAgentNode,
} from '@/services/platform/distributedNodesApi';

export interface BindingAction {
  mode: '绑定' | '改绑' | '解绑';
  node: DistributedNodeDto;
}

export function NodeBindingModal({
  workspaceId, action: { mode, node }, agents, nodes, onClose, onRefresh,
}: {
  workspaceId: string;
  action: BindingAction;
  agents: WorkspaceAgentDto[] | null;
  nodes: DistributedNodeDto[];
  onClose: () => void;
  onRefresh: () => void;
}) {
  const { message } = App.useApp();
  const [agentId, setAgentId] = useState(node.agentId || undefined);
  const [targetId, setTargetId] = useState(mode === '绑定' ? node.nodeId : undefined);
  const [saving, setSaving] = useState(false);
  const [failure, setFailure] = useState<{ text: string; canForce: boolean }>();
  const [confirmForce, setConfirmForce] = useState(false);
  const agent = agents?.find((item) => item.agentId === agentId);
  const name = agent?.displayName || agent?.name || agentId;
  const sources = new Map(nodes.filter((item) => item.agentId).map((item) => [item.agentId, item]));
  const source = agentId ? sources.get(agentId) : undefined;
  const candidates = agents?.filter((item) => !item.isFrozen) ?? [];
  const targets = nodes.filter((item) => item.nodeId !== node.nodeId);
  const available = targets.some((item) => isRemoteNodeSelectable(item, { canAdmin: true }));
  const empty = (mode === '绑定' && !candidates.length) || (mode === '改绑' && !available);
  const binding = mode === '解绑' || confirmForce ? LOCAL_NODE_VALUE : targetId;

  async function save() {
    if (saving || !agentId || !binding || (confirmForce && !failure?.canForce)) return;
    setSaving(true);
    try {
      if (confirmForce) await rebindAgentNode(workspaceId, agentId, LOCAL_NODE_VALUE, true);
      else await rebindAgentNode(workspaceId, agentId, binding);
      message.success(binding === LOCAL_NODE_VALUE ? `「${name}」已切回本机` : `已更新「${name}」的工作节点`);
      onRefresh();
    } catch (err) {
      const status = (err as { response?: { status?: number } })?.response?.status;
      // 绑定列表可能已经过期。仅对仍绑定此智能体且已失联的原节点开放强制解绑。
      const latest = status === 409 && source && !confirmForce
        ? await listDistributedNodes(workspaceId).catch(() => undefined)
        : undefined;
      const original = latest?.nodes.find((item) => item.nodeId === source?.nodeId && item.agentId === agentId);
      setFailure({
        text: confirmForce
          ? '强制解绑未完成。服务可能尚未支持此操作，或节点状态已变化。请刷新后重试，或恢复原节点连接后正常解绑。'
          : extractNodeApiError(err, '无法更新绑定，请刷新节点后重试。'),
        canForce: !!original && ['Offline', 'Revoked', 'Fenced'].includes(original.state),
      });
      setConfirmForce(false);
    } finally {
      setSaving(false);
    }
  }

  return (
    <ResponsiveModal
      open
      title={confirmForce ? '确认强制解绑？' : `${mode}智能体 · ${node.name}`}
      okText={confirmForce ? '确认强制解绑' : `确认${mode}`}
      cancelText={confirmForce ? '返回' : '取消'}
      okButtonProps={{
        disabled: !agentId || !binding || empty,
        danger: confirmForce || mode === '解绑',
      }}
      confirmLoading={saving}
      onCancel={() => {
        if (saving) return;
        if (confirmForce) setConfirmForce(false);
        else onClose();
      }}
      onOk={() => void save()}
    >
      {confirmForce ? (
        <Alert
          type="warning"
          showIcon
          message={`将「${name}」从「${source?.name}」强制切回本机`}
          description="此操作会跳过原节点的 Git 检查，未提交的改动不会带回本机，可能丢失。请确认已备份或愿意放弃这些改动。"
        />
      ) : (
        <Space direction="vertical" size={12} style={{ width: '100%' }}>
          {mode === '绑定' && !empty && (
            <div>
              <Select
                aria-label="选择智能体"
                placeholder="选择智能体"
                style={{ width: '100%' }}
                disabled={saving}
                showSearch
                optionFilterProp="label"
                value={agentId}
                onChange={(id) => { setAgentId(id); setFailure(undefined); }}
                options={candidates.map((item) => {
                  const current = sources.get(item.agentId);
                  const missing = missingNodeCli(node, agentNodeDriver(item));
                  return {
                    value: item.agentId,
                    label: [item.displayName || item.name || item.agentId, current?.name || '本机',
                      missing && `缺少 ${missing}`].filter(Boolean).join(' · '),
                  };
                })}
              />
              <NodeCliWarning missing={missingNodeCli(node, agentNodeDriver(agent))} />
              {source && <Alert type="info" showIcon message={`确认后将从「${source.name}」改绑到「${node.name}」。`} />}
            </div>
          )}
          {mode === '改绑' && !empty && (
            <>
              <span>为「{name}」选择新的工作节点</span>
              <RemoteNodeSelect
                nodes={targets}
                disabled={saving}
                value={targetId}
                cliDriver={agentNodeDriver(agent)}
                onChange={(id) => { setTargetId(id); setFailure(undefined); }}
              />
            </>
          )}
          {mode === '解绑' && <span>解绑后，「{name}」将回到本机运行。</span>}
          {empty ? (
            <Alert
              type="info" showIcon
              message={mode === '改绑' ? '暂无其他在线空闲节点，请接入或释放节点后刷新。'
                : agents ? '暂无可绑定的智能体，请先创建或解冻智能体。' : '未能读取智能体列表，请重新加载。'}
              action={<Button size="small" onClick={onRefresh}>刷新列表</Button>}
            />
          ) : (
            <Typography.Text type="secondary">
              请先等当前操作结束，并提交或暂存原工作区的 Git 改动。
            </Typography.Text>
          )}
          {failure && (
            <Alert
              type="error" showIcon message={failure.text}
              action={
                <Space wrap>
                  <Button size="small" disabled={saving} onClick={onRefresh}>刷新列表</Button>
                  {failure.canForce && (
                    <Button danger size="small" disabled={saving} onClick={() => setConfirmForce(true)}>
                      强制解绑
                    </Button>
                  )}
                </Space>
              }
            />
          )}
        </Space>
      )}
    </ResponsiveModal>
  );
}
