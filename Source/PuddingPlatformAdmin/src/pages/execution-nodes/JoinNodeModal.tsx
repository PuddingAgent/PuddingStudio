import {
  CheckOutlined,
  ClockCircleOutlined,
  CopyOutlined,
  ReloadOutlined,
  SafetyCertificateOutlined,
} from '@ant-design/icons';
import {
  Alert,
  App,
  Button,
  Space,
  Spin,
  Tag,
  Typography,
} from 'antd';
import React, { useCallback, useEffect, useState } from 'react';
import { ResponsiveModal as Modal } from '@/components/ResponsiveOverlay';
import { errorContent } from '@/components/RecoveryMessage';
import {
  createDistributedNodePair,
  extractNodeApiError,
  formatCountdownSeconds,
  type DistributedNodePairResponse,
} from '@/services/platform/distributedNodesApi';

const { Text, Paragraph } = Typography;

export interface JoinNodeModalProps {
  open: boolean;
  workspaceId: string;
  workspaceName?: string;
  onClose: () => void;
}

async function copyText(text: string): Promise<boolean> {
  if (typeof navigator !== 'undefined' && navigator.clipboard?.writeText) {
    try {
      await navigator.clipboard.writeText(text);
      return true;
    } catch {
      // Fallback below
    }
  }
  if (typeof document === 'undefined') return false;
  const textarea = document.createElement('textarea');
  textarea.value = text;
  textarea.setAttribute('readonly', 'true');
  textarea.style.position = 'fixed';
  textarea.style.opacity = '0';
  document.body.appendChild(textarea);
  textarea.select();
  try {
    return document.execCommand('copy');
  } catch {
    return false;
  } finally {
    document.body.removeChild(textarea);
  }
}

function calcRemainingSeconds(expiresAt?: string): number {
  if (!expiresAt) return 0;
  const target = new Date(expiresAt).getTime();
  if (Number.isNaN(target)) return 0;
  return Math.max(0, Math.ceil((target - Date.now()) / 1000));
}

export const JoinNodeModal: React.FC<JoinNodeModalProps> = ({
  open,
  workspaceId,
  workspaceName,
  onClose,
}) => {
  const { message } = App.useApp();
  const [pair, setPair] = useState<DistributedNodePairResponse | null>(null);
  const [loading, setLoading] = useState(false);
  const [failedText, setFailedText] = useState<string | null>(null);
  const [remainingSeconds, setRemainingSeconds] = useState(0);
  const [copied, setCopied] = useState(false);

  const generate = useCallback(async () => {
    if (!workspaceId) return;
    setLoading(true);
    setFailedText(null);
    setCopied(false);
    try {
      const next = await createDistributedNodePair(workspaceId);
      setPair(next);
      setRemainingSeconds(calcRemainingSeconds(next.expiresAt));
    } catch (err) {
      setPair(null);
      setRemainingSeconds(0);
      setFailedText(
        extractNodeApiError(err, '生成加入命令失败，请确认已启用分布式节点且具备管理员权限。'),
      );
    } finally {
      setLoading(false);
    }
  }, [workspaceId]);

  useEffect(() => {
    if (!open) {
      setPair(null);
      setFailedText(null);
      setRemainingSeconds(0);
      setCopied(false);
      return;
    }
    void generate();
  }, [open, generate]);

  useEffect(() => {
    if (!open || !pair?.expiresAt) return;
    setRemainingSeconds(calcRemainingSeconds(pair.expiresAt));
    const timer = window.setInterval(() => {
      setRemainingSeconds(calcRemainingSeconds(pair.expiresAt));
    }, 1000);
    return () => window.clearInterval(timer);
  }, [open, pair?.expiresAt]);

  const expired = Boolean(pair) && remainingSeconds <= 0;

  const handleCopy = async () => {
    if (!pair?.joinCommand || expired) return;
    const ok = await copyText(pair.joinCommand);
    if (ok) {
      setCopied(true);
      message.success('已复制一行加入命令');
      window.setTimeout(() => setCopied(false), 2500);
    } else {
      message.warning('自动复制未成功，请手动选中命令复制');
    }
  };

  return (
    <Modal
      open={open}
      onCancel={onClose}
      title={
        <Space>
          <SafetyCertificateOutlined />
          <span>加入新工作节点</span>
        </Space>
      }
      width={620}
      destroyOnHidden
      footer={
        <Space>
          <Button
            icon={<ReloadOutlined />}
            loading={loading}
            onClick={() => void generate()}
          >
            重新生成
          </Button>
          <Button type="primary" onClick={onClose}>
            完成
          </Button>
        </Space>
      }
    >
      <Space direction="vertical" size={14} style={{ width: '100%', marginTop: 8 }}>
        <Paragraph type="secondary" style={{ marginBottom: 0 }}>
          在目标机器的终端（PowerShell 或 Bash）中执行下方一行命令，节点将自动完成注册并接入当前工作区
          {workspaceName ? `「${workspaceName}」` : ''}。
        </Paragraph>

        <Alert
          type="warning"
          showIcon
          message="一次性注册密钥，关闭窗口后不再展示"
          description="命令中包含一次性配对凭据，仅用于当前单次接入；请勿粘贴到聊天记录、任务卡或公开日志。"
        />

        <Spin spinning={loading}>
          {failedText ? (
            <Alert
              type="error"
              showIcon
              message="无法生成加入命令"
              description={errorContent(failedText)}
              action={
                <Button size="small" onClick={() => void generate()}>
                  重试
                </Button>
              }
            />
          ) : pair ? (
            <Space direction="vertical" size={10} style={{ width: '100%' }}>
              <div
                style={{
                  display: 'flex',
                  alignItems: 'center',
                  justifyContent: 'space-between',
                  flexWrap: 'wrap',
                  gap: 8,
                }}
              >
                <Space size={8}>
                  <ClockCircleOutlined />
                  <Text strong>有效倒计时：</Text>
                  <Tag
                    color={expired ? 'error' : remainingSeconds <= 120 ? 'warning' : 'processing'}
                    data-testid="pair-countdown"
                  >
                    {formatCountdownSeconds(remainingSeconds)}
                  </Tag>
                </Space>
                <Button
                  type="primary"
                  size="small"
                  icon={copied ? <CheckOutlined /> : <CopyOutlined />}
                  disabled={expired}
                  onClick={() => void handleCopy()}
                >
                  {copied ? '已复制' : '复制命令'}
                </Button>
              </div>

              {expired && (
                <Alert
                  type="error"
                  showIcon
                  message="配对码已过期，请点击下方「重新生成」获取新命令。"
                />
              )}

              <pre
                data-testid="pair-join-command"
                style={{
                  margin: 0,
                  padding: '12px 14px',
                  borderRadius: 8,
                  background: 'var(--ant-color-fill-alter, #f5f5f5)',
                  border: '1px solid var(--ant-color-border-secondary, #e5e7eb)',
                  whiteSpace: 'pre-wrap',
                  wordBreak: 'break-all',
                  fontFamily: 'ui-monospace, SFMono-Regular, Menlo, Consolas, monospace',
                  fontSize: 13,
                  lineHeight: 1.55,
                  opacity: expired ? 0.55 : 1,
                }}
              >
                {pair.joinCommand}
              </pre>
            </Space>
          ) : null}
        </Spin>
      </Space>
    </Modal>
  );
};

export default JoinNodeModal;
