import {
  ApiOutlined,
  PlusOutlined,
  ReloadOutlined,
} from '@ant-design/icons';
import {
  Alert,
  Badge,
  Button,
  Empty,
  InputNumber,
  message,
  Space,
  Spin,
  Tag,
  Typography,
} from 'antd';
import * as React from 'react';
import { useCallback, useEffect, useState } from 'react';
import {
  getMcpBindingConnection,
  getMcpServerSettings,
  listMcpBindings,
  updateMcpServerPort,
} from '@/services/platform/mcpBindingsApi';
import type {
  ExternalAgentBindingDto,
  McpBindingConnectionDto,
  McpBindingIssueDto,
  McpServerSettingsDto,
} from '@/services/platform/mcpBindingsApi';
import {
  McpBindingCreatePanel,
  McpBindingEditorPanel,
} from './McpBindingConfigPanel';
import {
  extractLoopbackEndpointLabel,
  formatMcpApiError,
} from './mcpPayload';

const { Text } = Typography;

export interface McpSharePanelProps {
  workspaceId: string;
  workspaceName?: string;
  initialAgentId?: string;
  /** Session-only in-memory secrets keyed by agentId; owned by the modal so closing clears them. */
  sessionTokens: Record<string, string>;
  onTokenCaptured: (agentId: string, tokenOnce: string) => void;
  onTokenCleared: (agentId: string) => void;
}

export const McpSharePanel: React.FC<McpSharePanelProps> = ({
  workspaceId,
  workspaceName,
  initialAgentId,
  sessionTokens,
  onTokenCaptured,
  onTokenCleared,
}) => {
  const [bindings, setBindings] = useState<ExternalAgentBindingDto[]>([]);
  const [loadingList, setLoadingList] = useState(true);
  const [listError, setListError] = useState('');
  const [selectedId, setSelectedId] = useState<string | null>(
    initialAgentId ?? null,
  );
  const [creating, setCreating] = useState(false);
  const [connectionsById, setConnectionsById] = useState<
    Record<string, McpBindingConnectionDto>
  >({});
  const [loadingConnection, setLoadingConnection] = useState(false);
  const [serverSettings, setServerSettings] =
    useState<McpServerSettingsDto | null>(null);
  const [portDraft, setPortDraft] = useState<number | null>(null);
  const [savingPort, setSavingPort] = useState(false);
  const [portError, setPortError] = useState('');
  const [connectionTick, setConnectionTick] = useState(0);

  const loadServerSettings = useCallback(async () => {
    try {
      const settings = await getMcpServerSettings(workspaceId);
      setServerSettings(settings);
      setPortDraft(settings.port);
    } catch {
      // Endpoint settings are optional for the panel; hide the row when unavailable.
    }
  }, [workspaceId]);

  useEffect(() => {
    void loadServerSettings();
  }, [loadServerSettings]);

  const handleSavePort = async () => {
    if (portDraft == null || !Number.isInteger(portDraft)) return;
    setSavingPort(true);
    setPortError('');
    try {
      const updated = await updateMcpServerPort(workspaceId, portDraft);
      setServerSettings(updated);
      setPortDraft(updated.port);
      message.success(`监听端口已改为 ${updated.port}`);
      setConnectionsById({});
      setConnectionTick((tick) => tick + 1);
    } catch (e) {
      setPortError(
        formatMcpApiError(e, '修改监听端口失败，请检查端口是否合法或已被占用。'),
      );
    } finally {
      setSavingPort(false);
    }
  };

  const loadList = useCallback(async () => {
    setLoadingList(true);
    setListError('');
    try {
      const items = await listMcpBindings(workspaceId);
      const list = Array.isArray(items) ? items : [];
      setBindings(list);
      setSelectedId((prev) => {
        if (prev && list.some((b) => b.agentId === prev)) return prev;
        if (initialAgentId && list.some((b) => b.agentId === initialAgentId)) {
          return initialAgentId;
        }
        return list[0]?.agentId ?? null;
      });
    } catch (e) {
      setListError(formatMcpApiError(e, '无法加载本机 MCP 绑定列表，请重试。'));
    } finally {
      setLoadingList(false);
    }
  }, [workspaceId, initialAgentId]);

  useEffect(() => {
    setSelectedId(initialAgentId ?? null);
    setConnectionsById({});
    setCreating(false);
    void loadList();
  }, [loadList, initialAgentId]);

  useEffect(() => {
    if (!selectedId || creating) return;
    let active = true;
    setLoadingConnection(true);
    getMcpBindingConnection(workspaceId, selectedId)
      .then((conn) => {
        if (!active) return;
        setConnectionsById((prev) => ({ ...prev, [selectedId]: conn }));
      })
      .catch(() => {
        // Endpoint detail failure falls back gracefully in McpConnectionOutputCard
      })
      .finally(() => {
        if (active) setLoadingConnection(false);
      });
    return () => {
      active = false;
    };
  }, [workspaceId, selectedId, creating, connectionTick]);

  const activeBinding =
    bindings.find((b) => b.agentId === selectedId) ?? null;
  const activeConnection = activeBinding
    ? connectionsById[activeBinding.agentId] ?? null
    : null;
  const endpointLabel = extractLoopbackEndpointLabel(activeConnection?.url);

  const handleCreated = (issue: McpBindingIssueDto) => {
    setBindings((prev) => [issue.binding, ...prev.filter((b) => b.agentId !== issue.binding.agentId)]);
    setConnectionsById((prev) => ({
      ...prev,
      [issue.binding.agentId]: issue.connection,
    }));
    onTokenCaptured(issue.binding.agentId, issue.tokenOnce);
    setSelectedId(issue.binding.agentId);
    setCreating(false);
  };

  const handleBindingChange = (updated: ExternalAgentBindingDto) => {
    setBindings((prev) =>
      prev.map((item) => (item.agentId === updated.agentId ? updated : item)),
    );
  };

  const handleSecretIssued = (issue: McpBindingIssueDto) => {
    setBindings((prev) =>
      prev.map((item) =>
        item.agentId === issue.binding.agentId ? issue.binding : item,
      ),
    );
    setConnectionsById((prev) => ({
      ...prev,
      [issue.binding.agentId]: issue.connection,
    }));
    onTokenCaptured(issue.binding.agentId, issue.tokenOnce);
  };

  const handleSecretRevoked = (revoked: ExternalAgentBindingDto) => {
    setBindings((prev) =>
      prev.map((item) => (item.agentId === revoked.agentId ? revoked : item)),
    );
    onTokenCleared(revoked.agentId);
  };

  const handleBindingDeleted = (agentId: string) => {
    onTokenCleared(agentId);
    setConnectionsById((prev) => {
      const next = { ...prev };
      delete next[agentId];
      return next;
    });
    const remaining = bindings.filter((item) => item.agentId !== agentId);
    setBindings(remaining);
    setSelectedId((current) =>
      current === agentId ? (remaining[0]?.agentId ?? null) : current,
    );
  };

  return (
    <Space direction="vertical" size={14} style={{ width: '100%' }}>
      {/* 顶部概览 */}
      <div className="qs-card qs-card-muted">
        <div className="qs-card-header" style={{ marginBottom: 4 }}>
          <div>
            <div className="qs-card-title">
              <ApiOutlined style={{ marginRight: 6 }} />
              MCP 共享 · 本机外部接入
            </div>
            <div className="qs-card-desc">
              仅监听本机回环地址，勾选权限后即可一键复制带密钥的接入提示词或配置片段，让外部平台智能体加入当前工作区。
            </div>
            {serverSettings && (
              <div
                style={{
                  display: 'flex',
                  alignItems: 'center',
                  gap: 8,
                  flexWrap: 'wrap',
                  marginTop: 8,
                }}
              >
                <Text type="secondary" style={{ fontSize: 12 }}>
                  监听端口
                </Text>
                <InputNumber
                  size="small"
                  min={1}
                  max={65535}
                  precision={0}
                  value={portDraft}
                  onChange={(v) =>
                    setPortDraft(typeof v === 'number' ? v : null)
                  }
                  style={{ width: 100 }}
                  aria-label="MCP 监听端口"
                />
                <Button
                  size="small"
                  loading={savingPort}
                  disabled={
                    portDraft == null ||
                    !Number.isInteger(portDraft) ||
                    portDraft < 1 ||
                    portDraft > 65535 ||
                    portDraft === serverSettings.port
                  }
                  onClick={() => void handleSavePort()}
                >
                  保存端口
                </Button>
                <Text type="secondary" style={{ fontSize: 12 }}>
                  {serverSettings.portFromConfigFile
                    ? `当前已固定为 ${serverSettings.port}`
                    : `默认固定 ${serverSettings.defaultPort}`}
                  {serverSettings.listening && serverSettings.activePort
                    ? `（实际监听 ${serverSettings.activePort}）`
                    : '（当前未监听）'}
                  ，修改后立即重新监听并写入配置。
                </Text>
              </div>
            )}
            {portError && (
              <Alert
                type="error"
                showIcon
                style={{ marginTop: 8 }}
                message="修改监听端口失败"
                description={portError}
              />
            )}
          </div>
          <Space size={6} wrap>
            {activeConnection && (
              <Tag color={activeConnection.listening ? 'success' : 'warning'}>
                {activeConnection.listening && endpointLabel
                  ? `监听中 · ${endpointLabel}`
                  : '未监听'}
              </Tag>
            )}
            <Button
              size="small"
              icon={<ReloadOutlined />}
              loading={loadingList}
              onClick={() => void loadList()}
            >
              刷新
            </Button>
            <Button
              size="small"
              type="primary"
              icon={<PlusOutlined />}
              onClick={() => setCreating(true)}
            >
              新建外部接入
            </Button>
          </Space>
        </div>
      </div>

      {listError && (
        <Alert
          type="error"
          showIcon
          message="读取外部接入列表失败"
          description={listError}
          action={
            <Button size="small" onClick={() => void loadList()}>
              重试
            </Button>
          }
        />
      )}

      {loadingList ? (
        <div style={{ textAlign: 'center', padding: '40px 0' }}>
          <Spin />
          <div style={{ marginTop: 8, fontSize: 12, color: 'var(--pudding-chat-text-muted, #64748b)' }}>
            正在读取本机 MCP 绑定…
          </div>
        </div>
      ) : creating ? (
        <McpBindingCreatePanel
          workspaceId={workspaceId}
          workspaceName={workspaceName}
          showOutputAfterCreate={false}
          onCancel={() => setCreating(false)}
          onCreated={handleCreated}
        />
      ) : bindings.length === 0 ? (
        <div className="qs-card" style={{ padding: '28px 20px', textAlign: 'center' }}>
          <Empty
            image={Empty.PRESENTED_IMAGE_SIMPLE}
            description={
              <Space direction="vertical" size={4}>
                <Text strong>当前工作区还没有外部接入智能体</Text>
                <Text type="secondary" style={{ fontSize: 12 }}>
                  创建一个本机外部接入后，可将 WorkBuddy、Qwen、Claude Desktop、Cursor 等工具接入当前工作区共同协作。
                </Text>
              </Space>
            }
          >
            <Button
              type="primary"
              icon={<PlusOutlined />}
              onClick={() => setCreating(true)}
            >
              创建第一个外部接入
            </Button>
          </Empty>
        </div>
      ) : (
        <>
          {/* 绑定列表切换栏 */}
          <div className="qs-card">
            <div className="qs-card-header" style={{ marginBottom: 8 }}>
              <div className="qs-card-title">
                已创建的外部接入（{bindings.length}）
              </div>
              <Text type="secondary" style={{ fontSize: 12 }}>
                选择一条绑定查看权限、管理密钥或复制接入信息
              </Text>
            </div>
            <div className="qs-binding-list" role="tablist" aria-label="外部接入绑定列表">
              {bindings.map((item) => {
                const selected = item.agentId === selectedId;
                const badgeStatus = !item.tokenActive
                  ? 'error'
                  : item.enabled
                    ? 'success'
                    : 'default';
                return (
                  <button
                    key={item.agentId}
                    type="button"
                    role="tab"
                    aria-selected={selected}
                    className={`qs-binding-pill${selected ? ' qs-binding-pill-active' : ''}`}
                    onClick={() => setSelectedId(item.agentId)}
                  >
                    <Badge status={badgeStatus} />
                    <span>{item.displayName}</span>
                    {!item.tokenActive ? (
                      <Tag color="error" bordered={false} style={{ margin: 0 }}>
                        已吊销
                      </Tag>
                    ) : !item.enabled ? (
                      <Tag bordered={false} style={{ margin: 0 }}>
                        已停用
                      </Tag>
                    ) : null}
                  </button>
                );
              })}
            </div>
          </div>

          {/* 当前选中绑定详情 */}
          {activeBinding && (
            <Spin spinning={loadingConnection && !activeConnection}>
              <McpBindingEditorPanel
                workspaceId={workspaceId}
                workspaceName={workspaceName}
                binding={activeBinding}
                connection={activeConnection}
                tokenOnce={sessionTokens[activeBinding.agentId] ?? null}
                onBindingChange={handleBindingChange}
                onSecretIssued={handleSecretIssued}
                onSecretRevoked={handleSecretRevoked}
                onBindingDeleted={handleBindingDeleted}
              />
            </Spin>
          )}
        </>
      )}
    </Space>
  );
};

export default McpSharePanel;
