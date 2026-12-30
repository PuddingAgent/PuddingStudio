import { useModel } from '@umijs/max';
import { Alert, App, Button, Space, Spin } from 'antd';
import React, { useEffect, useState } from 'react';
import { ResponsiveModal } from '@/components/ResponsiveOverlay';
import { RemoteNodeSelect } from '@/components/WorkNodeSelect/RemoteNodeSelect';
import type { WorkspaceAgentDto } from '@/services/platform/api';
import {
  agentNodeDriver,
  type DistributedNodeListResponse,
  extractNodeApiError,
  isRemoteNodeSelectable,
  listDistributedNodes,
  LOCAL_NODE_VALUE,
  setTaskNodeOverride,
} from '@/services/platform/distributedNodesApi';
import type { TaskDto } from '../../workspace-tasks/types';

export function TaskWorkNode({
  task, workspaceId, agents, readOnly, changed,
}: {
  task: TaskDto;
  workspaceId: string;
  agents: WorkspaceAgentDto[];
  readOnly: boolean;
  changed: (task: TaskDto) => void;
}) {
  const { initialState } = useModel('@@initialState');
  const { message } = App.useApp();
  const canEdit = !readOnly && initialState?.currentUser?.access === 'admin';
  const view = task.executionView;
  const agentId = task.activeAssignmentId
    ? view?.activeExecutions[0]?.agentId ?? view?.assignedPendingAgent ?? view?.ownerReply?.agentId
    : task.preferredAgentId;
  const agent = agents.find((item) => item.agentId === agentId);
  const effectiveId = task.nodeOverride || agent?.nodeBinding;
  const remote = effectiveId && effectiveId !== LOCAL_NODE_VALUE ? effectiveId : undefined;
  const [data, setData] = useState<DistributedNodeListResponse>();
  const [open, setOpen] = useState(false);
  const [target, setTarget] = useState<string>();
  const [saving, setSaving] = useState(false);
  const [loading, setLoading] = useState(false);
  const [failure, setFailure] = useState('');
  const [revision, setRevision] = useState(0);

  const needsNodes = !!remote || open;
  useEffect(() => {
    if (!needsNodes) return;
    let active = true;
    setLoading(true);
    setFailure('');
    listDistributedNodes(workspaceId)
      .then((result) => {
        if (active) setData(result);
      })
      .catch(() => {
        if (active) {
          setData(undefined);
          setFailure('无法读取工作节点，请刷新后重试。');
        }
      })
      .finally(() => { if (active) setLoading(false); });
    return () => { active = false; };
  }, [workspaceId, needsNodes, revision]);

  const nodes = data?.nodes ?? [];
  const nodeName = nodes.find((item) => item.nodeId === remote)?.name || remote?.slice(0, 8);
  const label = task.nodeOverride
    ? `任务指定 · ${nodeName}`
    : `跟随智能体${nodeName ? ` · ${nodeName}` : agent?.nodeBinding === LOCAL_NODE_VALUE ? ' · 本机' : ''}`;
  const available = (node: typeof nodes[number]) =>
    isRemoteNodeSelectable(node, { canAdmin: canEdit, currentAgentId: agentId ?? undefined });

  async function save(nodeId: string | null) {
    if (!canEdit || saving || !data?.enabled || loading) return;
    setSaving(true);
    try {
      await setTaskNodeOverride(workspaceId, task.taskId, nodeId);
      changed({ ...task, nodeOverride: nodeId });
      setOpen(false);
      message.success(nodeId ? '已为此任务指定工作节点' : '已恢复跟随智能体');
    } catch (err) {
      setFailure(extractNodeApiError(err, '无法更改工作节点。请等当前操作结束，刷新后重试。'));
    } finally {
      setSaving(false);
    }
  }

  const summary = `工作节点 · ${label}`;
  if (!canEdit) return <span title={remote}>{summary}</span>;
  return (
    <>
      <button type="button" title={remote} onClick={() => {
        setTarget(undefined);
        setRevision((n) => n + 1);
        setOpen(true);
      }}>
        {summary}
      </button>
      <ResponsiveModal
        open={open}
        title="设置任务工作节点"
        okText="保存设置"
        cancelText="取消"
        onCancel={() => { if (!saving) setOpen(false); }}
        onOk={() => { if (target) void save(target); }}
        confirmLoading={saving}
        okButtonProps={{ disabled: loading || !data?.enabled || target === task.nodeOverride ||
          !nodes.some((node) => node.nodeId === target && available(node)) }}
      >
        <Space direction="vertical" size={12} style={{ width: '100%' }}>
          <Space wrap>
            <span>当前设置 · {label}</span>
            {task.nodeOverride && data?.enabled && (
              <Button size="small" disabled={saving || loading} onClick={() => void save(null)}>
                清除指定节点
              </Button>
            )}
          </Space>
          <span>仅对本任务生效。任务中有操作正在运行时，请等操作结束后再切换。</span>
          {loading ? <Spin size="small" /> : data?.enabled && nodes.some(available) && (
            <RemoteNodeSelect
              nodes={nodes}
              value={target}
              disabled={saving}
              currentAgentId={agentId ?? undefined}
              cliDriver={agentNodeDriver(agent)}
              onChange={(id) => { setTarget(id); setFailure(''); }}
            />
          )}
          {!loading && (failure || !data?.enabled || !nodes.some(available)) && (
            <Alert
              showIcon
              type={failure ? 'error' : 'info'}
              message={failure || (data?.enabled ? '暂无可用的远程节点，请接入或释放节点后刷新。' : '当前站点未启用远程工作节点。')}
              action={
                <Space wrap>
                  <Button size="small" disabled={saving} onClick={() => { setTarget(undefined); setRevision((n) => n + 1); }}>刷新节点</Button>
                  <a href={`/admin/execution-nodes?workspaceId=${encodeURIComponent(workspaceId)}`} target="_blank" rel="noreferrer">管理节点</a>
                </Space>
              }
            />
          )}
        </Space>
      </ResponsiveModal>
    </>
  );
}
