import {
  ApiOutlined,
  CheckCircleFilled,
  ExclamationCircleFilled,
  KeyOutlined,
  PlusOutlined,
  ReloadOutlined,
} from '@ant-design/icons';
import {
  Alert,
  App,
  Badge,
  Button,
  Empty,
  InputNumber,
  Select,
  Skeleton,
  Space,
  Tag,
  Typography,
  message as staticMessage,
} from 'antd';
import * as React from 'react';
import { useCallback, useEffect, useRef, useState } from 'react';
import {
  getMcpBindingConnection,
  getMcpServerSettings,
  listMcpBindings,
  updateMcpServerSettings,
} from '@/services/platform/mcpBindingsApi';
import type {
  ExternalAgentBindingDto,
  McpBindAddress,
  McpBindingConnectionDto,
  McpBindingIssueDto,
  McpServerSettingsDto,
} from '@/services/platform/mcpBindingsApi';
import {
  McpBindingCreatePanel,
  McpBindingEditorPanel,
} from './McpBindingConfigPanel';
import {
  MCP_PORT_MAX,
  MCP_PORT_MIN,
  extractLoopbackEndpointLabel,
  formatMcpApiError,
  isMcpPortFallback,
  validateMcpPortDraft,
} from './mcpPayload';
import './QuickSettingsModal.less';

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

function isAbortError(error: unknown): boolean {
  const err = error as { name?: string; code?: string } | null;
  return err?.name === 'AbortError' || err?.code === 'ERR_CANCELED';
}

export const McpSharePanel: React.FC<McpSharePanelProps> = (props) => (
  <WorkspaceMcpSharePanel key={props.workspaceId} {...props} />
);

const WorkspaceMcpSharePanel: React.FC<McpSharePanelProps> = ({
  workspaceId,
  workspaceName,
  initialAgentId,
  sessionTokens,
  onTokenCaptured,
  onTokenCleared,
}) => {
  const { message: appMessage } = App.useApp();
  const message =
    typeof appMessage?.success === 'function' ? appMessage : staticMessage;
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
  const connectionsRef = useRef<Record<string, McpBindingConnectionDto>>({});
  const [connectionErrorsById, setConnectionErrorsById] = useState<
    Record<string, string>
  >({});
  const [loadingConnection, setLoadingConnection] = useState(false);

  const [serverSettings, setServerSettings] =
    useState<McpServerSettingsDto | null>(null);
  const [serverSettingsError, setServerSettingsError] = useState<{
    forbidden: boolean;
    message: string;
  } | null>(null);
  const [addressDraft, setAddressDraft] = useState<McpBindAddress>('127.0.0.1');
  const [portDraft, setPortDraft] = useState<number | null>(null);
  const [portTouched, setPortTouched] = useState(false);
  const [savingSettings, setSavingSettings] = useState(false);
  const savingSettingsRef = useRef(false);
  const [settingsError, setSettingsError] = useState('');
  const [connectionTick, setConnectionTick] = useState(0);

  const listAbortRef = useRef<AbortController | null>(null);
  const settingsAbortRef = useRef<AbortController | null>(null);

  const loadServerSettings = useCallback(async (keepDraft = false) => {
    settingsAbortRef.current?.abort();
    const controller = new AbortController();
    settingsAbortRef.current = controller;
    setServerSettingsError(null);
    try {
      const settings = await getMcpServerSettings(workspaceId, {
        signal: controller.signal,
      });
      if (controller.signal.aborted || !settings) return;
      setServerSettings(settings);
      if (!keepDraft) {
        setAddressDraft(settings.bindAddress);
        setPortDraft(settings.port || settings.activePort || settings.defaultPort);
        setPortTouched(false);
        setSettingsError('');
      }
    } catch (e) {
      if (controller.signal.aborted || isAbortError(e)) return;
      setServerSettings(null);
      const error = e as { response?: { status?: number }; status?: number } | null;
      setServerSettingsError({
        forbidden: (error?.response?.status ?? error?.status) === 403,
        message: formatMcpApiError(e, '暂时无法读取 MCP 监听设置，请重试。'),
      });
    }
  }, [workspaceId]);

  useEffect(() => {
    void loadServerSettings();
    return () => {
      settingsAbortRef.current?.abort();
      savingSettingsRef.current = false;
    };
  }, [loadServerSettings]);

  const invalidateConnections = () => {
    connectionsRef.current = {};
    setConnectionsById({});
    setConnectionErrorsById({});
    setConnectionTick((tick) => tick + 1);
  };

  const serviceDisabled = serverSettings?.enabled === false;
  const allInterfaces = serverSettings?.activeBindAddress === '0.0.0.0';
  const openingNetwork = addressDraft === '0.0.0.0' && !allInterfaces;

  const portValidationError =
    portTouched || portDraft !== serverSettings?.port
      ? validateMcpPortDraft(portDraft)
      : null;

  const canSaveSettings = Boolean(
    serverSettings &&
      !savingSettings &&
      portDraft !== null &&
      !validateMcpPortDraft(portDraft) &&
      !serviceDisabled &&
      (!serverSettings.listening ||
        portDraft !== serverSettings.activePort ||
        addressDraft !== serverSettings.activeBindAddress),
  );

  const handleSaveSettings = async () => {
    setPortTouched(true);
    const validation = validateMcpPortDraft(portDraft);
    if (validation || portDraft === null) {
      setSettingsError('');
      return;
    }
    if (!canSaveSettings || savingSettingsRef.current) return;

    settingsAbortRef.current?.abort();
    savingSettingsRef.current = true;
    setSavingSettings(true);
    setSettingsError('');
    try {
      const updated = await updateMcpServerSettings(workspaceId, portDraft, addressDraft);
      if (!savingSettingsRef.current) return;
      setServerSettings(updated);
      setAddressDraft(updated.bindAddress);
      setPortDraft(updated.port);
      setPortTouched(false);
      message.success(`已开始监听 ${updated.activeBindAddress}:${updated.activePort}`);
    } catch (e) {
      if (!savingSettingsRef.current) return;
      setSettingsError(
        formatMcpApiError(e, '修改监听设置失败，请检查端口是否合法或已被占用。', {
          conflictFallback: `无法使用端口 ${portDraft}，请检查服务状态或换一个空闲端口重试。`,
        }),
      );
      // Rollback may itself have fallen back to another port. Keep the failed draft for retry.
      await loadServerSettings(true);
    } finally {
      if (savingSettingsRef.current) {
        invalidateConnections();
        savingSettingsRef.current = false;
        setSavingSettings(false);
      }
    }
  };

  const loadList = useCallback(async () => {
    listAbortRef.current?.abort();
    const controller = new AbortController();
    listAbortRef.current = controller;
    setLoadingList(true);
    setListError('');
    try {
      const items = await listMcpBindings(workspaceId, {
        signal: controller.signal,
      });
      if (controller.signal.aborted) return;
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
      if (controller.signal.aborted || isAbortError(e)) return;
      setListError(formatMcpApiError(e, '无法加载本机 MCP 绑定列表，请重试。'));
    } finally {
      if (!controller.signal.aborted) {
        setLoadingList(false);
      }
    }
  }, [workspaceId, initialAgentId]);

  useEffect(() => {
    setSelectedId(initialAgentId ?? null);
    connectionsRef.current = {};
    setConnectionsById({});
    setConnectionErrorsById({});
    setCreating(false);
    void loadList();
    return () => {
      listAbortRef.current?.abort();
    };
  }, [loadList, initialAgentId]);

  const handleRefreshAll = () => {
    invalidateConnections();
    void loadList();
    void loadServerSettings();
  };

  useEffect(() => {
    if (!selectedId || creating) return;
    // Use cached connection detail when switching back between bindings.
    if (connectionsRef.current[selectedId]) {
      setLoadingConnection(false);
      return;
    }

    const controller = new AbortController();
    setLoadingConnection(true);
    setConnectionErrorsById((prev) => {
      if (!(selectedId in prev)) return prev;
      const next = { ...prev };
      delete next[selectedId];
      return next;
    });

    getMcpBindingConnection(workspaceId, selectedId, {
      signal: controller.signal,
    })
      .then((conn) => {
        if (controller.signal.aborted) return;
        connectionsRef.current = {
          ...connectionsRef.current,
          [selectedId]: conn,
        };
        setConnectionsById((prev) => ({ ...prev, [selectedId]: conn }));
      })
      .catch((e) => {
        if (controller.signal.aborted || isAbortError(e)) return;
        setConnectionErrorsById((prev) => ({
          ...prev,
          [selectedId]: formatMcpApiError(
            e,
            '暂时无法读取该外部接入的端点信息，请重试。',
          ),
        }));
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoadingConnection(false);
      });

    return () => {
      controller.abort();
    };
  }, [workspaceId, selectedId, creating, connectionTick]);

  const handleRetryConnection = useCallback((agentId: string) => {
    const nextCache = { ...connectionsRef.current };
    delete nextCache[agentId];
    connectionsRef.current = nextCache;
    setConnectionsById(nextCache);
    setConnectionErrorsById((prev) => {
      const next = { ...prev };
      delete next[agentId];
      return next;
    });
    setConnectionTick((tick) => tick + 1);
  }, []);

  const activeBinding =
    bindings.find((b) => b.agentId === selectedId) ?? null;
  const activeConnection = activeBinding
    ? connectionsById[activeBinding.agentId] ?? null
    : null;
  const activeConnectionError = activeBinding
    ? connectionErrorsById[activeBinding.agentId] ?? null
    : null;

  const portFallback = isMcpPortFallback(serverSettings);
  const serviceListening = serverSettings
    ? serverSettings.listening
    : activeConnection
      ? activeConnection.listening
      : null;
  const endpointLabel = serverSettings?.activeBindAddress && serverSettings.activePort
    ? `${serverSettings.activeBindAddress}:${serverSettings.activePort}`
    : extractLoopbackEndpointLabel(activeConnection?.url);

  const handleCreated = (issue: McpBindingIssueDto) => {
    setBindings((prev) => [
      issue.binding,
      ...prev.filter((b) => b.agentId !== issue.binding.agentId),
    ]);
    connectionsRef.current = {
      ...connectionsRef.current,
      [issue.binding.agentId]: issue.connection,
    };
    setConnectionsById((prev) => ({
      ...prev,
      [issue.binding.agentId]: issue.connection,
    }));
    setConnectionErrorsById((prev) => {
      const next = { ...prev };
      delete next[issue.binding.agentId];
      return next;
    });
    onTokenCaptured(issue.binding.agentId, issue.tokenOnce);
    setSelectedId(issue.binding.agentId);
    setCreating(false);
  };

  const handleBindingChange = (updated: ExternalAgentBindingDto) => {
    setBindings((prev) =>
      prev.map((item) => (item.agentId === updated.agentId ? updated : item)),
    );
    const cached = connectionsRef.current[updated.agentId];
    if (cached) {
      const synced: McpBindingConnectionDto = {
        ...cached,
        displayName: updated.displayName,
        enabled: updated.enabled,
        allowedHubPermissions: updated.allowedHubPermissions,
        tokenActive: updated.tokenActive,
      };
      connectionsRef.current = {
        ...connectionsRef.current,
        [updated.agentId]: synced,
      };
      setConnectionsById((prev) => ({ ...prev, [updated.agentId]: synced }));
    }
  };

  const handleSecretIssued = (issue: McpBindingIssueDto) => {
    setBindings((prev) =>
      prev.map((item) =>
        item.agentId === issue.binding.agentId ? issue.binding : item,
      ),
    );
    connectionsRef.current = {
      ...connectionsRef.current,
      [issue.binding.agentId]: issue.connection,
    };
    setConnectionsById((prev) => ({
      ...prev,
      [issue.binding.agentId]: issue.connection,
    }));
    setConnectionErrorsById((prev) => {
      const next = { ...prev };
      delete next[issue.binding.agentId];
      return next;
    });
    onTokenCaptured(issue.binding.agentId, issue.tokenOnce);
  };

  const handleSecretRevoked = (revoked: ExternalAgentBindingDto) => {
    setBindings((prev) =>
      prev.map((item) => (item.agentId === revoked.agentId ? revoked : item)),
    );
    const cached = connectionsRef.current[revoked.agentId];
    if (cached) {
      const synced: McpBindingConnectionDto = {
        ...cached,
        tokenActive: false,
      };
      connectionsRef.current = {
        ...connectionsRef.current,
        [revoked.agentId]: synced,
      };
      setConnectionsById((prev) => ({ ...prev, [revoked.agentId]: synced }));
    }
    onTokenCleared(revoked.agentId);
  };

  const handleBindingDeleted = (agentId: string) => {
    onTokenCleared(agentId);
    const nextCache = { ...connectionsRef.current };
    delete nextCache[agentId];
    connectionsRef.current = nextCache;
    setConnectionsById(nextCache);
    setConnectionErrorsById((prev) => {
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

  const handleBindingTabKeyDown = (
    event: React.KeyboardEvent<HTMLButtonElement>,
    index: number,
  ) => {
    if (bindings.length <= 1) return;
    let nextIndex: number | null = null;
    if (event.key === 'ArrowRight' || event.key === 'ArrowDown') {
      nextIndex = (index + 1) % bindings.length;
    } else if (event.key === 'ArrowLeft' || event.key === 'ArrowUp') {
      nextIndex = (index - 1 + bindings.length) % bindings.length;
    } else if (event.key === 'Home') {
      nextIndex = 0;
    } else if (event.key === 'End') {
      nextIndex = bindings.length - 1;
    }
    if (nextIndex === null) return;
    event.preventDefault();
    const target = bindings[nextIndex];
    setSelectedId(target.agentId);
    const listEl = event.currentTarget.closest('[role="tablist"]');
    const targetBtn = listEl?.querySelector<HTMLButtonElement>(
      `button[data-binding-id="${target.agentId}"]`,
    );
    targetBtn?.focus();
  };

  if (serverSettingsError?.forbidden && listError && !loadingList) {
    return (
      <Alert
        type="warning"
        showIcon
        message="请在运行 Pudding 的电脑上管理 MCP 共享"
        description="请在桌面端打开「MCP 共享」，确认你有工作区管理权限且工作区未冻结。系统管理员可以在这里修改监听 IP 和端口。开放网卡后，管理设置仍仅限本机访问。"
        action={<Button size="small" onClick={handleRefreshAll}>重新检查</Button>}
      />
    );
  }

  return (
    <Space direction="vertical" size={14} style={{ width: '100%' }}>
      {/* 1. 首屏服务状态与端口配置 */}
      <div className="qs-card qs-card-muted">
        <div className="qs-card-header" style={{ marginBottom: 0 }}>
          <div className="qs-card-header-main">
            <div className="qs-card-title">
              <ApiOutlined />
              <span>MCP 共享 · 外部接入</span>
              {serviceListening !== null && (
                <Tag
                  color={
                    !serviceListening
                      ? 'error'
                      : portFallback
                        ? 'warning'
                        : 'success'
                  }
                  icon={
                    serviceListening && !portFallback ? (
                      <CheckCircleFilled />
                    ) : (
                      <ExclamationCircleFilled />
                    )
                  }
                  style={{ margin: 0 }}
                  data-testid="mcp-service-status"
                >
                  {!serviceListening
                    ? '未监听'
                    : portFallback && serverSettings?.activePort
                      ? `监听中 · 已回落至 ${endpointLabel}`
                      : endpointLabel
                        ? `监听中 · ${endpointLabel}`
                        : '监听中'}
                </Tag>
              )}
            </div>
            <div className="qs-card-desc">
              可让 WorkBuddy、Qwen、Claude Desktop、Cursor 等工具接入当前工作区。监听设置对所有工作区生效。
            </div>
          </div>

          <div className="qs-card-header-actions">
            <Button
              size="small"
              icon={<ReloadOutlined />}
              loading={loadingList}
              disabled={savingSettings}
              aria-label="刷新外部接入列表与服务状态"
              onClick={handleRefreshAll}
            >
              刷新
            </Button>
            <Button
              size="small"
              type="primary"
              icon={<PlusOutlined />}
              disabled={creating}
              onClick={() => setCreating(true)}
            >
              新建外部接入
            </Button>
          </div>
        </div>

        {/* 监听异常或端口回落显眼告警 */}
        {serverSettings && !serverSettings.listening && (
          <Alert
            type="error"
            showIcon
            style={{ marginTop: 10 }}
            message="本机 MCP 服务当前未监听"
            description="外部智能体暂时无法连接。请联系管理员启用并启动本机 MCP 服务，然后点击刷新。"
          />
        )}

        {serverSettings && portFallback && (
          <Alert
            type="warning"
            showIcon
            style={{ marginTop: 10 }}
            message={`固定端口 ${serverSettings.port} 被占用，已临时回落至 ${serverSettings.activePort}`}
            description="固定端口空闲后可直接点击「保存监听设置」切回，也可以改用其他空闲端口。"
          />
        )}

        {serverSettingsError && !serverSettings && (
          <Alert
            type="warning"
            showIcon
            style={{ marginTop: 10 }}
            message="暂时无法读取 MCP 监听设置"
            description={serverSettingsError.message}
            action={
              <Button size="small" onClick={() => void loadServerSettings()}>
                重试
              </Button>
            }
          />
        )}

        {serverSettings && (
          <div className="qs-port-row">
            <div className="qs-port-controls">
              <Text type="secondary" style={{ fontSize: 12 }}>
                监听 IP
              </Text>
              <Select<McpBindAddress>
                size="small"
                aria-label="MCP 监听 IP"
                style={{ width: 174 }}
                value={addressDraft}
                disabled={savingSettings || serviceDisabled}
                options={[
                  { value: '127.0.0.1', label: '127.0.0.1 · 仅本机' },
                  { value: '0.0.0.0', label: '0.0.0.0 · 所有网卡' },
                ]}
                onChange={(address) => {
                  setAddressDraft(address);
                  setSettingsError('');
                }}
              />
              <Text type="secondary" style={{ fontSize: 12 }}>
                监听端口
              </Text>
              <InputNumber
                size="small"
                min={MCP_PORT_MIN}
                max={MCP_PORT_MAX}
                value={portDraft}
                status={portValidationError ? 'error' : undefined}
                disabled={savingSettings || Boolean(serviceDisabled)}
                onChange={(v) => {
                  setPortTouched(true);
                  setSettingsError('');
                  setPortDraft(typeof v === 'number' ? v : null);
                }}
                onPressEnter={openingNetwork ? undefined : () => void handleSaveSettings()}
                style={{ width: 104 }}
                aria-label="MCP 监听端口"
                aria-invalid={Boolean(portValidationError)}
              />
              <Button
                size="small"
                type={canSaveSettings ? 'primary' : 'default'}
                loading={savingSettings}
                disabled={!canSaveSettings}
                onClick={() => void handleSaveSettings()}
              >
                {openingNetwork ? '保存并开放所有网卡' : '保存监听设置'}
              </Button>
            </div>
            <span className="qs-port-hint">
              {serverSettings.port === 0
                ? '系统自动分配端口'
                : serverSettings.portFromConfigFile
                  ? `已固定端口 ${serverSettings.port}`
                  : `默认固定 ${serverSettings.defaultPort}`}
              {serverSettings.listening && serverSettings.activePort
                ? ` · 实际监听 ${serverSettings.activePort}`
                : ' · 当前未监听'}
              。保存后立即生效，已连接的客户端需要重连。
            </span>
            {(openingNetwork || allInterfaces) && (
              <Alert
                type="warning"
                showIcon
                message={allInterfaces ? '所有 IPv4 网卡均可接收 MCP 请求' : '保存后，其他设备可通过所有 IPv4 网卡连接 MCP'}
                description={
                  <>
                    连接仍需密钥。HTTP 不加密，请仅在可信网络使用，并用防火墙限制来源。
                    {allInterfaces && '其他设备请把 MCP 配置中的 127.0.0.1 换成这台电脑的局域网 IP。'}
                  </>
                }
              />
            )}
            {portValidationError && (
              <div className="qs-port-validation" role="alert">
                {portValidationError}
              </div>
            )}
          </div>
        )}

        {settingsError && (
          <Alert
            type="error"
            showIcon
            closable
            onClose={() => setSettingsError('')}
            style={{ marginTop: 10 }}
            message="修改监听设置失败"
            description={settingsError}
          />
        )}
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
        <div
          className="qs-card"
          role="status"
          aria-busy="true"
          aria-label="正在加载外部接入列表"
        >
          <Skeleton active paragraph={{ rows: 4 }} />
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
        <div className="qs-card" style={{ padding: '26px 20px', textAlign: 'center' }}>
          <Empty
            image={Empty.PRESENTED_IMAGE_SIMPLE}
            description={
              <Space direction="vertical" size={4}>
                <Text strong>当前工作区还没有外部接入智能体</Text>
                <Text type="secondary" style={{ fontSize: 12 }}>
                  只需一步创建本机外部接入，即可让外部工具连接当前工作区一起查看任务、互发消息。
                </Text>
              </Space>
            }
          >
            <ol
              className="qs-empty-steps"
              aria-label="接入步骤说明"
              style={{ listStyle: 'none', padding: 0 }}
            >
              <li className="qs-empty-step">
                <span className="qs-empty-step-num">1</span>
                <span>起名字并选权限</span>
              </li>
              <li className="qs-empty-step">
                <span className="qs-empty-step-num">2</span>
                <span>复制提示词或配置</span>
              </li>
              <li className="qs-empty-step">
                <span className="qs-empty-step-num">3</span>
                <span>粘贴给外部工具开聊</span>
              </li>
            </ol>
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
          {/* 2. 连给谁：绑定列表切换栏 */}
          <div className="qs-card">
            <div className="qs-card-header" style={{ marginBottom: 8 }}>
              <div className="qs-card-title">
                已创建的外部接入（{bindings.length}）
              </div>
              <Text type="secondary" style={{ fontSize: 12 }}>
                点击或用方向键切换，查看接入配置、权限与密钥
              </Text>
            </div>
            <div
              className="qs-binding-list"
              role="tablist"
              aria-label="外部接入绑定列表"
            >
              {bindings.map((item, index) => {
                const selected = item.agentId === selectedId;
                const hasFreshToken = Boolean(
                  sessionTokens[item.agentId] && item.tokenActive,
                );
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
                    data-binding-id={item.agentId}
                    aria-selected={selected}
                    tabIndex={selected ? 0 : -1}
                    className={`qs-binding-pill${selected ? ' qs-binding-pill-active' : ''}`}
                    onClick={() => setSelectedId(item.agentId)}
                    onKeyDown={(e) => handleBindingTabKeyDown(e, index)}
                  >
                    <Badge status={badgeStatus} />
                    <span className="qs-binding-pill-name" title={item.displayName}>
                      {item.displayName}
                    </span>
                    {hasFreshToken && (
                      <Tag
                        color="blue"
                        icon={<KeyOutlined />}
                        bordered={false}
                        style={{ margin: 0, fontSize: 11 }}
                      >
                        新密钥
                      </Tag>
                    )}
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

          {/* 3. 当前选中绑定详情 */}
          {activeBinding && (
            <div
              role="tabpanel"
              aria-label={`${activeBinding.displayName} 接入详情`}
            >
              <McpBindingEditorPanel
                workspaceId={workspaceId}
                workspaceName={workspaceName}
                binding={activeBinding}
                connection={activeConnection}
                connectionLoading={loadingConnection && !activeConnection}
                connectionError={activeConnectionError}
                onRetryConnection={() =>
                  handleRetryConnection(activeBinding.agentId)
                }
                serverSettings={serverSettings}
                tokenOnce={sessionTokens[activeBinding.agentId] ?? null}
                onBindingChange={handleBindingChange}
                onSecretIssued={handleSecretIssued}
                onSecretRevoked={handleSecretRevoked}
                onBindingDeleted={handleBindingDeleted}
              />
            </div>
          )}
        </>
      )}
    </Space>
  );
};

export default McpSharePanel;
