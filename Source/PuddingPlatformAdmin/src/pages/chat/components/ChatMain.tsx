import { useViewportMode } from '@/hooks/useViewportMode';
import { errorContent } from '@/components/RecoveryMessage';
import { DeliveryCheck } from './DeliveryCheck';
import { plainText, recovery } from '@/taskPresentation';
// ── ChatMain：右侧主聊天区（Header + MessageList + InputArea）─
import { useSearchScope } from '@/components/GlobalSearch';
import {
  AppstoreOutlined,
  BugOutlined,
  CheckOutlined,
  FieldTimeOutlined,
  HistoryOutlined,
  MenuUnfoldOutlined,
  MoreOutlined,
  RobotOutlined,
  SoundOutlined,
} from '@ant-design/icons';
import { history } from '@umijs/max';
import { Alert, Button, Divider, Dropdown, Select, Tooltip } from 'antd';
import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useStudio } from '../studio/StudioContext';
import StudioHeader from '../studio/StudioHeader';
import { buildGlobalHelpMenuItem } from '@/components/GlobalActions';
import { decideSessionApproval, decideSessionPlan } from '@/services/platform/api';
import type {
  WorkspaceAgentDto,
  WorkspaceWithPermDto,
} from '@/services/platform/api';
import {
  getCurrentUserCacheKey,
  rememberWorkspaceVisit,
} from '@/utils/workspaceNavigation';
import type { AgentConversationView } from '../client/types';
import { useAutoReviewClassifier } from '../hooks/useAutoReviewClassifier';
import { useAutoTts } from '../hooks/useAutoTts';
import type {
  ChatInteractionQueueItem,
  ChatInteractionRuntimeEvent,
} from '../hooks/useChatState';
import { useGoal } from '../hooks/useGoal';
import { useCliQuota, isAgyDriver } from '../hooks/useCliQuota';
import { useInitialIdleReady } from '../hooks/useInitialIdleReady';
import { useNotificationSound } from '../hooks/useNotificationSound';
import { useProviderBalance } from '../hooks/useProviderBalance';
import { useServerLogLevel } from '../hooks/useServerLogLevel';
import { useTurnCompletionSignal } from '../hooks/useTurnCompletionSignal';
import type { ExecutionFlowProjection } from '../projections/executionFlowProjector';
import { useChatStyles } from '../styles';
import type {
  ChatTurn,
  ParentDelegationActivity,
  SubAgentCardMap,
} from '../types';
import type { PermissionMode } from '../types/chatStateTypes';
import { currencySymbolFor, resolveBillingAdapter } from '../utils/providerBilling';
import GoalBanner from './GoalBanner';
import FocusViewToggle from './FocusViewToggle';
import { composerActivity } from './composerActivity';
import { resolveConversationExecution } from '../client/conversationExecution';
import IntentConsole, { type ChatStatus } from './IntentConsole';
import MessageList from './MessageList';
import EmbeddedChatSurface from '../surface/EmbeddedChatSurface';
import CliQuotaIndicator from './CliQuotaIndicator';
import ProviderBalanceIndicator from './ProviderBalanceIndicator';
import type { TranscriptMode } from './TranscriptModeSwitch';

const loadCheckpointTimelinePanel = () =>
  import('./CheckpointTimelinePanel');
const TimelineFlow = process.env.NODE_ENV === 'test'
  ? require('../studio/FlowCard').default as typeof import('../studio/FlowCard').default
  : React.lazy(() => import('../studio/FlowCard'));
const WorkflowDock = process.env.NODE_ENV === 'test'
  ? require('../studio/WorkflowDock').default as typeof import('../studio/WorkflowDock').default
  : React.lazy(() => import('../studio/WorkflowDock'));
const loadDevPanel = () => import('./DevPanel');
const loadSubAgentActivityDock = () => import('./SubAgentActivityDock');
const loadSubAgentPoolModal = () =>
  import('./subagent-pool/SubAgentPoolPanel');
const AttentionMenuTrigger =
  process.env.NODE_ENV === 'test'
    ? (require('./AttentionMenuTrigger')
        .default as typeof import('./AttentionMenuTrigger').default)
    : React.lazy(() => import('./AttentionMenuTrigger'));
const PendingQuestionsDock =
  process.env.NODE_ENV === 'test'
    ? (require('./PendingQuestionsDock')
        .default as typeof import('./PendingQuestionsDock').default)
    : React.lazy(() => import('./PendingQuestionsDock'));

const CheckpointTimelinePanel =
  process.env.NODE_ENV === 'test'
    ? (require('./CheckpointTimelinePanel')
        .default as typeof import('./CheckpointTimelinePanel').default)
    : React.lazy(loadCheckpointTimelinePanel);

const DevPanel =
  process.env.NODE_ENV === 'test'
    ? (require('./DevPanel').default as typeof import('./DevPanel').default)
    : React.lazy(loadDevPanel);
const SubAgentActivityDock =
  process.env.NODE_ENV === 'test'
    ? (require('./SubAgentActivityDock')
        .default as typeof import('./SubAgentActivityDock').default)
    : React.lazy(loadSubAgentActivityDock);
const SubAgentPoolModal =
  process.env.NODE_ENV === 'test'
    ? (require('./subagent-pool/SubAgentPoolPanel')
        .default as typeof import('./subagent-pool/SubAgentPoolPanel').default)
    : React.lazy(loadSubAgentPoolModal);

import { useDevRuntimeEvents } from './useDevRuntimeEvents';

interface ChatMainProps {
  sidebarOpen: boolean;
  reconnectCount?: number;
  connectionState?: string;
  onExpandMessage?: (messageId: string) => void;
  onToggleSidebar: () => void;
  // workspace
  workspaces: WorkspaceWithPermDto[];
  workspaceId: string | undefined;
  isReadOnlyWorkspace?: boolean;
  workspaceLoading: boolean;
  wsOpts: { value: string; label: string; disabled: boolean }[];
  onWorkspaceChange: (v: string | undefined) => void;
  // agent
  agents: WorkspaceAgentDto[];
  /** 本轮待附加技能（chip）；发送时由 ChatPage 转为文本附加。 */
  pendingSkills?: { skillId: string; name: string }[];
  onPendingSkillsChange?: (skills: { skillId: string; name: string }[]) => void;
  reasoningEffort?: 'high' | 'max';
  onReasoningEffortChange?: (effort: 'high' | 'max') => void;
  agentId: string | undefined;
  agentLoading: boolean;
  agOpts: { value: string; label: React.ReactNode; disabled: boolean }[];
  selectedAgent: WorkspaceAgentDto | undefined;
  onAgentChange: (v: string | undefined) => void;
  // new workspace
  onCreateWorkspace: () => void;
  // session
  selectedSessionId: string | null;
  channelConversationTitle?: string;
  // chat
  turns: ChatTurn[];
  conversationView?: AgentConversationView | null;
  chatInteractionRuntimeEvents?: ChatInteractionRuntimeEvent[];
  subAgentCards: SubAgentCardMap;
  historyLoading: boolean;
  loadingMore: boolean;
  hasMoreMessages: boolean;
  error: string | null;
  onClearError: () => void;
  onLoadMore: () => void;
  // input
  inputValue: string;
  onInputChange: (v: string) => void;
  onKeyDown: (e: React.KeyboardEvent<HTMLTextAreaElement>) => void;
  loading: boolean;
  interactionQueue?: ChatInteractionQueueItem[];
  onUpdateQueuedInteraction?: (id: string, text: string) => void;
  onDeleteQueuedInteraction?: (id: string) => void;
  onSendQueuedInteractionNow?: (id: string) => Promise<void>;
  onSteerQueuedInteraction?: (id: string) => Promise<void>;
  /** P1#6：本地待发队列拖拽重排 */
  onReorderQueuedInteraction?: (fromId: string, toId: string) => void;
  /** P1#6：取消全部（中止当前请求 + 清空待发队列） */
  onStopAll?: () => void;
  onSend: (draft: string, metadata?: Record<string, string>) => void;
  onSendWithMetadata?: (
    content: string,
    metadata: Record<string, string>,
    imageParts?: {
      type: 'image';
      artifactId: string;
      detail?: 'original' | 'low' | 'high' | 'auto';
    }[],
  ) => Promise<void> | void;
  onStop: () => void;
  /** 运行中把当前草稿补充给正在执行的 Turn（Steering）；返回是否被受理。 */
  onSteerCurrent?: (text: string) => Promise<boolean> | boolean;
  onExport: () => void;
  disabled: boolean;
  // token
  tLimit: number;
  tUsed: number;
  tPct: number;
  // cache
  cacheHitTokens?: number;
  cacheMissTokens?: number;
  cacheHitRate?: number;
  /** 本 Turn 的后端耗时明细（`turn.completed` 帧携带）；未采集为 undefined。 */
  turnTimings?: import('@/services/platform/api').TurnTimings;
  /** 最近一次 usage（输入/输出 token 展示用）；未采集为 undefined。 */
  latestUsage?: import('@/services/platform/api').TokenUsageDto;
  /** 来自 useCompaction hook 的压缩状态文案 */
  compactionStatus?: string | null;
  /** CU-11 Phase 2: per-turn 投影选择器（灰度开启时按 turnId 取 canonical 投影）。 */
  getTurnProjection?: (turnId: string) => ExecutionFlowProjection | undefined;
  onTurnVisible?: (turnId: string) => void;
  onTurnInvisible?: (turnId: string) => void;
  // message rendering
  formatTime: (ts: number) => string;
  onDeleteTurn: (turnId: string) => void;
  onContextMenu: (
    e: React.MouseEvent,
    turnId: string,
    role: 'user' | 'assistant',
    content: string,
  ) => void;
  onRerunTurn: (turnId: string) => void;
  onPinTurn: (turnId: string) => void;
  // refs
  messageListRef: React.RefObject<HTMLDivElement | null>;
  listEndRef: React.RefObject<HTMLDivElement | null>;
  /** 当前登录用户信息 */
  currentUser?: { name?: string; userid?: string; avatar?: string; access?: string };
  viewportScrollIntent?: import('../viewport/types').ScrollIntent;
  onViewportScrollIntentHandled?: () => void;
  /** P1#4：权限模式（全局状态，经 ChatLayout 下传） */
  permissionMode?: PermissionMode;
  /** P1#4：权限模式变更回调 */
  onPermissionModeChange?: (mode: PermissionMode) => void;
  /** P2#7：Checkpoint 时间线 — 当前会话快照列表 */
  checkpoints?: import('../client/checkpointStore').ChatCheckpoint[];
  /** P2#7：Checkpoint 时间线面板开关 */
  checkpointTimelineOpen?: boolean;
  onToggleCheckpointTimeline?: () => void;
  /** P2#7：Restore / Fork / Delete / ClearAll 回调 */
  onRestoreCheckpoint?: (checkpointId: string) => void;
  onForkCheckpoint?: (checkpointId: string) => void;
  onDeleteCheckpoint?: (checkpointId: string) => void;
  onClearAllCheckpoints?: () => void;
  /** P2#7：当前还原中的快照 id（顶部提示条用） */
  restoredCheckpointId?: string | null;
  clearRestoredMarker?: () => void;
}

const DEV_MODE_KEY = 'pudding-dev-mode';

const ChatMain: React.FC<ChatMainProps> = ({
  reconnectCount = 0,
  connectionState,
  onExpandMessage,
  sidebarOpen,
  onToggleSidebar,
  workspaceId,
  isReadOnlyWorkspace = false,
  workspaceLoading,
  wsOpts,
  onWorkspaceChange,
  agentId,
  selectedAgent,
  onCreateWorkspace,
  selectedSessionId,
  channelConversationTitle,
  turns,
  conversationView,
  historyLoading,
  loadingMore,
  hasMoreMessages,
  error,
  onClearError,
  onLoadMore,
  inputValue,
  onInputChange,
  onKeyDown,
  loading,
  onSend,
  onSendWithMetadata,
  onStop,
  onSteerCurrent,
  onExport,
  disabled,
  interactionQueue = [],
  onUpdateQueuedInteraction,
  onDeleteQueuedInteraction,
  onSendQueuedInteractionNow,
  onSteerQueuedInteraction,
  onReorderQueuedInteraction,
  onStopAll,
  tLimit,
  tUsed,
  tPct,
  cacheHitTokens,
  cacheMissTokens,
  cacheHitRate,
  turnTimings,
  latestUsage,
  compactionStatus,
  formatTime,
  onDeleteTurn,
  onContextMenu,
  onRerunTurn,
  onPinTurn,
  messageListRef,
  getTurnProjection,
  onTurnVisible,
  onTurnInvisible,
  listEndRef,
  subAgentCards,
  agents,
  pendingSkills,
  onPendingSkillsChange,
  reasoningEffort,
  onReasoningEffortChange,
  currentUser,
  viewportScrollIntent,
  onViewportScrollIntentHandled,
  permissionMode = 'auto',
  onPermissionModeChange = () => undefined,
  checkpoints = [],
  checkpointTimelineOpen = false,
  onToggleCheckpointTimeline,
  onRestoreCheckpoint,
  onForkCheckpoint,
  onDeleteCheckpoint,
  onClearAllCheckpoints,
  restoredCheckpointId = null,
  clearRestoredMarker,
}) => {
  const { styles } = useChatStyles();
  const auxiliaryDataReady = useInitialIdleReady();
  // ── 主代理服务商余额徽标（多服务商计费展示适配器；非 DeepSeek 等未适配服务商不渲染）──
  const studio = useStudio();
  const mobile = useViewportMode() === 'mobile';
  const billingAdapter = resolveBillingAdapter(selectedAgent?.preferredProviderId);
  const isAgyAgent = isAgyDriver(selectedAgent?.cliDriver);
  const turnCompletionSignal = useTurnCompletionSignal(
    agentId,
    selectedSessionId,
    loading,
    turns,
  );
  const {
    balance: providerBalance,
    currency: providerBalanceCurrency,
    grantedBalance: providerBalanceGranted,
    toppedUpBalance: providerBalanceToppedUp,
    queriedAt: providerBalanceQueriedAt,
    errorText: providerBalanceError,
    loading: providerBalanceLoading,
    refresh: refreshProviderBalance,
  } = useProviderBalance(
    selectedAgent?.preferredProviderId,
    !!billingAdapter && auxiliaryDataReady,
    turnCompletionSignal,
  );
  const initialCliQuota =
    selectedAgent?.quota?.kind === 'cli_quota' && selectedAgent.quota.isAvailable
      ? selectedAgent.quota
      : undefined;
  const {
    groups: cliQuotaGroups,
    queriedAtUtc: cliQuotaQueriedAt,
    errorText: cliQuotaError,
    loading: cliQuotaLoading,
    refresh: refreshCliQuota,
  } = useCliQuota(
    isAgyAgent ? 'agy' : undefined,
    isAgyAgent && auxiliaryDataReady,
    {
      initialGroups: initialCliQuota?.groups,
      initialQueriedAtUtc: initialCliQuota?.queriedAtUtc,
      refreshSignal: turnCompletionSignal,
    },
  );
  // ── P2#9：Auto-review classifier 状态机（回退自动切手动）──
  const autoReview = useAutoReviewClassifier({
    enabled: permissionMode === 'auto',
    onFallbackToManual: () => {
      // 连续 block 3 次或累计 20 次 → 回退到最安全的可用档。
      // 两档权限模型（auto / full）已无「人工审批」档，原 'manual' 被移除；
      // 因此回退语义 = 撤销完全访问、回到自动审批。
      onPermissionModeChange('auto');
    },
  });
  // 权限模式变化时同步 classifier 启用状态（setEnabled 为稳定引用）
  React.useEffect(() => {
    autoReview.setEnabled(permissionMode === 'auto');
  }, [permissionMode, autoReview.setEnabled]);
  // 2026-09-22：设置 Popover（Sandbox 边界 + Auto-review 指示器）已移除。
  //  - Sandbox 那半是前端伪造事实（root/保护路径/网络档位均硬编码），且后端
  //    `SandboxExecutor` 只有工具能力策略，没有网络模式/可写根/保护路径这三个概念
  //    ⇒ 不存在"等端点就绪"的真数据来源，故整体删除而不是留占位。
  //  - 该 hook 的回退行为保留（连续拒绝达阈值即撤销完全访问），只是不再有 UI 面板；
  //    UI 侧唯一的写入点是 onApprovalDenied。
  const [devMode, setDevMode] = useState<boolean>(
    () => localStorage.getItem(DEV_MODE_KEY) === '1',
  );
  // 子代理窗口关闭即卸载，下次打开重新取数。
  const [checkDelivery, setCheckDelivery] = useState(false);
  const [subAgentPoolOpen, setSubAgentPoolOpen] = useState(false);
  /** P0#2：转录视图分级（normal | verbose | summary） */
  const [transcriptMode, setTranscriptMode] =
    useState<TranscriptMode>('normal');
  /** P2#8：Focus view 单行折叠模式 */
  const [focusView, setFocusView] = useState(false);
  // 服务端日志级别（Debug 按钮）：级别是**服务端**的全进程状态，界面必须显示当前值，
  // 否则用户会以为「我点过 Debug 了」却在日志里什么也看不到。
  const isSystemAdmin = currentUser?.access === 'admin';
  const serverLog = useServerLogLevel(isSystemAdmin);
  const rawEvents = useDevRuntimeEvents(devMode, turns);
  // A workspace list has no authority over the current agent or its draft.
  const surfaceSessionId = selectedSessionId ?? studio?.sessionId ?? null;
  useEffect(() => setCheckDelivery(false), [surfaceSessionId, agentId, workspaceId]);
  const [autoTtsEnabled, setAutoTtsEnabled] = useState<boolean>(true);
  const [subAgentInspectorOpen, setSubAgentInspectorOpen] = useState(false);
  const [selectedSubAgentRunId, setSelectedSubAgentRunId] = useState<
    string | null
  >(null);

  const handleOpenSubAgentInspector = useCallback((runId?: string) => {
    setSelectedSubAgentRunId(runId ?? null);
    setSubAgentInspectorOpen(true);
  }, []);

  // inputValue 存 ref：回调身份稳定（否则每次按键 lift 都重建 → MessageList 的
  // React.memo 被击穿，整条消息流随打字重渲染——输入框卡顿的放大器）。
  const inputValueRef = useRef(inputValue);
  inputValueRef.current = inputValue;
  const handlePinnedQuote = useCallback(
    (quoteText: string) => {
      const current = inputValueRef.current;
      onInputChange(current ? `${current}\n${quoteText}` : quoteText);
    },
    [onInputChange],
  );
  const openSearch = useSearchScope({
    workspaceId: workspaceId ?? '',
    agentId,
    agents,
    tasks: studio?.tasks,
    openTask: studio ? (task) => studio.open('details', task) : undefined,
    onPin: studio?.openSide,
    quote: isReadOnlyWorkspace || channelConversationTitle ? undefined : handlePinnedQuote,
  });
  const activeSubAgentCards = React.useMemo(
    () =>
      Object.values(subAgentCards ?? {}).filter(
        (card) => card.status === 'running' || card.status === 'spawning',
      ),
    [subAgentCards],
  );
    const subAgentCount = activeSubAgentCards.length;
  // 571fb2fa：等待卡片仅聚合「同步委派」（invocationMode !== 'async'）；
  // 异步/后台子代理只在右侧托盘坞呈现，不进入主消息等待卡片。
  // 归属校验：缺 parentTurnId 的 sync 卡不聚合（宁缺勿滥）——与 MessageList
  // 的「缺 parentTurnId 不绑」一致，防止无法精确归属的委派状态串台。
  const syncSubAgentCards = React.useMemo(
    () =>
      activeSubAgentCards.filter(
        (card) =>
          card.invocationMode !== 'async' && Boolean(card.parentTurnId),
      ),
    [activeSubAgentCards],
  );
  const parentDelegationActivity = React.useMemo<
    ParentDelegationActivity | undefined
  >(() => {
    if (syncSubAgentCards.length === 0) return undefined;
    const latest = [...syncSubAgentCards].sort(
      (left, right) =>
        (right.lastActivityAt ?? right.spawnedAt) -
        (left.lastActivityAt ?? left.spawnedAt),
    )[0];
    const label =
      latest.role ||
      (latest.originToolId && latest.originToolId !== 'spawn_sub_agent'
        ? latest.originToolId
        : undefined);
    return {
      activeCount: syncSubAgentCards.length,
      label,
      turnId: latest.parentTurnId,
      startedAt: Math.min(...syncSubAgentCards.map((card) => card.spawnedAt)),
      updatedAt: Math.max(
        ...syncSubAgentCards.map(
          (card) => card.lastActivityAt ?? card.spawnedAt,
        ),
      ),
    };
  }, [syncSubAgentCards]);
  const hasSubAgentActivity = React.useMemo(
    () => Object.keys(subAgentCards ?? {}).length > 0,
    [subAgentCards],
  );
  const latestAssistantText = React.useMemo(() => {
    for (let index = turns.length - 1; index >= 0; index -= 1) {
      const answer = turns[index]?.assistant.answerMarkdown?.trim();
      if (answer) return answer;
    }
    return '';
  }, [turns]);

  // ── 自动 TTS ──
  const autoTtsMessages = useMemo(
    () =>
      turns.map((t) => ({
        id: t.turnId,
        role: 'assistant' as const,
        content: t.assistant.answerMarkdown,
        voice: t.assistant.voice,
      })),
    [turns],
  );
  useAutoTts(autoTtsMessages, autoTtsEnabled);
  useNotificationSound(turns, true, {
    workspaceId,
    sessionId: surfaceSessionId,
  });

  const execution = resolveConversationExecution(
    conversationView, workspaceId, agentId, surfaceSessionId,
  );
  const activeView = execution?.running ? conversationView : undefined;
  const activity = useMemo(
    () => loading ? composerActivity(turns, activeView) : undefined,
    [loading, turns, activeView],
  );

  /** 根据当前 turns 和 loading 推导 Agent Console 状态文案 */
  const chatStatus: ChatStatus = React.useMemo(() => {
    if (!loading && turns.length === 0) return 'idle';
    // 用户正在输入内容但未发送
    if (!loading && inputValue.trim().length > 0) return 'composing';
    const lastTurn = turns[turns.length - 1];
    if (loading) {
      // loading 但无 turn：初始化 / 历史加载中
      if (!lastTurn) return 'initializing';
      const st = lastTurn.assistant.status;
      if (st === 'thinking') return 'thinking';
      if (st === 'executing') return 'tool_executing';
      return 'streaming';
    }
    // 非 loading 状态，检查最后一轮结果
    const st = lastTurn?.assistant.status;
    if (st === 'error' || st === 'cancelled') return 'error';
    return 'completed';
  }, [loading, turns, inputValue]);

  const dropdownRender = useCallback(
    (menu: React.ReactNode) => (
      <div className="pudding-chat-select-popup-container">
        {menu}
        <Divider style={{ margin: '4px 0' }} />
        <Button type="link" block size="small" onClick={onCreateWorkspace}>
          + 新建工作区
        </Button>
      </div>
    ),
    [onCreateWorkspace],
  );

  useEffect(() => {
    localStorage.setItem(DEV_MODE_KEY, devMode ? '1' : '0');
  }, [devMode]);

  useEffect(() => {
    if (!workspaceId) return;
    rememberWorkspaceVisit({
      userId: getCurrentUserCacheKey(currentUser),
      workspaceId,
      agentId,
    });
  }, [agentId, currentUser, workspaceId]);

  // ADR-074 G1：Goal 持久控制面状态条（服务端投影；无 Goal 时渲染 null）
  const goalState = useGoal({
    workspaceId,
    conversationId: selectedSessionId ?? undefined,
    agentId,
    enabled: auxiliaryDataReady,
  });

  return (
    <main
      className={`${styles.mainArea} ${styles.workbenchShell}`}
      aria-label="智能体工作台"
    >
      <div className={styles.workbenchCenter}>
        {reconnectCount > 0 && (
          <Alert
            type="warning"
            banner
            showIcon={false}
            message={`连接中断，正在重连（第 ${reconnectCount} 次）...`}
            style={{ marginBottom: 0, borderRadius: 0 }}
          />
        )}
        {/* IMG03：帮助是低频项，并入下面的「更多」，顶部不再单留一个问号图标 */}
        <StudioHeader studio={studio}
          leading={
            !sidebarOpen ? (
              <Button
                type="text"
                size="small"
                icon={<MenuUnfoldOutlined />}
                onClick={onToggleSidebar}
                aria-label="展开会话列表"
              />
            ) : undefined
          }
          workspace={
              <Select
                aria-label="切换工作区"
                className={styles.headerSelect}
                size="small"
                variant="borderless"
                value={workspaceId}
                loading={workspaceLoading}
                options={wsOpts}
                onChange={onWorkspaceChange}
                placeholder="工作区"
                popupMatchSelectWidth={false}
                popupRender={dropdownRender}
                classNames={{ popup: { root: styles.headerSelectPopup } }}
              />}
          board={
              <Button
                type="text"
                size="small"
                icon={<AppstoreOutlined />}
                className={styles.taskBoardButton}
                disabled={!workspaceId}
                aria-label="任务看板"
                onClick={() => {
                  if (workspaceId) {
                    history.push(
                      `/workflows?workspace=${encodeURIComponent(workspaceId)}`,
                    );
                  }
                }}
              >
                Workflow 工作台
              </Button>}
          team={
              <Button
                type="text"
                size="small"
                icon={<RobotOutlined />}
                className={styles.taskBoardButton}
                aria-label="子智能体"
                onMouseEnter={() => void loadSubAgentPoolModal()}
                onFocus={() => void loadSubAgentPoolModal()}
                onClick={() => setSubAgentPoolOpen(true)}
              >
                子智能体
              </Button>}
          goal={
              <GoalBanner
                goal={goalState.goal}
                commandRunning={goalState.commandRunning}
                onCommand={goalState.runCommand}
              />}
          focus={<FocusViewToggle value={focusView} onChange={setFocusView} />}
          historySearch={<Tooltip title="搜索历史消息">
                <Button
                  type="text"
                  size="small"
                  icon={<HistoryOutlined />}
                  aria-label="搜索历史消息"
                  onClick={() => openSearch('history')}
                />
              </Tooltip>}
          checkpoint={<Tooltip title="Checkpoint 时间线">
                <Button
                  type="text"
                  size="small"
                  icon={<FieldTimeOutlined />}
                  aria-label="Checkpoint 时间线"
                  onMouseEnter={() => void loadCheckpointTimelinePanel()}
                  onFocus={() => void loadCheckpointTimelinePanel()}
                  onClick={onToggleCheckpointTimeline}
                  className={checkpointTimelineOpen ? styles.devModeActive : ''}
                />
              </Tooltip>}
          attention={
              <React.Suspense fallback={null}>
                <AttentionMenuTrigger
                  workspaceId={workspaceId}
                  sessionId={surfaceSessionId}
                  enabled={auxiliaryDataReady}
                />
              </React.Suspense>}
          more={
              <Tooltip
                title={!isSystemAdmin ? '更多选项' : `更多：自动朗读（${
                  autoTtsEnabled ? '已开启' : '已关闭'
                }）、开发者模式（${devMode ? '已开启' : '已关闭'}）、服务端日志（${
                  serverLog.isVerbose ? 'Debug' : serverLog.level
                }）${serverLog.error ? `，上次失败：${plainText(serverLog.error)}` : ''}、帮助`}
              >
                <Dropdown
                  trigger={['click']}
                  menu={{
                    items: [
                      ...(agentId && workspaceId && surfaceSessionId ? [{
                        key: 'delivery-check', label: '检查未送达消息', onClick: () => setCheckDelivery(true),
                      }] : []),
                      ...(studio && mobile ? [
                        { key: 'focus', label: focusView ? '退出专注模式' : '专注模式', onClick: () => setFocusView(!focusView) },
                        { key: 'team', label: '子智能体', icon: <RobotOutlined />, onClick: () => setSubAgentPoolOpen(true) },
                      ] : []),
                      ...(studio ? [
                        { key: 'history', label: '搜索历史消息', icon: <HistoryOutlined/>, onClick: () => openSearch('history') },
                        { key: 'snapshot', label: checkpointTimelineOpen ? '关闭会话快照' : '会话快照', icon: <FieldTimeOutlined/>, onClick: onToggleCheckpointTimeline },
                        { key: 'export', label: '导出对话', onClick: onExport },
                        { type: 'divider' as const },
                      ] : []),
                      {
                        key: 'auto-tts',
                        icon: autoTtsEnabled ? (
                          <CheckOutlined />
                        ) : (
                          <SoundOutlined />
                        ),
                        label: autoTtsEnabled
                          ? '自动朗读（已开启）'
                          : '自动朗读（已关闭）',
                        onClick: () => setAutoTtsEnabled(!autoTtsEnabled),
                      },
                      {
                        key: 'dev-mode',
                        icon: devMode ? <CheckOutlined /> : <BugOutlined />,
                        label: devMode
                          ? '开发者模式（已开启）'
                          : '开发者模式（已关闭）',
                        onClick: () => setDevMode(!devMode),
                      },
                      // 服务端日志开关：切到 Debug 才能看到详细链路日志（常驻进程无需重启）。
                      // 失败时**不乐观更新**（后端先落盘后生效），标签保持服务端返回的事实。
                      ...(isSystemAdmin ? [{
                        key: 'server-log-level',
                        disabled: serverLog.busy,
                        icon: serverLog.isVerbose ? (
                          <CheckOutlined />
                        ) : (
                          <BugOutlined />
                        ),
                        label: serverLog.isVerbose
                          ? `服务端日志（Debug：${serverLog.level}）`
                          : `服务端日志（${serverLog.level}）`,
                        onClick: () => void serverLog.toggle(),
                      }] : []),
                      { type: 'divider' as const },
                      // 帮助项由共享组件提供，与内联问号图标共用同一 URL 真源
                      buildGlobalHelpMenuItem(),
                    ],
                  }}
                >
                  <Button
                    type="text"
                    size="small"
                    icon={<MoreOutlined rotate={90}/>}
                    aria-label="更多操作"
                    className={devMode ? styles.devModeActive : ''}
                  />
                </Dropdown>
              </Tooltip>
          }
        />

        <div className={styles.chatBody}>
          <div
            className={devMode ? styles.chatBodyWithDev : styles.chatBodyMain}
          >
            <div className={styles.chatBodyMain}>
              <div className={styles.chatInteractionShell}>
                <div className={styles.chatConversationColumn}>
                  <EmbeddedChatSurface
                    variant="full"
                    label="主聊天"
                    connectionState={connectionState}
                    writable={!channelConversationTitle && !isReadOnlyWorkspace}
                    header={
                      channelConversationTitle && (
                        <section
                          aria-label="渠道会话信息"
                          style={{
                            padding: '12px 24px',
                            borderBottom:
                              '1px solid var(--border-color, #e8e8e8)',
                          }}
                        >
                          <div
                            style={{
                              fontSize: 14,
                              fontWeight: 600,
                              overflow: 'hidden',
                              textOverflow: 'ellipsis',
                              whiteSpace: 'nowrap',
                            }}
                            title={channelConversationTitle}
                          >
                            {channelConversationTitle}
                          </div>
                          <div
                            style={{
                              marginTop: 4,
                              fontSize: 12,
                              color: 'var(--text-secondary)',
                            }}
                          >
                            同步消息与工具执行结果{loading ? ' · 正在回复' : ''}
                          </div>
                        </section>
                      )
                    }
                    timeline={
                      <section
                        className={styles.timelineRegion}
                        aria-label="会话时间线"
                      >
                        <MessageList
                          workflows={studio?.runs}
                          renderWorkflow={(id, compact) => {
                            const run = studio?.runs.find(
                              (r) => r.runId === id,
                            );
                            return studio && run ? (
                              <React.Suspense fallback={null}>
                                <TimelineFlow
                                  run={run}
                                  studio={studio}
                                  compact={compact}
                                />
                              </React.Suspense>
                            ) : null;
                          }}
                          turns={turns}
                          onExpandMessage={onExpandMessage}
                          conversationView={conversationView}
                          sessionId={surfaceSessionId}
                          channelProcessDetails={Boolean(
                            channelConversationTitle,
                          )}
                          workspaceId={workspaceId}
                          agentId={agentId}
                          selectedAgent={selectedAgent}
                          error={error}
                          historyLoading={historyLoading}
                          loadingMore={loadingMore}
                          hasMoreMessages={hasMoreMessages}
                          onClearError={onClearError}
                          onSuggestionClick={handlePinnedQuote}
                          onLoadMore={onLoadMore}
                          formatTime={formatTime}
                          onDeleteTurn={onDeleteTurn}
                          onContextMenu={onContextMenu}
                          onRerunTurn={onRerunTurn}
                          onPinTurn={onPinTurn}
                          getTurnProjection={getTurnProjection}
                          onTurnVisible={onTurnVisible}
                          onTurnInvisible={onTurnInvisible}
                          onPinnedQuote={handlePinnedQuote}
                          messageListRef={messageListRef}
                          listEndRef={listEndRef}
                          currentUser={
                            channelConversationTitle
                              ? { name: '渠道成员' }
                              : currentUser
                          }
                          viewportScrollIntent={viewportScrollIntent}
                          onViewportScrollIntentHandled={
                            onViewportScrollIntentHandled
                          }
                          parentDelegationActivity={parentDelegationActivity}
                          transcriptMode={transcriptMode}
                          onTranscriptModeChange={setTranscriptMode}
                          focusView={focusView}
                          onFocusViewChange={setFocusView}
                          onDecideApproval={
                            channelConversationTitle || isReadOnlyWorkspace
                              ? undefined
                              : async (request) => {
                                  const id = surfaceSessionId;
                                  if (!id) throw new Error('Missing session');
                                  await decideSessionApproval(id, request);
                                }
                          }
                          onDecidePlan={
                            channelConversationTitle || isReadOnlyWorkspace
                              ? undefined
                              : async (request) => {
                                  const id = surfaceSessionId;
                                  if (!id) return;
                                  try {
                                    await decideSessionPlan(id, request);
                                  } catch (error) {
                                    console.error(
                                      '[Pudding Chat] plan decision failed',
                                      {
                                        planId: request.planId,
                                        decision: request.decision,
                                        error,
                                      },
                                    );
                                  }
                                }
                          }
                          onApprovalDenied={(card) =>
                            autoReview.denyFromApproval(card)
                          }
                        />
                      </section>
                    }
                    composerExtra={
                      <>
                        {isAgyAgent && cliQuotaError && recovery(cliQuotaError) && (
                          <Alert type="warning" showIcon message={errorContent(cliQuotaError, undefined, { refresh: refreshCliQuota })} />
                        )}
                        {billingAdapter && providerBalanceError && recovery(providerBalanceError) && (
                          <Alert type="warning" showIcon message={errorContent(providerBalanceError)} />
                        )}
                        {studio?.active && (
                          <React.Suspense fallback={null}>
                            <WorkflowDock studio={studio} />
                          </React.Suspense>
                        )}
                        {!isReadOnlyWorkspace && !channelConversationTitle && (
                          <React.Suspense fallback={null}>
                            <PendingQuestionsDock
                              workspaceId={workspaceId}
                              sessionId={surfaceSessionId}
                              enabled={auxiliaryDataReady}
                            />
                          </React.Suspense>
                        )}
                      </>
                    }
                    readOnlyNotice={
                      <div
                        role="note"
                        data-testid={
                          isReadOnlyWorkspace
                            ? 'chat-readonly-notice'
                            : 'chat-channel-readonly-notice'
                        }
                        style={{
                          padding: '12px 24px',
                          textAlign: 'center',
                          fontSize: 12,
                          color: 'var(--text-secondary)',
                        }}
                      >
                        {isReadOnlyWorkspace
                          ? '你可以查看这个工作区的智能体和历史对话，但无法发送消息或修改设置。'
                          : '渠道会话 · 请在原渠道回复，消息与执行过程会同步到这里。'}
                      </div>
                    }
                    composer={
                      <IntentConsole
                        canViewSystemDiagnostics={isSystemAdmin}
                        inputValue={inputValue}
                        onInputChange={onInputChange}
                        onKeyDown={onKeyDown}
                        loading={loading}
                        interactionQueue={interactionQueue}
                        onUpdateQueuedInteraction={onUpdateQueuedInteraction}
                        onDeleteQueuedInteraction={onDeleteQueuedInteraction}
                        onSendQueuedInteractionNow={onSendQueuedInteractionNow}
                        onSteerQueuedInteraction={onSteerQueuedInteraction}
                        onReorderQueuedInteraction={onReorderQueuedInteraction}
                        onStopAll={onStopAll}
                        onSend={onSend}
                        onSendWithMetadata={onSendWithMetadata}
                        onStop={onStop}
                        onSteerCurrent={execution?.turnId === null ? undefined : onSteerCurrent}
                        onExport={onExport}
                        agents={agents}
                        pendingSkills={pendingSkills}
                        onPendingSkillsChange={onPendingSkillsChange}
                        reasoningEffort={reasoningEffort}
                        onReasoningEffortChange={onReasoningEffortChange}
                        onOpenDevDetails={() => setDevMode(true)}
                        disabled={disabled}
                        tLimit={tLimit}
                        tUsed={tUsed}
                        tPct={tPct}
                        status={chatStatus}
                        activity={activity}
                        sessionId={surfaceSessionId}
                        workspaceId={workspaceId}
                        cliDriver={
                          selectedAgent?.cliDriver ||
                          (selectedAgent?.cliInstallationId
                            ? 'auto'
                            : undefined)
                        }
                        cliModelId={selectedAgent?.cliModelId}
                        supportsImageInput={selectedAgent?.supportsImageInput}
                        dreamAgentId={agentId}
                        cacheHitTokens={cacheHitTokens}
                        cacheMissTokens={cacheMissTokens}
                        cacheHitRate={cacheHitRate}
                        balanceIndicator={
                          billingAdapter ? (
                            <button
                              type="button"
                              style={{
                                display: 'inline-flex',
                                alignItems: 'center',
                                padding: 0,
                                border: 0,
                                background: 'transparent',
                                color: 'inherit',
                                cursor: 'pointer',
                                flexShrink: 0,
                              }}
                              aria-label="查看并刷新服务商余额"
                              onClick={refreshProviderBalance}
                            >
                              <ProviderBalanceIndicator
                                provider={billingAdapter.displayName}
                                balance={providerBalance}
                                currency={currencySymbolFor(
                                  providerBalanceCurrency,
                                  billingAdapter,
                                )}
                                grantedBalance={providerBalanceGranted}
                                toppedUpBalance={providerBalanceToppedUp}
                                queriedAt={providerBalanceQueriedAt}
                                loading={providerBalanceLoading}
                                error={!!providerBalanceError}
                                detail={
                                  providerBalanceError
                                    ? '余额暂不可用，点击重试'
                                    : '点击刷新余额'
                                }
                              />
                            </button>
                          ) : isAgyAgent ? (
                            <button
                              type="button"
                              style={{
                                display: 'inline-flex',
                                alignItems: 'center',
                                padding: 0,
                                border: 0,
                                background: 'transparent',
                                color: 'inherit',
                                cursor: 'pointer',
                                flexShrink: 0,
                              }}
                              aria-label="查看并刷新反重力额度"
                              onClick={() => {
                                void refreshCliQuota(true);
                              }}
                            >
                              <CliQuotaIndicator
                                groups={cliQuotaGroups}
                                queriedAtUtc={cliQuotaQueriedAt}
                                loading={cliQuotaLoading}
                                error={!!cliQuotaError}
                                detail={
                                  cliQuotaError
                                    ? '额度暂不可用，点击重试'
                                    : '点击刷新额度'
                                }
                              />
                            </button>
                          ) : undefined
                        }
                        turnTimings={turnTimings}
                        latestUsage={latestUsage}
                        compactionStatus={compactionStatus}
                        subAgentsRunning={subAgentCount}
                        onOpenSubAgentInspector={() =>
                          handleOpenSubAgentInspector()
                        }
                        latestAssistantText={latestAssistantText}
                        permissionMode={permissionMode}
                        onPermissionModeChange={onPermissionModeChange}
                      />
                    }
                  />
                </div>
                {(hasSubAgentActivity || subAgentInspectorOpen) && (
                  <React.Suspense fallback={null}>
                    <SubAgentActivityDock
                      sessionId={surfaceSessionId}
                      subAgentCards={subAgentCards}
                      inspectorOpen={subAgentInspectorOpen}
                      onInspectorOpenChange={setSubAgentInspectorOpen}
                      selectedRunId={selectedSubAgentRunId}
                      onSelectedRunIdChange={setSelectedSubAgentRunId}
                      reconnectCount={reconnectCount}
                    />
                  </React.Suspense>
                )}
              </div>
            </div>

            {devMode && (
              <React.Suspense fallback={null}>
                <DevPanel
                  workspaceId={workspaceId}
                  sessionId={surfaceSessionId}
                  rawEvents={rawEvents}
                  onRunBenchmarkPrompt={async (prompt, metadata) => {
                    onInputChange(prompt);
                    if (onSendWithMetadata) {
                      await onSendWithMetadata(prompt, metadata);
                    } else {
                      onSend(prompt, metadata);
                    }
                  }}
                />
              </React.Suspense>
            )}
          </div>
        </div>
      </div>
      {checkDelivery && agentId && workspaceId && surfaceSessionId && (
        <DeliveryCheck key={JSON.stringify([workspaceId, agentId, surfaceSessionId])}
          workspaceId={workspaceId} agentId={agentId} roomId={surfaceSessionId}
          close={() => setCheckDelivery(false)} />
      )}
      {subAgentPoolOpen && (
        <React.Suspense fallback={null}>
          <SubAgentPoolModal
            open
            sessionId={selectedSessionId}
            onClose={() => setSubAgentPoolOpen(false)}
          />
        </React.Suspense>
      )}

      {checkpointTimelineOpen && (
        <div className={styles.checkpointPanelHost}>
          <React.Suspense fallback={null}>
            <CheckpointTimelinePanel
              open
              sessionId={selectedSessionId}
              checkpoints={checkpoints}
              restoredCheckpointId={restoredCheckpointId}
              formatTime={formatTime}
              onRestore={(checkpointId) => onRestoreCheckpoint?.(checkpointId)}
              onFork={(checkpointId) => onForkCheckpoint?.(checkpointId)}
              onDelete={(checkpointId) => onDeleteCheckpoint?.(checkpointId)}
              onClearAll={() => onClearAllCheckpoints?.()}
              onClose={() => onToggleCheckpointTimeline?.()}
            />
          </React.Suspense>
        </div>
      )}
    </main>
  );
};

export default ChatMain;
