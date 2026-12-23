import {
  CheckCircleFilled,
  CopyOutlined,
  ExclamationCircleFilled,
  KeyOutlined,
  ReloadOutlined,
} from '@ant-design/icons';
import { Alert, Button, Input, Popconfirm, Space, Tag, Tooltip, Typography, message } from 'antd';
import * as React from 'react';
import { useMemo } from 'react';
import type {
  ExternalAgentBindingDto,
  McpBindingConnectionDto,
} from '@/services/platform/mcpBindingsApi';
import {
  buildMcpOnboardingPrompt,
  buildMcpServersJson,
  extractLoopbackEndpointLabel,
} from './mcpPayload';

const { Text } = Typography;

export interface McpConnectionOutputCardProps {
  binding: ExternalAgentBindingDto;
  connection: McpBindingConnectionDto | null;
  tokenOnce?: string | null;
  workspaceName?: string;
  resetting?: boolean;
  onRequestReset?: () => void;
}

async function copyText(text: string, successTip: string) {
  try {
    if (!navigator.clipboard?.writeText) {
      message.error('当前环境不支持自动复制，请展开下方预览手动复制。');
      return;
    }
    await navigator.clipboard.writeText(text);
    message.success(successTip);
  } catch {
    message.error('复制失败，请展开下方预览手动复制。');
  }
}

export const McpConnectionOutputCard: React.FC<McpConnectionOutputCardProps> = ({
  binding,
  connection,
  tokenOnce,
  workspaceName,
  resetting = false,
  onRequestReset,
}) => {
  const hasSecret = Boolean(tokenOnce && binding.tokenActive);
  const listening = Boolean(connection?.listening && connection?.url);
  const endpointHost = extractLoopbackEndpointLabel(connection?.url);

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

  return (
    <div className="qs-card" data-testid="mcp-connection-output">
      <div className="qs-card-header">
        <div>
          <div className="qs-card-title">接入端点与一键复制</div>
          <div className="qs-card-desc">
            修改权限后无需重新配置客户端，下一次工具调用立即生效。
          </div>
        </div>
        {listening ? (
          <Tag
            color="success"
            icon={<CheckCircleFilled />}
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

      {listening && connection?.url ? (
        <div
          style={{
            display: 'flex',
            alignItems: 'center',
            gap: 8,
            flexWrap: 'wrap',
            marginBottom: 10,
            fontSize: 12,
          }}
        >
          <Text type="secondary">本机端点：</Text>
          <Text code copyable={{ text: connection.url }}>
            {connection.url}
          </Text>
        </div>
      ) : (
        <Alert
          type="warning"
          showIcon
          style={{ marginBottom: 10 }}
          message="本机 MCP 监听未启动"
          description="请确认系统配置中已开启本机 MCP 服务并重启宿主，监听恢复后端点地址会自动显示在这里。"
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
              <Button
                size="small"
                type="primary"
                icon={<ReloadOutlined />}
                loading={resetting}
                onClick={onRequestReset}
              >
                重置密钥
              </Button>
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
            description="明文密钥仅在本次窗口内可见，关闭窗口后无法再次读取；后续如需再获取，请点击「重置密钥」。"
          />
          <div style={{ marginBottom: 12 }}>
            <Input.Password
              readOnly
              value={tokenOnce}
              aria-label="本次生成的访问密钥"
              prefix={<KeyOutlined />}
            />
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
                title="确认重置访问密钥？"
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
            icon={<CopyOutlined />}
            disabled={!hasSecret || !onboardingPromptText}
            onClick={() => {
              if (onboardingPromptText) {
                void copyText(
                  onboardingPromptText,
                  '已复制带密钥的接入提示词，请仅粘贴给可信本地智能体',
                );
              }
            }}
          >
            复制接入提示词（含密钥）
          </Button>
        </Tooltip>

        <Button
          icon={<CopyOutlined />}
          onClick={() =>
            void copyText(
              mcpJsonText,
              hasSecret
                ? '已复制含密钥的 MCP JSON 配置'
                : '已复制 MCP JSON 模板（请先重置密钥以填入明文凭据）',
            )
          }
        >
          {hasSecret ? '复制 MCP JSON 配置' : '复制 MCP JSON 模板'}
        </Button>
      </Space>

      <details style={{ marginTop: 12 }}>
        <summary
          style={{
            cursor: 'pointer',
            fontSize: 12,
            color: 'var(--pudding-chat-text-muted, #64748b)',
          }}
        >
          查看接入提示词与配置预览
        </summary>
        {onboardingPromptText && (
          <div style={{ marginTop: 8 }}>
            <Text type="secondary" style={{ fontSize: 12 }}>
              接入提示词（含本次密钥）
            </Text>
            <pre className="qs-code-preview">{onboardingPromptText}</pre>
          </div>
        )}
        <div style={{ marginTop: 8 }}>
          <Text type="secondary" style={{ fontSize: 12 }}>
            {hasSecret ? 'MCP 客户端配置片段' : 'MCP 客户端配置模板（不含明文密钥）'}
          </Text>
          <pre className="qs-code-preview">{mcpJsonText}</pre>
        </div>
      </details>
    </div>
  );
};

export default McpConnectionOutputCard;
