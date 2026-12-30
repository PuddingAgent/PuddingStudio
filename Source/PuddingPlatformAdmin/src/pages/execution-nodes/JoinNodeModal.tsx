import {
  ClockCircleOutlined,
  ReloadOutlined,
  SafetyCertificateOutlined,
} from '@ant-design/icons';
import { Alert, Button, Space, Spin, Tabs, Tag, Typography } from 'antd';
import React, { useEffect, useState } from 'react';
import { ResponsiveModal as Modal } from '@/components/ResponsiveOverlay';
import {
  createDistributedNodePair,
  type DistributedNodePairResponse,
  formatCountdownSeconds,
} from '@/services/platform/distributedNodesApi';
import { NodeCommand } from './NodeCommand';

export interface JoinNodeModalProps {
  open: boolean;
  workspaceId: string;
  workspaceName?: string;
  onClose: () => void;
}

// 安装器使用打包时写入的端点，配对码通过交互输入单独提供。
const linuxInstall = [
  'bash ./systemd.sh --user prepare node-a',
  'cp systemd.sh pudding-noded-linux-x64.tar.gz /raid10/pudding-node/node-a/',
  'bash /raid10/pudding-node/node-a/systemd.sh --user install node-a',
].join(' &&\n');
const windowsInstall = String.raw`& .\install.ps1 -Package .\pudding-noded-win-x64.zip -DataDir 'D:\PuddingNodes\win-a' -Token ([pscredential]::new('node', (Read-Host '一次性配对码' -AsSecureString)).GetNetworkCredential().Password)`;

function calcRemainingSeconds(expiresAt: string): number {
  const target = new Date(expiresAt).getTime();
  if (Number.isNaN(target)) return 0;
  return Math.max(0, Math.ceil((target - Date.now()) / 1000));
}

function JoinCommands({ pair, method, onChange }: {
  pair: DistributedNodePairResponse;
  method: string;
  onChange: (method: string) => void;
}) {
  // 仅接受 NodeEndpoint.JoinCommand 的已知格式，不执行响应，也不把未知内容带入模板。
  const match = /^echo '([A-Za-z0-9+/_-]+=*)' \| pudding-noded --transport (plain|tls|mtls) --endpoint (https?:\/\/(?:\d{1,3}\.){3}\d{1,3}:\d{1,5}) --token-stdin$/.exec(pair.joinCommand);
  if (!match?.[3].startsWith(match[2] === 'plain' ? 'http://' : 'https://')) {
    return (
      <Alert
        type="error"
        showIcon
        message="无法核对加入地址和配对码"
        description="请重新生成命令。如仍无法识别，请联系管理员核对节点服务版本。"
      />
    );
  }
  const [, code, transport, endpoint] = match;
  const plain = transport === 'plain';
  const direct = method === 'direct';
  const linux = method === 'linux';

  return (
    <>
      <Alert
        type={plain ? 'warning' : 'info'}
        showIcon
        message={plain
          ? '当前使用明文传输，仅限可信局域网'
          : transport === 'mtls' ? '已启用双向证书认证（mTLS）' : '已启用加密传输（TLS）'}
        description={plain
          ? '请勿通过公网接入。配对码和操作内容会以明文传输。'
          : '请确认目标机器信任服务端证书，并核对安装包的传输方式与下方地址。'}
      />
      <Typography.Text>目标地址 <Typography.Text code>{endpoint}</Typography.Text></Typography.Text>
      <Tabs
        activeKey={method}
        onChange={onChange}
        items={[
          { key: 'linux', label: 'Linux · systemd' },
          { key: 'windows', label: 'Windows · 计划任务' },
          { key: 'direct', label: '开发直连' },
        ]}
      />
      {direct ? (
        <div>确认终端能运行 pudding-noded。命令包含一次性配对码，请使用不保存历史记录的终端，保持进程运行。</div>
      ) : (
        <div>
          {linux
            ? '使用普通账号，在 Linux x64 离线包目录打开 Bash。确认 /raid10 独立挂载、实例父目录可写且已启用 linger。将 node-a 统一替换为新实例名。若管理员已建好空实例目录，请跳过第一行。'
            : '使用计划任务的运行账号，在 Windows x64 离线包目录打开 PowerShell。将示例路径换成新实例的独立数据目录。'}
          核对安装脚本中的地址与上方一致，运行命令后按提示粘贴配对码。
        </div>
      )}
      <NodeCommand
        key={method}
        command={direct ? pair.joinCommand : linux ? linuxInstall : windowsInstall}
        testId="pair-join-command"
      />
      {!direct && <NodeCommand label="复制配对码" command={code} />}
    </>
  );
}

export const JoinNodeModal: React.FC<JoinNodeModalProps> = ({
  open, workspaceId, workspaceName, onClose,
}) => {
  const [pair, setPair] = useState<DistributedNodePairResponse>();
  const [method, setMethod] = useState('linux');
  const [attempt, setAttempt] = useState(0);
  const [failed, setFailed] = useState(false);
  const [remainingSeconds, setRemainingSeconds] = useState(0);

  useEffect(() => {
    setPair(undefined);
    setFailed(false);
    if (!open || !workspaceId) {
      setMethod('linux');
      return;
    }
    let active = true;
    createDistributedNodePair(workspaceId).then((next) => {
      if (!active) return;
      setPair(next);
      setRemainingSeconds(calcRemainingSeconds(next.expiresAt));
    }).catch(() => {
      if (active) setFailed(true);
    });
    return () => { active = false; };
  }, [open, workspaceId, attempt]);

  useEffect(() => {
    if (!open || !pair?.expiresAt) return;
    const timer = window.setInterval(() => {
      const seconds = calcRemainingSeconds(pair.expiresAt);
      setRemainingSeconds(seconds);
      if (!seconds) window.clearInterval(timer);
    }, 1000);
    return () => window.clearInterval(timer);
  }, [open, pair]);

  const loading = open && !pair && !failed;
  const regenerate = () => setAttempt((previous) => previous + 1);

  return (
    <Modal
      open={open}
      onCancel={onClose}
      title={<Space><SafetyCertificateOutlined />加入新工作节点</Space>}
      width={680}
      destroyOnHidden
      footer={
        <Space>
          <Button icon={<ReloadOutlined />} loading={loading} onClick={regenerate}>
            重新生成
          </Button>
          <Button type="primary" onClick={onClose}>完成</Button>
        </Space>
      }
    >
      <Space direction="vertical" size={12} style={{ width: '100%' }}>
        <div>
          在目标机器上执行以下步骤，加入当前工作区{workspaceName ? `「${workspaceName}」` : ''}。
          完成后刷新列表，确认节点在线且心跳持续更新。
        </div>
        <div>配对码仅供一台节点使用，关闭后不再显示。请勿发到聊天、任务卡或日志中。</div>
        {loading && <Spin />}
        {failed && (
          <Alert
            type="error"
            showIcon
            message="无法生成加入命令"
            description="请确认已启用分布式工作节点，且当前账号是管理员。"
            action={<Button size="small" onClick={regenerate}>重试</Button>}
          />
        )}
        {open && pair && (
          <>
            <Space>
              <ClockCircleOutlined />
              配对码剩余时间
              <Tag
                color={remainingSeconds <= 120 ? 'warning' : 'processing'}
                data-testid="pair-countdown"
              >
                {formatCountdownSeconds(remainingSeconds)}
              </Tag>
            </Space>
            {remainingSeconds > 0 ? (
              <JoinCommands pair={pair} method={method} onChange={setMethod} />
            ) : (
              <Alert type="error" showIcon message="配对码已过期，请点击下方「重新生成」获取新命令。" />
            )}
          </>
        )}
      </Space>
    </Modal>
  );
};

export default JoinNodeModal;
