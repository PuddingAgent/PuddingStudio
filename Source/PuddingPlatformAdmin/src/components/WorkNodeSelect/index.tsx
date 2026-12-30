import { ReloadOutlined } from '@ant-design/icons';
import { Alert, Button, Select, Space, Tag, Typography } from 'antd';
import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  listWorkspaceAgents,
  type WorkspaceAgentDto,
} from '@/services/platform/api';
import {
  formatNodeOsArch,
  getNodeDisabledReason,
  getNodeStateMeta,
  isRemoteNodeSelectable,
  LOCAL_NODE_VALUE,
  listDistributedNodes,
  missingNodeCli,
  pickRecommendedNode,
  type DistributedNodeDto,
  type DistributedNodeListResponse,
} from '@/services/platform/distributedNodesApi';
import { NodeCliWarning } from './NodeCliWarning';

const { Text } = Typography;

export interface WorkNodeLoadedInfo {
  enabled: boolean;
  recommendedNode: string;
  nodes: DistributedNodeDto[];
}

export interface WorkNodeSelectProps {
  id?: string;
  workspaceId: string;
  value?: string;
  onChange?: (value: string | undefined) => void;
  canAdmin: boolean;
  mode: 'create' | 'edit';
  currentAgentId?: string;
  cliDriver?: string;
  disabled?: boolean;
  allowClear?: boolean;
  onLoaded?: (info: WorkNodeLoadedInfo) => void;
}

interface NodeOptionItem {
  value: string;
  label: string;
  name: string;
  osArch: string;
  stateLabel: string;
  stateColor: string;
  bindingLabel: string;
  isLocal: boolean;
  recommended: boolean;
  disabled: boolean;
  disabledReason: string | null;
  missingCli?: string;
}

export const WorkNodeSelect: React.FC<WorkNodeSelectProps> = ({
  id,
  workspaceId,
  value,
  onChange,
  canAdmin,
  mode,
  currentAgentId,
  cliDriver,
  disabled = false,
  allowClear = mode === 'create',
  onLoaded,
}) => {
  const [data, setData] = useState<DistributedNodeListResponse | null>(null);
  const [agents, setAgents] = useState<WorkspaceAgentDto[]>([]);
  const [loading, setLoading] = useState(false);
  const [loadFailed, setLoadFailed] = useState(false);
  const [reloadTick, setReloadTick] = useState(0);
  const onLoadedRef = useRef(onLoaded);
  onLoadedRef.current = onLoaded;
  const driverRef = useRef(cliDriver);
  driverRef.current = cliDriver;

  const reload = useCallback(() => {
    setReloadTick((n) => n + 1);
  }, []);

  useEffect(() => {
    if (!workspaceId) return;
    let active = true;
    setLoading(true);
    setLoadFailed(false);

    Promise.resolve()
      .then(() => listDistributedNodes(workspaceId))
      .then((res) => {
        if (!active) return;
        setData(res);
        const recommendedNode = pickRecommendedNode(res, canAdmin, driverRef.current);
        onLoadedRef.current?.({
          enabled: res.enabled,
          recommendedNode,
          nodes: res.nodes,
        });
        if (res.nodes.some((n) => Boolean(n.agentId))) {
          Promise.resolve()
            .then(() => listWorkspaceAgents(workspaceId))
            .then((wsAgents) => {
              if (active && Array.isArray(wsAgents)) setAgents(wsAgents);
            })
            .catch(() => {
              // 仅用于显示智能体可读名称，失败不影响选择
            });
        }
      })
      .catch(() => {
        if (!active) return;
        setLoadFailed(true);
        setData(null);
      })
      .finally(() => {
        if (active) setLoading(false);
      });

    return () => {
      active = false;
    };
  }, [workspaceId, canAdmin, reloadTick]);

  const agentNameMap = useMemo(() => {
    const map = new Map<string, string>();
    for (const item of agents) {
      map.set(item.agentId, item.displayName || item.name || item.agentId);
    }
    return map;
  }, [agents]);

  const recommendedNode = useMemo(() => {
    if (!data) return LOCAL_NODE_VALUE;
    return pickRecommendedNode(data, canAdmin, cliDriver);
  }, [data, canAdmin, cliDriver]);

  const options = useMemo<NodeOptionItem[]>(() => {
    const localValue = data?.local || LOCAL_NODE_VALUE;
    const localOption: NodeOptionItem = {
      value: localValue,
      label:
        recommendedNode === localValue
          ? '本机节点 · 本机 · 在线 · 推荐'
          : '本机节点 · 本机 · 在线',
      name: '本机节点',
      osArch: '本机',
      stateLabel: '在线',
      stateColor: 'green',
      bindingLabel: '可复用',
      isLocal: true,
      recommended: recommendedNode === localValue,
      disabled: false,
      disabledReason: null,
    };

    const remoteOptions: NodeOptionItem[] = (data?.nodes ?? []).map((node) => {
      const stateMeta = getNodeStateMeta(node.state, node.draining);
      const osArch = formatNodeOsArch(node);
      const isCurrent = Boolean(currentAgentId && node.agentId === currentAgentId);
      const bindingLabel = isCurrent
        ? '当前绑定'
        : node.agentId
          ? `已绑：${agentNameMap.get(node.agentId) ?? node.agentId}`
          : '空闲';
      const selectable = isRemoteNodeSelectable(node, {
        canAdmin,
        currentAgentId,
      });
      const disabledReason = getNodeDisabledReason(node, {
        canAdmin,
        currentAgentId,
      });
      const isRec = recommendedNode === node.nodeId;
      const missingCli = missingNodeCli(node, cliDriver);
      const parts = [node.name, osArch, stateMeta.label, bindingLabel];
      if (missingCli) parts.push(`缺少 ${missingCli}`);
      if (isRec) parts.push('推荐');
      if (disabledReason) parts.push(disabledReason);

      return {
        value: node.nodeId,
        label: parts.join(' · '),
        name: node.name,
        osArch,
        stateLabel: stateMeta.label,
        stateColor: stateMeta.tagColor,
        bindingLabel,
        isLocal: false,
        recommended: isRec,
        missingCli,
        disabled: !selectable,
        disabledReason,
      };
    });

    remoteOptions.sort((a, b) => Number(!!a.missingCli) - Number(!!b.missingCli));
    return [localOption, ...remoteOptions];
  }, [data, recommendedNode, canAdmin, currentAgentId, agentNameMap, cliDriver]);

  const editLocked = mode === 'edit' && (!canAdmin || (data !== null && !data.enabled));

  return (
    <div>
      <Select
        id={id}
        aria-label="工作节点"
        value={value}
        onChange={(next) => onChange?.(next)}
        loading={loading}
        disabled={disabled || editLocked}
        allowClear={allowClear && !editLocked}
        placeholder="请选择工作节点"
        optionFilterProp="label"
        showSearch
        options={options}
        optionRender={(option) => {
          const item = option.data as NodeOptionItem;
          return (
            <div
              style={{
                display: 'flex',
                alignItems: 'center',
                justifyContent: 'space-between',
                gap: 8,
                flexWrap: 'wrap',
              }}
            >
              <Space size={6} wrap>
                <span style={{ fontWeight: 500 }}>{item.name}</span>
                <Text type="secondary" style={{ fontSize: 12 }}>
                  {item.osArch}
                </Text>
                <Tag color={item.stateColor} bordered={false} style={{ marginInlineEnd: 0 }}>
                  {item.stateLabel}
                </Tag>
                {item.recommended && (
                  <Tag color="blue" bordered={false} style={{ marginInlineEnd: 0 }}>
                    推荐
                  </Tag>
                )}
                {item.missingCli && <Tag color="orange">缺少对应 CLI</Tag>}
              </Space>
              <Space size={4}>
                <Text type="secondary" style={{ fontSize: 12 }}>
                  {item.bindingLabel}
                </Text>
                {item.disabledReason && (
                  <Tag bordered={false} style={{ marginInlineEnd: 0 }}>
                    {item.disabledReason}
                  </Tag>
                )}
              </Space>
            </div>
          );
        }}
      />

      <NodeCliWarning
        missing={options.find((item) => item.value === value)?.missingCli}
        action={
          canAdmin && !editLocked && (
            <Button size="small" disabled={disabled} onClick={() => onChange?.(recommendedNode)}>
              {recommendedNode === LOCAL_NODE_VALUE ? '改用本机' : '改用推荐节点'}
            </Button>
          )
        }
      />

      {loadFailed && (
        <Alert
          type="warning"
          showIcon
          style={{ marginTop: 8 }}
          message="未能读取远程工作节点，当前可选择本机节点继续。"
          action={
            <Button size="small" icon={<ReloadOutlined />} onClick={reload}>
              重新加载节点
            </Button>
          }
        />
      )}

      {!loadFailed && data && !data.enabled && (
        <div style={{ marginTop: 6, fontSize: 12 }}>
          <Text type="secondary">
            当前站点未启用分布式工作节点，智能体将在本机运行。{' '}
          </Text>
          <a href="/admin/execution-nodes" target="_blank" rel="noreferrer">
            查看节点设置
          </a>
        </div>
      )}

      {!loadFailed && data?.enabled && !canAdmin && (
        <div style={{ marginTop: 6, fontSize: 12 }}>
          <Text type="secondary">
            {mode === 'edit'
              ? '仅系统管理员可切换智能体绑定的工作节点。'
              : '当前账号仅支持选择本机节点；如需绑定远程工作节点，请联系管理员。'}
          </Text>
        </div>
      )}

      {!loadFailed && data?.enabled && canAdmin && mode === 'edit' && (
        <div style={{ marginTop: 6, fontSize: 12 }}>
          <Text type="secondary">
            切换工作节点前请确保原工作区 Git 无未提交改动。
          </Text>
        </div>
      )}
    </div>
  );
};

export default WorkNodeSelect;
