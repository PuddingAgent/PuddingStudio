import {
  CheckCircleFilled,
  CheckOutlined,
  CopyOutlined,
  ExclamationCircleFilled,
  KeyOutlined,
  ReloadOutlined,
} from '@ant-design/icons';
import {
  Alert,
  App,
  Button,
  Input,
  Popconfirm,
  Skeleton,
  Space,
  Tag,
  Tooltip,
  Typography,
  message as staticMessage,
} from 'antd';
import * as React from 'react';
import { useEffect, useMemo, useRef, useState } from 'react';
import type {
  ExternalAgentBindingDto,
  McpBindingConnectionDto,
  McpServerSettingsDto,
} from '@/services/platform/mcpBindingsApi';
import {
  buildMcpOnboardingPrompt,
  buildMcpServersJson,
  extractLoopbackEndpointLabel,
  isMcpPortFallback,
} from './mcpPayload';
import './QuickSettingsModal.less';

const { Text } = Typography;

export interface McpConnectionOutputCardProps {
  binding: ExternalAgentBindingDto;
  connection: McpBindingConnectionDto | null;
  connectionLoading?: boolean;
  connectionError?: string | null;
  onRetryConnection?: () => void;
  serverSettings?: McpServerSettingsDto | null;
  tokenOnce?: string | null;
  workspaceName?: string;
  resetting?: boolean;
  onRequestReset?: () => void;
}

type CopyTargetKey = 'prompt' | 'json' | 'token' | 'endpoint';

async function copyToClipboard(text: string): Promise<boolean> {
  try {
    if (navigator.clipboard?.writeText) {
      await navigator.clipboard.writeText(text);
      return true;
    }
  } catch {
    // Fall through to legacy textarea fallback
  }

  try {
    if (typeof document !== 'undefined' && typeof document.execCommand === 'function') {
      const textarea = document.createElement('textarea');
      textarea.value = text;
      textarea.setAttribute('readonly', '');
      textarea.style.position = 'fixed';
      textarea.style.opacity = '0';
      textarea.style.pointerEvents = 'none';
      document.body.appendChild(textarea);
      textarea.select();
      const copied = document.execCommand('copy');
      document.body.removeChild(textarea);
      return Boolean(copied);
    }
  } catch {
    // Ignored, return false below
  }
  return false;
}

export const McpConnectionOutputCard: React.FC<McpConnectionOutputCardProps> = ({
  binding,
  connection,
  connectionLoading = false,
  connectionError = null,
  onRetryConnection,
  serverSettings = null,
  tokenOnce,
  workspaceName,
  resetting = false,
  onRequestReset,
}) => {
  const { message: appMessage } = App.useApp();
  const message =
    typeof appMessage?.success === 'function' ? appMessage : staticMessage;
  const [copiedKey, setCopiedKey] = useState<CopyTargetKey | null>(null);
  const [copyStatusAnnouncement, setCopyStatusAnnouncement] = useState('');
  const copyResetTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);
  const previewDetailsRef = useRef<HTMLDetailsElement | null>(null);

  useEffect(() => {
    return () => {
      if (copyResetTimerRef.current) {
        clearTimeout(copyResetTimerRef.current);
      }
    };
  }, []);

  useEffect(() => {
    setCopiedKey(null);
    setCopyStatusAnnouncement('');
  }, [binding.agentId, tokenOnce]);

  const hasSecret = Boolean(tokenOnce && binding.tokenActive);
  const listening = Boolean(connection?.listening && connection?.url);
  const endpointHost = extractLoopbackEndpointLabel(connection?.url);
  const portFallback = isMcpPortFallback(serverSettings);

  const effectiveConnection = useMemo<McpBindingConnectionDto>(
    () =>
      connection ?? {
        agentId: binding.agentId,
        workspaceId: binding.workspaceId,
        displayName: binding.displayName,
        allowedHubPermissions: binding.allowedHubPermissions,
        enabled: binding.enabled,
        tokenActive: binding.tokenActive,
        listening: false,
        url: null,
        httpToolsUrl: null,
        mcpServers: {},
        instructions: '',
      },
    [binding, connection],
  );

  const mcpJsonText = useMemo(
    () => buildMcpServersJson(effectiveConnection, hasSecret ? tokenOnce : null),
    [effectiveConnection, hasSecret, tokenOnce],
  );

  const onboardingPromptText = useMemo(
    () =>
      hasSecret && tokenOnce
        ? buildMcpOnboardingPrompt({
            binding,
            connection: effectiveConnection,
            tokenOnce,
            workspaceName,
          })
        : null,
    [binding, effectiveConnection, hasSecret, tokenOnce, workspaceName],
  );

  const handleCopy = async (
    key: CopyTargetKey,
    text: string,
    successTip: string,
  ) => {
    const ok = await copyToClipboard(text);
    if (ok) {
      setCopiedKey(key);
      setCopyStatusAnnouncement(successTip);
      message.success(successTip);
      if (copyResetTimerRef.current) {
        clearTimeout(copyResetTimerRef.current);
      }
      copyResetTimerRef.current = setTimeout(() => {
        setCopiedKey((current) => (current === key ? null : current));
      }, 2000);
      return;
    }

    if (previewDetailsRef.current) {
      previewDetailsRef.current.open = true;
    }
    const failTip = '自动复制失败，已展开下方预览，请手动选中复制。';
    setCopyStatusAnnouncement(failTip);
    message.error(failTip);
  };

  return (
    <div
      className={`qs-card${hasSecret ? ' qs-card-highlight' : ''}`}
      data-testid="mcp-connection-output"
    >
      <div className="qs-card-header">
        <div className="qs-card-header-main">
          <div className="qs-card-title">
            <span>接入端点与一键复制</span>
            {hasSecret && (
              <Tag color="blue" bordered={false} style={{ margin: 0 }}>
                本次密钥可复制
              </Tag>
            )}
          </div>
          <div className="qs-card-desc">
            把提示词或 JSON 粘贴给外部客户端即可开始协作；后续修改权限即时生效，无需重新配置。
          </div>
        </div>
        {connectionError && !connection ? (
          <Tag
            color="error"
            icon={<ExclamationCircleFilled />}
            data-testid="mcp-endpoint-status"
          >
            读取失败
          </Tag>
        ) : connectionLoading && !connection ? (
          <Tag bordered={false} data-testid="mcp-endpoint-status">
            检测监听状态…
          </Tag>
        ) : listening ? (
          <Tag
            color={portFallback ? 'warning' : 'success'}
            icon={
              portFallback ? <ExclamationCircleFilled /> : <CheckCircleFilled />
            }
            data-testid="mcp-endpoint-status"
          >
            本机监听中 · {endpointHost}
          </Tag>
        ) : (
          <Tag
            color="warning"
            icon={<ExclamationCircleFilled />}
            data-testid="mcp-endpoint-status"
          >
            未监听
          </Tag>
        )}
      </div>

      {!binding.enabled && (
        <Alert
          type="info"
          showIcon
          style={{ marginBottom: 10 }}
          message="该外部接入当前已停用"
          description="停用期间外部客户端请求会被拒绝；在上方打开「外部接入开关」后立即恢复访问。"
        />
      )}

      {connectionError && !connection ? (
        <Alert
          type="error"
          showIcon
          style={{ marginBottom: 10 }}
          message="读取接入端点失败"
          description={connectionError}
          action={
            onRetryConnection && (
              <Button size="small" onClick={onRetryConnection}>
                重试
              </Button>
            )
          }
        />
      ) : connectionLoading && !connection ? (
        <div style={{ marginBottom: 10 }}>
          <Skeleton active title={false} paragraph={{ rows: 1 }} />
        </div>
      ) : listening && connection?.url ? (
        <div className="qs-endpoint-row">
          <Text type="secondary" style={{ fontSize: 12, flexShrink: 0 }}>
            本机端点
          </Text>
          <span className="qs-endpoint-url">{connection.url}</span>
          <Button
            size="small"
            type="text"
            icon={copiedKey === 'endpoint' ? <CheckOutlined /> : <CopyOutlined />}
            aria-label="复制本机端点地址"
            style={{ marginLeft: 'auto' }}
            onClick={() =>
              void handleCopy(
                'endpoint',
                connection.url ?? '',
                '已复制本机端点地址',
              )
            }
          >
            {copiedKey === 'endpoint' ? '已复制' : '复制地址'}
          </Button>
        </div>
      ) : (
        <Alert
          type="warning"
          showIcon
          style={{ marginBottom: 10 }}
          message="本机 MCP 监听未启动"
          description="请让管理员确认本机 MCP 服务已启动。端口被占用时，可在「设置 → MCP 共享」中更换端口并立即生效。"
          action={onRetryConnection && (
            <Button size="small" onClick={onRetryConnection}>重新检测</Button>
          )}
        />
      )}

      {!binding.tokenActive ? (
        <Alert
          type="error"
          showIcon
          style={{ marginBottom: 12 }}
          message="当前访问密钥已吊销"
          description="旧密钥已永久失效，外部客户端无法继续连接。点击「重置密钥」可签发新密钥。"
          action={
            onRequestReset && (
              <Popconfirm
                title={`确认重置「${binding.displayName}」的访问密钥？`}
                description="将签发一把新密钥并仅在当前窗口显示一次。"
                okText="确认重置"
                cancelText="取消"
                onConfirm={onRequestReset}
              >
                <Button
                  size="small"
                  type="primary"
                  icon={<ReloadOutlined />}
                  loading={resetting}
                >
                  重置密钥
                </Button>
              </Popconfirm>
            )
          }
        />
      ) : hasSecret && tokenOnce ? (
        <>
          <Alert
            type="warning"
            showIcon
            style={{ marginBottom: 10 }}
            message="此提示词与配置包含访问密钥，请仅粘贴给可信的本地智能体"
            description="明文密钥仅在本次窗口内可见，关闭窗口后无法再次读取；建议现在立即复制并保存给客户端。"
          />
          <div className="qs-token-row">
            <Input.Password
              readOnly
              value={tokenOnce}
              aria-label="本次生成的访问密钥"
              prefix={<KeyOutlined />}
              style={{ flex: 1 }}
            />
            <Button
              icon={copiedKey === 'token' ? <CheckOutlined /> : <CopyOutlined />}
              aria-label="复制本次生成的访问密钥"
              onClick={() =>
                void handleCopy(
                  'token',
                  tokenOnce,
                  '已复制访问密钥，请妥善保管并仅提供给可信本机工具',
                )
              }
            >
              {copiedKey === 'token' ? '已复制密钥' : '复制密钥'}
            </Button>
          </div>
        </>
      ) : (
        <Alert
          type="info"
          showIcon
          style={{ marginBottom: 12 }}
          message="明文密钥仅在新建或重置当次可复制"
          description="服务端不保存明文密钥，关闭窗口后无法找回。如需再次复制带密钥的提示词或配置，请点击「重置密钥」（旧密钥会立即失效）。"
          action={
            onRequestReset && (
              <Popconfirm
                title={`确认重置「${binding.displayName}」的访问密钥？`}
                description="旧密钥将立即失效，新密钥仅在本次窗口可见。"
                okText="确认重置"
                cancelText="取消"
                onConfirm={onRequestReset}
              >
                <Button
                  size="small"
                  icon={<ReloadOutlined />}
                  loading={resetting}
                >
                  重置密钥
                </Button>
              </Popconfirm>
            )
          }
        />
      )}

      <Space wrap>
        <Tooltip
          title={
            hasSecret
              ? '复制包含端点、密钥与当前权限说明的完整提示词'
              : '明文密钥仅当次可见，请先点击「重置密钥」再复制带密钥提示词'
          }
        >
          <Button
            type="primary"
            icon={copiedKey === 'prompt' ? <CheckOutlined /> : <CopyOutlined />}
            disabled={!hasSecret || !onboardingPromptText}
            aria-label="复制接入提示词（含密钥）"
            onClick={() => {
              if (onboardingPromptText) {
                void handleCopy(
                  'prompt',
                  onboardingPromptText,
                  '已复制带密钥的接入提示词，请仅粘贴给可信本地智能体',
                );
              }
            }}
          >
            {copiedKey === 'prompt'
              ? '已复制接入提示词'
              : '复制接入提示词（含密钥）'}
          </Button>
        </Tooltip>

        <Button
          icon={copiedKey === 'json' ? <CheckOutlined /> : <CopyOutlined />}
          aria-label={hasSecret ? '复制 MCP JSON 配置' : '复制 MCP JSON 模板'}
          onClick={() =>
            void handleCopy(
              'json',
              mcpJsonText,
              hasSecret
                ? '已复制含密钥的 MCP JSON 配置'
                : '已复制 MCP JSON 模板（请先重置密钥以填入明文凭据）',
            )
          }
        >
          {copiedKey === 'json'
            ? '已复制 JSON'
            : hasSecret
              ? '复制 MCP JSON 配置'
              : '复制 MCP JSON 模板'}
        </Button>
      </Space>

      {copyStatusAnnouncement && (
        <span
          role="status"
          aria-live="polite"
          style={{
            position: 'absolute',
            width: 1,
            height: 1,
            overflow: 'hidden',
            clip: 'rect(0 0 0 0)',
            whiteSpace: 'nowrap',
          }}
        >
          {copyStatusAnnouncement}
        </span>
      )}

      <details
        ref={previewDetailsRef}
        className="qs-details"
        style={{ marginTop: 12 }}
      >
        <summary>查看接入提示词与配置预览</summary>
        {onboardingPromptText && (
          <div>
            <div className="qs-preview-header">
              <Text type="secondary" style={{ fontSize: 12 }}>
                接入提示词（含本次密钥）
              </Text>
              <Button
                size="small"
                type="text"
                icon={
                  copiedKey === 'prompt' ? <CheckOutlined /> : <CopyOutlined />
                }
                onClick={() =>
                  void handleCopy(
                    'prompt',
                    onboardingPromptText,
                    '已复制带密钥的接入提示词，请仅粘贴给可信本地智能体',
                  )
                }
              >
                {copiedKey === 'prompt' ? '已复制' : '复制'}
              </Button>
            </div>
            <pre className="qs-code-preview">{onboardingPromptText}</pre>
          </div>
        )}
        <div>
          <div className="qs-preview-header">
            <Text type="secondary" style={{ fontSize: 12 }}>
              {hasSecret
                ? 'MCP 客户端配置片段'
                : 'MCP 客户端配置模板（不含明文密钥）'}
            </Text>
            <Button
              size="small"
              type="text"
              icon={copiedKey === 'json' ? <CheckOutlined /> : <CopyOutlined />}
              onClick={() =>
                void handleCopy(
                  'json',
                  mcpJsonText,
                  hasSecret
                    ? '已复制含密钥的 MCP JSON 配置'
                    : '已复制 MCP JSON 模板（请先重置密钥以填入明文凭据）',
                )
              }
            >
              {copiedKey === 'json' ? '已复制' : '复制'}
            </Button>
          </div>
          <pre className="qs-code-preview">{mcpJsonText}</pre>
        </div>
      </details>
    </div>
  );
};

export default McpConnectionOutputCard;
