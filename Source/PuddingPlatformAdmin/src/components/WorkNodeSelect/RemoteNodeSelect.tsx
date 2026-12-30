import { Select } from 'antd';
import React from 'react';
import {
  type DistributedNodeDto,
  getNodeDisabledReason,
  missingNodeCli,
} from '@/services/platform/distributedNodesApi';
import { NodeCliWarning } from './NodeCliWarning';

/** 只列远程目标。解绑回本机和清除任务指定节点由各自的独立操作处理。 */
export function RemoteNodeSelect({
  nodes, value, onChange, disabled, currentAgentId, cliDriver,
}: {
  nodes: DistributedNodeDto[];
  value?: string;
  onChange: (nodeId: string) => void;
  disabled: boolean;
  currentAgentId?: string;
  cliDriver?: string;
}) {
  const options = nodes.map((node) => {
    const reason = getNodeDisabledReason(node, { canAdmin: true, currentAgentId });
    const missing = missingNodeCli(node, cliDriver);
    return {
      value: node.nodeId,
      label: [node.name, reason, missing && `缺少 ${missing}`].filter(Boolean).join(' · '),
      disabled: !!reason,
      missing,
    };
  });
  return (
    <div>
      <Select
        aria-label="目标工作节点"
        placeholder="选择工作节点"
        style={{ width: '100%' }}
        showSearch
        optionFilterProp="label"
        disabled={disabled}
        value={value}
        onChange={onChange}
        options={options}
      />
      <NodeCliWarning missing={options.find((option) => option.value === value)?.missing} />
    </div>
  );
}
