import { Alert, Button, Radio, Space, Tabs, Typography } from 'antd';
import React, { useState } from 'react';
import { ResponsiveModal } from '@/components/ResponsiveOverlay';
import type { DistributedNodeDto } from '@/services/platform/distributedNodesApi';
import { NodeCommand } from './NodeCommand';

const linuxUninstall = [
  '[[ "$PWD" =~ ^/raid10/pudding-node/[a-z][a-z0-9-]{0,30}$ ]] &&',
  '  bash ./systemd.sh --user uninstall "$(basename "$PWD")"',
].join('\n');
const windowsUninstall = String.raw`$dir = Read-Host '请输入安装时的完整数据目录'
if ($dir -match '^[A-Za-z]:\\.+') { & .\install.ps1 -Uninstall -DataDir $dir }`;

const stepsStyle: React.CSSProperties = {
  display: 'grid',
  gap: 8,
  paddingInlineStart: 24,
  listStyle: 'decimal',
};

function Upgrade({ os }: { os: string }) {
  const linux = os === 'linux';
  const windows = os === 'windows';
  return (
    <ol style={stepsStyle}>
      <li>在列表中暂停派单，等正在执行的操作结束。核对原安装账号和实例目录。</li>
      <li>
        {linux
          ? '用户服务用 systemctl --user stop pudding-noded-实例名.service 停止。'
          : windows
            ? '在任务计划程序中核对目标程序路径，结束对应的计划任务。'
            : '在原终端停止直连进程。'}
        备份旧程序和数据目录，保留节点身份文件 node.json。
      </li>
      <li>
        校验新版离线包，解压到空目录，替换
        {linux ? ' /raid10/pudding-node/实例名/bin 中的程序并保留执行权限' :
          windows ? '计划任务指向的 bin 目录中的程序' : '原来的 pudding-noded 程序'}。
        不覆盖数据目录，不重新配对。
      </li>
      <li>
        {linux ? '用 systemctl --user start pudding-noded-实例名.service 启动。' :
          windows ? '重新运行原计划任务。' : '用原数据目录启动 pudding-noded。'}
        刷新列表，确认节点标识未变、心跳更新后恢复派单。若启动失败，先停机换回旧程序。
      </li>
    </ol>
  );
}

function Uninstall({ os }: { os: string }) {
  return (
    <Space direction="vertical" style={{ width: '100%' }}>
      <ol style={stepsStyle}>
        <li>暂停派单，等待正在执行的操作结束，备份需保留的工作区和日志。</li>
        <li>将智能体改绑到其他节点或解绑回本机，清除任务指定的节点。若暂停时无法解绑，暂时恢复派单，完成解绑后再次暂停。</li>
        <li>核对节点标识，在列表中吊销节点。原身份将永久失效。</li>
        <li>以原安装账号在目标机器卸载。确认服务已停止后，如需清理数据，只删除已核对并备份的实例目录。</li>
      </ol>
      {os === 'linux' ? (
        <>
          <div>进入 /raid10/pudding-node/实例名 目录，核对当前目录和服务名称。下列命令仅适用于用户服务。脚本会执行 systemctl --user disable --now，移除服务和程序，保留 data 目录。</div>
          <NodeCommand command={linuxUninstall} label="复制卸载命令" />
        </>
      ) : os === 'windows' ? (
        <>
          <div>在离线包目录打开 PowerShell，按提示输入原安装时的盘符和完整数据目录。脚本会移除计划任务和程序，保留工作区和回执。安装时未指定目录的实例请单独运行 .\install.ps1 -Uninstall。</div>
          <NodeCommand command={windowsUninstall} label="复制卸载命令" />
        </>
      ) : (
        <div>直连节点请停止原终端中的 pudding-noded 进程，确认数据目录后移除该实例的程序和身份文件。</div>
      )}
      <Typography.Text type="secondary">
        如需重新入网，请在列表中点击「生成加入命令」，使用新实例目录和新配对码。
      </Typography.Text>
    </Space>
  );
}

export function NodeOpsGuideModal({ node, onClose }: {
  node: DistributedNodeDto;
  onClose: () => void;
}) {
  const os = (node.os || node.capabilities?.os || '').trim().toLowerCase();
  const [method, setMethod] = useState(os === 'windows' || os === 'linux' ? os : 'direct');
  return (
    <ResponsiveModal
      open
      title={`升级/卸载指引 · ${node.name}`}
      width={640}
      onCancel={onClose}
      footer={<Button type="primary" onClick={onClose}>返回列表</Button>}
    >
      <Alert
        type="info"
        showIcon
        message={`请在目标机器上操作，先核对节点标识 ${node.nodeId}`}
        description="本页只提供指引。节点显示名可能与安装实例名不同，请勿用显示名拼接目录或服务名。"
      />
      <Radio.Group
        style={{ marginTop: 16 }}
        aria-label="原安装方式"
        value={method}
        onChange={(event) => setMethod(event.target.value)}
        options={[
          { value: 'linux', label: 'Linux 用户服务' },
          { value: 'windows', label: 'Windows 计划任务' },
          { value: 'direct', label: '开发直连' },
        ]}
      />
      <Tabs
        defaultActiveKey={node.state === 'Revoked' ? 'uninstall' : 'upgrade'}
        items={[
          { key: 'upgrade', label: '升级', disabled: node.state === 'Revoked', children: <Upgrade os={method} /> },
          { key: 'uninstall', label: '卸载与重新入网', children: <Uninstall key={method} os={method} /> },
        ]}
      />
    </ResponsiveModal>
  );
}
