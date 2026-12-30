import { Alert, App, Button, Input, Space, Typography } from 'antd';
import React, { useState } from 'react';
import { ResponsiveModal } from '@/components/ResponsiveOverlay';
import {
  type DistributedNodeDto,
  listDistributedNodes,
  revokeDistributedNode,
} from '@/services/platform/distributedNodesApi';

function runningCount(node: DistributedNodeDto) {
  const count = node.activeRuns;
  if (typeof count === 'number' && Number.isSafeInteger(count) && count >= 0) return count;
  // NodeControl.List 只有在节点在线、未绑定且没有操作或编辑时才会标为可选。
  return node.state === 'Online' && !node.draining && !node.agentId && node.selectable ? 0 : null;
}

export function RevokeNodeModal({ workspaceId, node, agentName, onClose, onRefresh }: {
  workspaceId: string;
  node: DistributedNodeDto;
  agentName?: string;
  onClose: () => void;
  onRefresh: () => void;
}) {
  const { message } = App.useApp();
  const [input, setInput] = useState('');
  const [saving, setSaving] = useState(false);
  const [failure, setFailure] = useState('');
  const count = runningCount(node);
  const requireName = Boolean(node.agentId) || count !== 0;
  const canRevoke = node.state !== 'Revoked' && (!requireName || input === node.name) && !failure;

  async function confirm() {
    if (!canRevoke || saving) return;
    setSaving(true);
    try {
      // 确认时重新读取，防止用户在旧列表里对刚改绑、改名或重连的节点直接吊销。
      const latest = await listDistributedNodes(workspaceId);
      const current = latest.nodes.find((item) => item.nodeId === node.nodeId);
      if (!latest.enabled || !current || current.name !== node.name ||
        current.agentId !== node.agentId || current.state !== node.state ||
        current.generation !== node.generation || runningCount(current) !== count) {
        setFailure('节点或绑定情况已变化。请刷新列表，重新核对影响范围。');
        return;
      }
      await revokeDistributedNode(workspaceId, node.nodeId);
      message.success(`节点「${node.name}」已吊销`);
      onRefresh();
    } catch {
      setFailure('无法确认吊销结果。请刷新列表查看最新状态，检查连接和管理员权限后重试。');
    } finally {
      setSaving(false);
    }
  }

  return (
    <ResponsiveModal
      open
      title={`确认吊销节点「${node.name}」？`}
      okText="确认吊销"
      cancelText="取消"
      okButtonProps={{ danger: true, disabled: !canRevoke }}
      confirmLoading={saving}
      maskClosable={false}
      onCancel={() => { if (!saving) onClose(); }}
      onOk={() => void confirm()}
    >
      <Space direction="vertical" size={12} style={{ width: '100%' }}>
        <Alert
          type="warning"
          showIcon
          message="吊销后原节点身份永久失效，正在执行的操作会中断"
          description="建议先暂停派单，等操作结束并改绑或解绑智能体。如需再次接入，必须重新配对。"
        />
        <Typography.Text type="secondary">节点标识 {node.nodeId}</Typography.Text>
        <div>受影响的智能体 · {node.agentId ? `1 个（${agentName || node.agentId}）` : '0 个'}</div>
        <div>正在执行的操作 · {count === null ? '数量未知，请先确认相关任务已经结束' : `${count} 项`}</div>
        {requireName && (
          <label htmlFor="revoke-node-confirmation">
            请输入节点名称「{node.name}」确认吊销
            <Input
              id="revoke-node-confirmation"
              aria-label="输入节点名称确认吊销"
              autoComplete="off"
              value={input}
              disabled={saving || Boolean(failure)}
              onChange={(event) => setInput(event.target.value)}
            />
          </label>
        )}
        {failure && (
          <Alert
            type="error"
            showIcon
            message={failure}
            action={<Button size="small" onClick={onRefresh}>刷新列表</Button>}
          />
        )}
      </Space>
    </ResponsiveModal>
  );
}
