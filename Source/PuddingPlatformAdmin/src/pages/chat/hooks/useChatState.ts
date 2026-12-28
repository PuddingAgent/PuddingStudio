// ── 聊天页状态管理 Hook ──────────────────────────────────────
//
// ADR-057 迁移计划：
//   · activeMessageIds / messageIdToTurnId / completedTurnsRef → 替换为 conversationStore selectors
//   · reconcileCompletedSessionMessages / replay poll → 替换为 gapRecoveryEngine
//   · SSE 生命周期 → 替换为 useConversation hook
//   · 新模块（state/conversationStore, connection/gapRecoveryEngine, hooks/useConversation）
//     已就绪，渐进迁移中。
// ─────────────────────────────────────────────────────────────
import { App } from 'antd';
import dayjs from 'dayjs';
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import {
  readReasoningEffort,
  writeReasoningEffort,
} from './reasoningEffortPreference';
import {
  loadAgentAccessLevel,
  loadAgentReasoningEffort,
  saveAgentReasoningEffort,
  saveAgentAccessLevel,
  type AgentAccessLevelState,
} from '../client/agentChatApi';
import {
  createSession,
  ensureMainSession,
  submitConversationTurn,
} from '@/services/platform/api';
import type { AdminChatStreamEvent, WorkspaceAgentDto, WorkspaceWithPermDto } from '@/services/platform/api';
import {
  isPerfDiagnosticsEnabled,
  recordPerfStep,
} from '@/utils/perfEventRuntime';
import { getThinkingRawText, isSequence, sanitizeProcessText } from '../rules';
import { flushOutbox } from '../outbox/commandOutbox';
import {
  checkpointSnapshotToTurns,
  type ChatCheckpoint,
} from '../client/checkpointStore';
import { useCheckpointTimeline } from './useCheckpointTimeline';
import { createSessionTerminalEvent } from '../runtime/sessionLifecycleStore';
import type { ChatTurn } from '../types';
import type { AgentConversationView } from '../client/types';
import { resolveConversationExecution } from '../client/conversationExecution';
import { assistantStatusLabel } from '../types';
import type {
  ChatInteractionQueueItem,
  ChatInteractionQueueStatus,
  ChatInteractionRuntimeEvent,
  ChatInteractionRuntimeType,
  ChatRouteSelection,
  ChatSendOptions,
  PermissionMode,
  UseChatStateReturn,
} from '../types/chatStateTypes';
import {
  PERMISSION_MODE_LABELS,
  PERMISSION_MODES,
  STEERING_INJECTED_QUEUE_RETENTION_MS,
} from '../types/chatStateTypes';
import {
  formatChatErrorDiagnostic,
  isChatStreamErrorEvent,
  logChatDiag,
  looksLikePersistedErrorDiagnostic,
} from '../utils/chatDiagnostics';
import {
  applyBufferedDeltaToTurn,
  buildAgentMainSessionRequest,
  buildSessionEventReplayUrl,
  canBindUnknownMetadataToTurn,
  confirmOptimisticTurn,
  filterSubAgentCardsForSession,
  formatCompactSuccessMessage,
  formatTime,
  getAgentName,
  getChatRouteSelectionFromSearch,
  getHistoryReconcileBlockReason,
  getSessionEventSequenceNum,
  getStepTone,
  getTrackedActiveMessageIds,
  groupSessions,
  hasBlockingActiveTurn,
  hasTrackedActiveSessionMessages,
  inferParentSessionIdFromSubSessionId,
  isActiveAssistantTurn,
  isSubAgentConversationEvent,
  mergeHistoryWithLifecycleTurns,
  parseSessionEventTimestampMs,
  removeInjectedSteeringQueueItem,
  removeTrackedActiveMessageIdsForTurn,
  resolveActiveSessionReplayFromSequence,
  resolveInitialAgentId,
  resolveInitialWorkspaceId,
  resolveSessionReplayCursorSequence,
  resolveSessionReplayPollInterval,
  resolveSubAgentDockSessionId,
  resolveSubAgentTaskSummary,
  resolveSubAgentTerminalOutput,
  resolveTerminalAssistantMarkdown,
  resolveTurnIdForEvent,
  shouldAdvanceSequenceForSessionEvent,
  shouldHydrateSessionEventReplay,
  shouldReplayEventsAfterHistory,
  shouldResetSequenceForSessionChange,
  shouldRunSessionReplayCompensation,
  stringToColor,
  toChatInteractionQueueItem,
  toChatInteractionRuntimeEvent,
  toSessionListItem,
} from '../utils/chatStateUtils';
import type { ScrollIntent } from '../viewport/types';
import {
  clearDeletedSessionReferences,
  disposeCurrentSessionRuntime,
  type SessionRuntimeRefs,
} from './sessionRuntimeCleanup';
import { useChatModals } from './useChatModals';
import { useChatRuntimeEvents } from './useChatRuntimeEvents';
import { useCompaction } from './useCompaction';
import { useMessageHistoryPagination } from './useMessageHistoryPagination';
import { useScopedDraft } from './useScopedDraft';
import { useMessageInteractionQueue } from './useMessageInteractionQueue';
import { useMessageSend } from './useMessageSend';
import { useSessionCatalog } from './useSessionCatalog';
import { useSessionEventBuffers } from './useSessionEventBuffers';
import { useSessionEventConnection } from './useSessionEventConnection';
import {
  type SessionEventCursorState,
  createSessionEventCursorState,
  updateSessionCursor,
} from './sessionEventCursor';
import type { ExecutionFlowProjection } from '../projections/executionFlowProjector';
import { isExecutionFlowProjectionEnabled } from '../client/featureFlag';
import { useSessionEventProjection } from './useSessionEventProjection';
import { useSessionEventReplay } from './useSessionEventReplay';
import { useSessionHistoryProjection } from './useSessionHistoryProjection';
import { useSessionSelection } from './useSessionSelection';
import { useWorkspaceAgentSelection } from './useWorkspaceAgentSelection';
import { useWorkspaceNotifications } from './useWorkspaceNotifications';

export type {
  ChatInteractionQueueItem,
  ChatInteractionQueueStatus,
  ChatInteractionRuntimeEvent,
  ChatInteractionRuntimeType,
  ChatRouteSelection,
  ChatSendOptions,
  PermissionMode,
  UseChatStateReturn,
};
export {
  PERMISSION_MODES,
  PERMISSION_MODE_LABELS,
};
export {
  applyBufferedDeltaToTurn,
  buildAgentMainSessionRequest,
  buildSessionEventReplayUrl,
  canBindUnknownMetadataToTurn,
  confirmOptimisticTurn,
  filterSubAgentCardsForSession,
  formatChatErrorDiagnostic,
  formatCompactSuccessMessage,
  getAgentName,
  getChatRouteSelectionFromSearch,
  getHistoryReconcileBlockReason,
  getSessionEventSequenceNum,
  getTrackedActiveMessageIds,
  groupSessions,
  hasBlockingActiveTurn,
  hasTrackedActiveSessionMessages,
  inferParentSessionIdFromSubSessionId,
  isActiveAssistantTurn,
  isChatStreamErrorEvent,
  isSubAgentConversationEvent,
  looksLikePersistedErrorDiagnostic,
  mergeHistoryWithLifecycleTurns,
  parseSessionEventTimestampMs,
  removeInjectedSteeringQueueItem,
  removeTrackedActiveMessageIdsForTurn,
  resolveActiveSessionReplayFromSequence,
  resolveInitialAgentId,
  resolveInitialWorkspaceId,
  resolveSessionReplayCursorSequence,
  resolveSessionReplayPollInterval,
  resolveSubAgentDockSessionId,
  resolveSubAgentTaskSummary,
  resolveSubAgentTerminalOutput,
  resolveTerminalAssistantMarkdown,
  resolveTurnIdForEvent,
  STEERING_INJECTED_QUEUE_RETENTION_MS,
  shouldAdvanceSequenceForSessionEvent,
  shouldHydrateSessionEventReplay,
  shouldReplayEventsAfterHistory,
  shouldResetSequenceForSessionChange,
  shouldRunSessionReplayCompensation,
  stringToColor,
  toChatInteractionQueueItem,
  toChatInteractionRuntimeEvent,
  toSessionListItem,
};
export function useChatState(
  routeSearch?: string,
  options?: {
    guardWorkspaces?: WorkspaceWithPermDto[];
    ownerUserId?: string;
    agentProjectionOwnsMainSession?: boolean;
    projectedConversation?: AgentConversationView | null;
    /** 阶段 D：projection-owned 主会话事件交给 ChatClientStore 唯一合并。 */
    onProjectionOwnedMainEvent?: (event: AdminChatStreamEvent) => void;
    /**
     * 阶段 D2c3：projection-owned 主会话的 SSE 起点由统一快照游标 C 提供，
     * 不再额外请求 `/bootstrap`。返回 null 表示回退既有游标准备。
     */
    resolveProjectionCursor?: (sessionId: string) => number | null;
  },
): UseChatStateReturn {
  const ownerUserId = options?.ownerUserId;
  const agentProjectionOwnsMainSession =
    options?.agentProjectionOwnsMainSession ?? false;
  const resolveProjectionCursor = options?.resolveProjectionCursor;
  const { message: messageApi } = App.useApp();
  const [error, setError] = useState<string | null>(null);
  const {
    routeSelection,
    workspaces,
    setWorkspaces,
    workspaceId,
    setWorkspaceId,
    selectedWorkspace,
    isReadOnlyWorkspace,
    workspaceLoading,
    agents,
    setAgents,
    agentId,
    setAgentId,
    agentLoading,
    selectedAgent,
    wsOpts,
    agOpts,
    creatingSession,
    setCreatingSession,
    suppressMainSessionEnsure,
    consumeMainSessionEnsureSuppression,
    resetMainSessionEnsureSuppression,
  } = useWorkspaceAgentSelection({ routeSearch, onError: setError, guardWorkspaces: options?.guardWorkspaces });
  const {
    createSceneOpen,
    setCreateSceneOpen,
    createSceneLoading,
    createSceneForm,
    renameModalOpen,
    setRenameModalOpen,
    renameTitle,
    setRenameTitle,
    renameSessionId,
    openRenameModal,
    closeRenameModal,
  } = useChatModals();
  const {
    sidebarOpen,
    setSidebarOpen,
    sessions,
    setSessions,
    selectedSessionId,
    setSelectedSessionId,
    sessionsLoading,
    mainSessionId,
    setMainSessionId,
    sessionIdRef,
    selectedSessionIdRef,
    mainSessionIdRef,
    forceNewSessionRef,
    refreshSessions,
    handleDeleteSession,
    handleArchiveSession,
    handleRenameSubmit,
    bindSessionNotFoundHandler,
  } = useSessionCatalog({
    workspaceId,
    renameSessionId,
    renameTitle,
    closeRenameModal,
    messageApi,
  });

  const [turns, setTurns] = useState<ChatTurn[]>([]);
  const [viewportScrollIntent, setViewportScrollIntent] =
    useState<ScrollIntent>({ type: 'none' });
  const clearViewportScrollIntent = useCallback(() => {
    setViewportScrollIntent({ type: 'none' });
  }, []);
  const {
    chatInteractionRuntimeEvents,
    appendChatInteractionRuntimeEvent,
    clearChatInteractionRuntimeEvents,
  } = useChatRuntimeEvents();
  const [loading, setLoading] = useState(false);
  const projectedExecution = agentProjectionOwnsMainSession
    ? resolveConversationExecution(
        options?.projectedConversation,
        workspaceId,
        agentId,
        selectedSessionId ?? sessionIdRef.current,
      )
    : undefined;
  const executionLoading = projectedExecution?.running ?? loading;
  // 直达链接可能先开事件流，再拿到主会话快照，且不会经过 ensureMainSession。
  // 沿用上面的工作区、智能体、会话三项匹配。保持订阅稳定，切换时只更新接收方。
  const projectedSessionId = projectedExecution ? options?.projectedConversation?.mainSessionId : undefined;
  const projectedSessionRef = useRef(projectedSessionId);
  const mainEventHandlerRef = useRef(options?.onProjectionOwnedMainEvent);
  useLayoutEffect(() => {
    projectedSessionRef.current = projectedSessionId;
    mainEventHandlerRef.current = options?.onProjectionOwnedMainEvent;
  }, [projectedSessionId, options?.onProjectionOwnedMainEvent]);
  const onProjectionOwnedMainEvent = useCallback((event: AdminChatStreamEvent) => {
    mainEventHandlerRef.current?.(event);
  }, []);
  /**
   * 权限模式（用户 2026-09-19）：配置属于 **Agent**，不是工作区、也不是全局。
   * 因此不再读 localStorage / workspace 用户偏好 —— 唯一可信源是后端 Agent 级访问级别：
   * 切 Agent 时拉取（需求 4），用户切换时写回（需求 1/2），临时授权到期自动回落（需求 3/5）。
   */
  const [permissionMode, setPermissionModeRaw] =
    useState<PermissionMode>('auto');
  const permissionRefreshTimerRef = useRef<ReturnType<typeof setTimeout> | null>(
    null,
  );

  const clearPermissionRefreshTimer = useCallback(() => {
    if (permissionRefreshTimerRef.current !== null) {
      clearTimeout(permissionRefreshTimerRef.current);
      permissionRefreshTimerRef.current = null;
    }
  }, []);

  /** 应用后端返回的访问级别；临时授权按到期时刻安排一次自动回落刷新。 */
  const applyAgentAccessLevel = useCallback(
    (next: AgentAccessLevelState | null) => {
      clearPermissionRefreshTimer();
      if (!next) return;
      setPermissionModeRaw(next.mode);
      if (next.mode !== 'fullTemporary' || !next.expiresAtUtc) return;
      const delay = new Date(next.expiresAtUtc).getTime() - Date.now();
      // 只接受合理区间：负值/异常值不排定时器，超 24h 交给下次切 Agent 时的拉取兜底。
      if (!Number.isFinite(delay) || delay <= 0 || delay > 24 * 60 * 60 * 1000)
        return;
      permissionRefreshTimerRef.current = setTimeout(() => {
        permissionRefreshTimerRef.current = null;
        if (!workspaceId || !agentId) return;
        void loadAgentAccessLevel(workspaceId, agentId).then(
          applyAgentAccessLevel,
        );
      }, delay + 250);
    },
    [agentId, clearPermissionRefreshTimer, workspaceId],
  );

  // 需求 4：切换工作空间/Agent 时同步该 Agent 的访问级别（后端为唯一可信源）。
  useEffect(() => {
    if (!workspaceId || !agentId) {
      setPermissionModeRaw('auto');
      return;
    }
    let alive = true;
    void loadAgentAccessLevel(workspaceId, agentId).then((next) => {
      if (alive) applyAgentAccessLevel(next);
    });
    return () => {
      alive = false;
      clearPermissionRefreshTimer();
    };
  }, [workspaceId, agentId, applyAgentAccessLevel, clearPermissionRefreshTimer]);

  /** 用户切换：乐观更新 + 写回该 Agent；写回失败则回读后端，避免 UI 说谎。 */
  const setPermissionMode = useCallback(
    (mode: PermissionMode) => {
      setPermissionModeRaw(mode);
      if (!workspaceId || !agentId) return;
      void saveAgentAccessLevel(workspaceId, agentId, mode).then((saved) => {
        if (saved) return;
        void loadAgentAccessLevel(workspaceId, agentId).then(
          applyAgentAccessLevel,
        );
      });
    },
    [agentId, applyAgentAccessLevel, workspaceId],
  );





  const messageListRef = useRef<HTMLDivElement>(null);
  const listEndRef = useRef<HTMLDivElement>(null);
  const completedTurnsRef = useRef<Set<string>>(new Set());
  const latestTurnIdRef = useRef<string | null>(null);
  const messageIdToTurnIdRef = useRef<Map<string, string>>(new Map());
  const lastSequenceNumRef = useRef<number>(0);
  /**
   * 带会话身份与阶段的游标状态（B1）：开流决策的权威来源。
   * `lastSequenceNumRef` 保留为数值镜像（历史同步/缺口重放仍按数字读取），
   * 但「未初始化」与「权威 0」的区别只由本状态表达。
   */
  const sessionEventCursorRef = useRef<SessionEventCursorState>(
    createSessionEventCursorState(),
  );
  const projectionOwnedSessionIdsRef = useRef<Set<string>>(new Set());
  const {
    sessionEventsAbortRef,
    sessionEventsPollTimerRef,
    sessionEventsReconnectTimerRef,
    sseSessionIdRef,
    lastSseEventAtRef,
    reconnectCountRef,
    ensureSessionEventStream,
    reconnectCount,
    connectionState,
    stopSessionEventStream,
    bindSessionEventConnection,
  } = useSessionEventConnection();

  // ADR-fix1-004 Phase 1: 收敛 4 个 session ref 为单一身份对象（逐步迁移）
  interface SessionIdentity {
    route: string | undefined;
    selected: string | null;
    stream: string | null;
    main: string | null;
  }
  const sessionIdentityRef = useRef<SessionIdentity>({
    route: undefined,
    selected: null,
    stream: null,
    main: null,
  });
  const syncSessionIdentity = useCallback(() => {
    sessionIdentityRef.current = {
      route: sessionIdRef.current,
      selected: selectedSessionIdRef.current,
      stream: sseSessionIdRef.current,
      main: mainSessionIdRef.current,
    };
  }, []);

  const loadingRef = useRef(false);
  const turnsRef = useRef<ChatTurn[]>([]);
  const activeMessageIdsRef = useRef<Set<string>>(new Set());
  const {
    pendingDeltaRef,
    deltaFlushTimerRef,
    pendingThinkingRef,
    thinkingFlushTimerRef,
    enqueueDelta,
    flushPendingDeltas,
    enqueueThinking,
    flushPendingThinking,
    resetSessionEventBuffers,
    prepareForNewMessage,
  } = useSessionEventBuffers({ setTurns, completedTurnsRef });

  /**
   * 本轮待附加技能（chip 展示；发送时转为文本附加到消息末尾）。
   * 状态放在本 hook 而非 ChatPage：Enter 发送走 useMessageInteractionQueue 的
   * handleKeyDown → submitInteraction，**不经过** ChatPage 的 handleSend。
   * 早前把状态放在 ChatPage，导致「点发送按钮带技能、按 Enter 丢技能」。
   */
  const [pendingSkills, setPendingSkills] = useScopedDraft<
    { skillId: string; name: string }[]
  >(JSON.stringify([workspaceId, agentId, routeSelection.sessionId]), []);

  /**
   * 执行偏好（思考强度）。放在本 hook 的同一条理由见 pendingSkills：
   * Enter 发送不经过 ChatPage，状态留在组件内就会按 Enter 丢掉档位。
   */
  const [reasoningEffort, setReasoningEffortState] = useState<'high' | 'max'>(
    'high',
  );

  /**
   * 每条发送路径的隐式 metadata。submitInteraction 是唯一汇聚点（含 Enter），
   * 因此注入放在那一层，调用点显式传入的 metadata 优先级更高。
   */
  const sendMetadata = useMemo(
    () => () => ({ reasoningEffort }),
    [reasoningEffort],
  );

  /**
   * 执行偏好持久化：两层存储，各管一件事。
   *
   * ① localStorage（key 带 agentId）：刷新/切页/切 Agent 不闪回默认。
   *    档位只活在 React state 时，刷新后界面显示“深入”、实际也发 high，用户无法从界面察觉。
   * ② 后端 Agent manifest：唯一能被飞书等不带 metadata 的渠道继承的存储点。
   *    没有它，桌面选「极致」、飞书仍是 high，两边不一致且不会报错。
   *
   * 读取顺序：localStorage 先给即时值，再以后端为准（后端有显式配置时覆盖本地缓存）。
   */
  const reasoningEffortStorageKey = agentId
    ? `pudding.chat.reasoningEffort:${agentId}`
    : undefined;
  const reasoningEffortHydratedKeyRef = useRef<string | undefined>(undefined);

  useEffect(() => {
    const key = reasoningEffortStorageKey;
    if (!key) return;
    if (reasoningEffortHydratedKeyRef.current === key) return;
    reasoningEffortHydratedKeyRef.current = key;

    const stored = readReasoningEffort(agentId);
    if (stored) setReasoningEffortState(stored);

    if (!workspaceId || !agentId) return;
    let alive = true;
    void loadAgentReasoningEffort(workspaceId, agentId).then((next) => {
      if (!alive || !next) return;
      setReasoningEffortState(next);
    });
    return () => {
      alive = false;
    };
  }, [agentId, reasoningEffortStorageKey, workspaceId]);

  useEffect(() => {
    const key = reasoningEffortStorageKey;
    if (!key) return;
    // 先完成该 Agent 的读回，否则会把默认值写进去盖掉已保存的选择。
    if (reasoningEffortHydratedKeyRef.current !== key) return;
    writeReasoningEffort(agentId, reasoningEffort);
  }, [agentId, reasoningEffort, reasoningEffortStorageKey]);

  /**
   * 用户切换：本地立即生效，同时写回该 Agent 的 manifest（后端真源）。
   * 写回失败只告警、不回滚 UI，但必须可见——静默失败就是“界面说变了、实际没变”。
   */
  const setReasoningEffort = useCallback(
    (next: 'high' | 'max') => {
      setReasoningEffortState(next);
      if (!workspaceId || !agentId) return;
      void saveAgentReasoningEffort(workspaceId, agentId, next).then((saved) => {
        if (!saved) {
          console.warn(
            '[reasoningEffort] 后端未保存成功，本次仅本机生效：',
            next,
          );
        }
      });
    },
    [agentId, workspaceId],
  );

  /**
   * 出站文本装饰：把技能提示并入真正发出的文本。
   * apply 必须是纯函数（submitInteraction 可能重复调用），故只读快照；
   * 消费清空由 onConsumed 负责。
   * 提示附加在**消息末尾**：resolveChatRoute 用 ^@ 匹配消息开头，前置会破坏 @mention。
   */
  const outgoingDecoration = useMemo(
    () => ({
      apply: (text: string) => {
        if (pendingSkills.length === 0) return text;
        // 只给 skillId：Agent 侧技能索引以 skillId 为键，展示名对它无用、平白占 token。
        // 展示名由聊天面板（SkillPalette）承担，不在消息正文里出现。
        const items = pendingSkills.map((s) => s.skillId);
        const hint = `（本轮请使用技能：${items.join('、')}）`;
        return text ? `${text}\n${hint}` : hint;
      },
      canSendEmpty: () => pendingSkills.length > 0,
      onConsumed: () => setPendingSkills([]),
    }),
    [pendingSkills, setPendingSkills],
  );

  const {
    handleCompactionLifecycleEvent,
    handleCompactCommand,
    resetCompaction,
    mergeCompactionLifecycleTurns,
    bindCompactedSessionSwitch,
    markManualSessionSwitch,
    compactionStatus,
  } = useCompaction({
    identity: {
      workspaceId,
      agentId,
      selectedSessionId,
      sessionIdRef,
    },
    turns: {
      turnsRef,
      latestTurnIdRef,
      setTurns,
    },
    status: {
      loading: executionLoading,
      setLoading,
      setError,
    },
    messageApi,
  });
  const {
    inputValue,
    setInputValue,
    interactionQueue,
    enqueueInteraction,
    submitInteraction,
    submitSteeringInteraction,
    updateQueuedInteraction,
    deleteQueuedInteraction,
        sendQueuedInteractionNow,
    steerQueuedInteraction,
    reorderQueuedInteraction,
    stopQueue,
    requestActiveTurnCancel,
    handleKeyDown,
    markSteeringInjected,
    bindSendMessage,
    bindCancelAll,
  } = useMessageInteractionQueue({
    identity: {
      draftSessionId: routeSelection.sessionId || undefined,
      workspaceId,
      agentId,
      selectedSessionId,
      sessionIdRef,
    },
    execution: {
      loading: executionLoading,
      projectedActiveTurnId: projectedExecution?.turnId,
      turns,
      turnsRef,
      activeMessageIdsRef,
      messageIdToTurnIdRef,
      handleCompactCommand,
    },
    messageApi,
    outgoingDecoration,
    sendMetadata,
  });
  const {
    historyLoading,
    setHistoryLoading,
    hasMoreMessages,
    setHasMoreMessages,
    setOldestMessageCursor,
    loadingMore,
    loadMoreMessages,
    resetHistoryPagination,
    bindHistoryProjector,
  } = useMessageHistoryPagination({
    selectedSessionId,
    turnsRef,
    setTurns,
    messageApi,
  });

  /**
   * 会话域判据（诊断 2026-10-06）：必须**稳定**。
   *
   * 它读的是 ref，所以 `[]` 依赖是正确的；但绝不能写成内联箭头——那会让
   * `applySessionEvent` 每次渲染都换身份，进而让 `syncCompletedHistoryEventCursor`
   * / `handleSelectSession` / `ensureAgentMainSession` 全部失去稳定性，最终让
   * 「主线会话自动重建」effect 多跑一次、把刚被删除的会话重新选回来
   * （useChatState.selection 的 handleSessionNotFound 用例就是这么被抓到的）。
   */
  const isProjectionOwnedSession = useCallback(
    (sessionId: string | null) =>
      sessionId != null && (sessionId === projectedSessionRef.current ||
        projectionOwnedSessionIdsRef.current.has(sessionId)),
    [],
  );

  const {
    workingAgentIds,
    subAgentRuns,
    setSubAgentRuns,
    subAgentCards,
    latestUsage,
    setLatestUsage,
    latestTurnTimings,
    setLatestTurnTimings,
    sessionCacheHitTokens,
    setSessionCacheHitTokens,
    sessionCacheMissTokens,
    setSessionCacheMissTokens,
    hydrateSessionReplayRef,
    duplicateDeltaReplayOffsetRef,
    eventCountsRef,
    streamStartAtRef,
    messageIdToAgentIdsRef,
    sessionIdToAgentIdsRef,
    setAgentIdsWorking,
    reconcileSessionWorkingAgents,
    resetStreamCursorForSessionChange,
    pruneTrackedActiveMessages,
    applySessionEvent,
    executionFlowProjectionIndexRef,
    executionFlowRevision,
  } = useSessionEventProjection({
    identity: {
      agentId,
      selectedAgent,
      mainSessionId,
      selectedSessionId,
      sseSessionIdRef,
      selectedSessionIdRef,
      sessionIdRef,
      // 会话域：agent 主会话的主消息由 Agent 投影承担 ⇒ 本 hook 对该会话
      // 只消费 canonical 的 subagent.* 事实（诊断 2026-10-06）。
      isProjectionOwnedSession,
    },
    turns: {
      turnsRef,
      setTurns,
      completedTurnsRef,
      latestTurnIdRef,
      messageIdToTurnIdRef,
      lastSequenceNumRef,
      sessionEventCursorRef,
      activeMessageIdsRef,
    },
    buffers: {
      pendingDeltaRef,
      pendingThinkingRef,
      enqueueDelta,
      enqueueThinking,
      flushPendingDeltas,
      flushPendingThinking,
      resetSessionEventBuffers,
    },
    integrations: {
      setLoading,
      appendRuntimeEvent: appendChatInteractionRuntimeEvent,
      markSteeringInjected,
      handleCompactionLifecycleEvent,
      onProjectionOwnedMainEvent,
    },
  });

  // CU-11 / ADR-055：索引已在事件入口按 Turn 增量维护。这里仅读取结构共享
  // 快照，不再对全部会话事件执行 collect × turn filter × sort/project。
  const turnProjectionMap = useMemo<
    ReadonlyMap<string, ExecutionFlowProjection>
  >(() => {
    if (!isExecutionFlowProjectionEnabled()) return new Map();
    return executionFlowProjectionIndexRef.current.getSnapshot();
  }, [executionFlowProjectionIndexRef, executionFlowRevision]);

  const getTurnProjection = useCallback(
    (turnId: string): ExecutionFlowProjection | undefined =>
      turnProjectionMap.get(turnId),
    [turnProjectionMap],
  );

  useEffect(() => {
    if (!isPerfDiagnosticsEnabled()) return undefined;
    let active = true;
    void import('@/utils/debug').then(({ installPerfDiagnostics }) => {
      if (active) installPerfDiagnostics();
    });
    return () => {
      active = false;
    };
  }, []);

  useEffect(() => {
    turnsRef.current = turns;
  }, [turns]);

  useEffect(() => {
    loadingRef.current = loading;
  }, [loading]);

  useEffect(() => {
    syncSessionIdentity();
    logChatDiag('selectedSessionId.synced', {
      selectedSessionId,
      sessionIdRef: sessionIdRef.current,
      mainSessionId,
      routeSessionId: routeSelection.sessionId,
      agentId,
      turnCount: turnsRef.current.length,
      url: typeof window === 'undefined' ? undefined : window.location.href,
    });
  }, [agentId, mainSessionId, routeSelection.sessionId, selectedSessionId]);

  useEffect(() => {
    syncSessionIdentity();
  }, [mainSessionId]);

  useEffect(() => {
    if (!ownerUserId || !workspaceId || isReadOnlyWorkspace) return;
    const controller = new AbortController();
    const { signal } = controller;
    const flushPendingCommands = () => {
      void flushOutbox({ ownerUserId, workspaceId, signal }, async (record) => {
        await submitConversationTurn(
          record.workspaceId,
          record.conversationId,
          {
            clientRequestId: record.id,
            clientMessageId: record.clientMessageId,
            recipients: { type: 'agent', agentIds: record.agentIds },
            content: record.imageParts?.length
              ? [
                  ...(record.messageText
                    ? [{ type: 'text' as const, text: record.messageText }]
                    : []),
                  ...record.imageParts,
                ]
              : [{ type: 'text', text: record.messageText }],
            metadata: record.metadata,
          },
          signal,
        );
      });
    };

    flushPendingCommands();
    window.addEventListener('online', flushPendingCommands);
    return () => {
      controller.abort();
      window.removeEventListener('online', flushPendingCommands);
    };
  }, [ownerUserId, workspaceId, isReadOnlyWorkspace]);

  // P0 v2: 有作用域的 session runtime 清理 + 统一通知入口
  const runtimeRefs: SessionRuntimeRefs = useMemo(
    () => ({
      sessionIdRef,
      sseSessionIdRef,
      lastSequenceNumRef,
      sessionEventCursorRef,
      messageIdToTurnIdRef,
      activeMessageIdsRef,
      projectionOwnedSessionIdsRef,
      turnsRef,
      completedTurnsRef,
      latestTurnIdRef,
      forceNewSessionRef,
      sessionEventsAbortRef,
      sessionEventsPollTimerRef,
      sessionEventsReconnectTimerRef,
      deltaFlushTimerRef,
      thinkingFlushTimerRef,
      pendingDeltaRef,
      pendingThinkingRef,
      streamStartAtRef,
      messageIdToAgentIdsRef,
      duplicateDeltaReplayOffsetRef,
      eventCountsRef,
    }),
    [],
  );

  /**
   * P0 v2 统一入口：处理 session 不再存在（删除/归档/404）。
   *
   * 所有路径（replay 404 / SSE 404 / handleDeleteSession / handleArchiveSession）最终都走这里。
   * 根据 sessionId 与当前 selected/stream/main 的匹配关系，做不同层次的清理。
   */
  const handleSessionNotFound = useCallback(
    (sessionId: string, reason: string) => {
      const isSelected = selectedSessionIdRef.current === sessionId;
      const isCurrentStream = sseSessionIdRef.current === sessionId;
      const isMain = mainSessionIdRef.current === sessionId;

      // ADR-054: lifecycle 事件已创建，后续 MR 需要：
      // 1. 用 useState/useRef 维护 lifecycleState
      // 2. 用 reduceSessionLifecycle(lifecycleState, event) 更新状态
      // 3. 让清理逻辑依赖 lifecycleState.phase 而非手动 ref 检查
      const _terminalEvent = createSessionTerminalEvent(sessionId, reason);
      void _terminalEvent; // TODO(ADR-054): dispatch to lifecycle state machine

      console.debug('[Pudding Chat] handleSessionNotFound', {
        sessionId,
        reason,
        isSelected,
        isCurrentStream,
        isMain,
        currentSelected: selectedSessionIdRef.current,
        currentSse: sseSessionIdRef.current,
        currentMain: mainSessionIdRef.current,
      });

      // 1. 如果是当前流 → 停止 SSE + 清除 active refs
      // 注意：只有 isCurrentStream 才能 abort SSE，isSelected 不能（可能 SSE 已切到别的 session）
      if (isCurrentStream) {
        disposeCurrentSessionRuntime(sessionId, runtimeRefs, reason);
        stopSessionEventStream();
      }

      // 2. 清除非流引用（projectionOwned 等）
      clearDeletedSessionReferences(sessionId, runtimeRefs);

      // 3. React 层清理
      if (isSelected) {
        setSelectedSessionId(null);
        turnsRef.current = [];
        setTurns([]);
        clearChatInteractionRuntimeEvents();
        setSubAgentRuns({});
        resetHistoryPagination();
        resetCompaction();
        messageIdToTurnIdRef.current.clear();
        updateSessionCursor(
          sessionEventCursorRef.current,
          { kind: 'reset' },
          lastSequenceNumRef,
        );
      }

      // 4. 如果是 main session → 清除 mainSessionId 和 agent 缓存，并抑制自动重建
      if (isMain) {
        suppressMainSessionEnsure();
        setMainSessionId(null);
        setAgents((prev) =>
          prev.map((a) =>
            a.mainSessionId === sessionId
              ? { ...a, mainSessionId: undefined }
              : a,
          ),
        );
      }

      // 5. 从列表移除（或标记 stale）
      setSessions((prev) => prev.filter((s) => s.sessionId !== sessionId));

      logChatDiag('session.notFound', {
        sessionId,
        reason,
        isSelected,
        isCurrentStream,
        isMain,
      });
    },
    [
      runtimeRefs,
      stopSessionEventStream,
      suppressMainSessionEnsure,
      clearChatInteractionRuntimeEvents,
      resetHistoryPagination,
      resetCompaction,
    ],
  );
  bindSessionNotFoundHandler(handleSessionNotFound);
  const {
    syncCompletedHistoryEventCursor,
    replayMissedSessionEvents,
    replayMissedSessionEventsIfNeeded,
    replayLatestTurnSessionEvents,
  } = useSessionEventReplay({
    identity: {
      lastSequenceNumRef,
      sseSessionIdRef,
      lastSseEventAtRef,
      activeMessageIdsRef,
      selectedSessionIdRef,
      sessionIdRef,
      hydrateSessionReplayRef,
      sessionEventCursorRef,
    },
    projection: {
      applySessionEvent,
      handleCompactionLifecycleEvent,
      setSubAgentRuns,
      subAgentRuns,
      pruneTrackedActiveMessages,
    },
  });

  bindSessionEventConnection({
    applySessionEvent,
    handleSessionNotFound,
    pruneTrackedActiveMessages,
    replayMissedSessionEvents,
    replayMissedSessionEventsIfNeeded,
    resetStreamCursorForSessionChange,
    syncCompletedHistoryEventCursor: async (
      sessionId,
      signal,
      cursorOptions,
    ) => {
      // projection-owned 主会话：统一快照 C 即 SSE 起点，避免额外 /bootstrap。
      // 410 snapshot_required（resetCursor）仍走真实快照重取，不能用旧 C 死循环。
      if (agentProjectionOwnsMainSession && !cursorOptions?.resetCursor) {
        const projected = resolveProjectionCursor?.(sessionId);
        if (isSequence(projected)) {
          if (signal?.aborted) {
            return { ok: false as const, reason: 'aborted' as const };
          }
          if (cursorOptions?.isCurrent && !cursorOptions.isCurrent()) {
            return { ok: false as const, reason: 'stale-session' as const };
          }
          // 与 bootstrap 路径遵守同一契约：成功必须发布带会话身份的 ready
          // 状态及数值镜像，否则 ensure 会以 cursor-not-ready 拒绝发送。
          updateSessionCursor(
            sessionEventCursorRef.current,
            { kind: 'snapshot', sessionId, sequence: projected, replace: true },
            lastSequenceNumRef,
          );
          return { ok: true as const, cursor: projected, turns: [] };
        }
      }
      return syncCompletedHistoryEventCursor(sessionId, signal, cursorOptions);
    },
    flushPendingDeltas,
    syncSessionIdentity,
    activeMessageIdsRef,
    lastSequenceNumRef,
    sessionEventCursorRef,
    streamStartAtRef,
    selectedSessionIdRef,
    sessionIdRef,
    turnsRef,
    isProjectionOwnedSession,
  });

  const { toTurnsFromHistory, reconcileCompletedSessionMessages } =
    useSessionHistoryProjection({
      identity: { selectedSessionIdRef, sessionIdRef },
      turns: { turnsRef, setTurns, latestTurnIdRef, setLoading },
      integrations: {
        mergeCompactionLifecycleTurns,
        syncCompletedHistoryEventCursor,
        bindHistoryProjector,
      },
    });

  // ── resetConversation ──────────────────────────────────────
  const resetConversation = useCallback(
    async (nextWorkspaceId?: string, nextAgentId?: string) => {
      if (creatingSession || isReadOnlyWorkspace) return undefined;
      flushPendingDeltas();
      abortRef.current?.abort();
      abortRef.current = null;
      stopSessionEventStream();
      turnsRef.current = [];
      setTurns([]);
      setError(null);
      setLatestUsage(undefined);
      setLoading(false);
      clearChatInteractionRuntimeEvents();
      resetHistoryPagination();
      updateSessionCursor(
        sessionEventCursorRef.current,
        { kind: 'reset' },
        lastSequenceNumRef,
      );
      latestTurnIdRef.current = null;
      messageIdToTurnIdRef.current.clear();
      resetCompaction();
      const targetWorkspaceId = nextWorkspaceId ?? workspaceId;
      const targetAgentId = nextAgentId ?? agentId;
      if (!targetWorkspaceId || !targetAgentId) return undefined;
      setCreatingSession(true);
      try {
        const selected = agents.find((a) => a.agentId === targetAgentId);
        const agName = selected ? getAgentName(selected) : '新对话';
        const templateId =
          selected?.sourceTemplateId || `global:${targetAgentId}`;
        const session = await createSession(
          targetWorkspaceId,
          templateId,
          undefined,
          agName,
        );
        sessionIdRef.current = session.sessionId;
        forceNewSessionRef.current = false;
        setSelectedSessionId(session.sessionId);
        setSessions((prev) => [toSessionListItem(session, agName), ...prev]);
        return session.sessionId;
      } catch {
        messageApi.error('创建会话失败');
        return undefined;
      } finally {
        setCreatingSession(false);
      }
    },
    [
      workspaceId,
      agentId,
      agents,
      creatingSession,
      isReadOnlyWorkspace,
      messageApi,
      stopSessionEventStream,
      clearChatInteractionRuntimeEvents,
      resetCompaction,
      resetHistoryPagination,
    ],
  );

  const switchToCompactedSessionPreservingTurns = useCallback(
    (sessionId: string, title?: string | null) => {
      if (!sessionId) return;
      const previousSessionId =
        sessionIdRef.current ?? selectedSessionIdRef.current ?? null;
      if (
        previousSessionId === sessionId &&
        selectedSessionIdRef.current === sessionId
      ) {
        logChatDiag('compact.switch.noop', {
          sessionId,
          title,
          previousSessionId,
          selectedSessionId: selectedSessionIdRef.current,
        });
        return;
      }
      logChatDiag('compact.switch.apply', {
        sessionId,
        title,
        previousSessionId,
        selectedSessionId: selectedSessionIdRef.current,
        sessionIdRef: sessionIdRef.current,
        turnCount: turnsRef.current.length,
      });

      sessionIdRef.current = sessionId;
      selectedSessionIdRef.current = sessionId;
      setSelectedSessionId(sessionId);
      setMainSessionId(sessionId);
      forceNewSessionRef.current = false;
      // Conversation event sequences are scoped per conversation. Carrying the
      // source cursor into the successor would skip its compaction-origin event
      // and every early event whose sequence is lower than the old cursor.
      // 后继会话由服务端刚创建：这里是「服务端已确认的新会话」，游标 0 是权威值，
      // 而不是「还没同步过」（后者必须走 ensureSessionEventStream 准备）。
      updateSessionCursor(
        sessionEventCursorRef.current,
        { kind: 'snapshot', sessionId, sequence: 0, replace: true },
        lastSequenceNumRef,
      );
      messageIdToTurnIdRef.current.clear();
      projectionOwnedSessionIdsRef.current.delete(sessionId);
      setSessions((prev) => {
        const idx = prev.findIndex((item) => item.sessionId === sessionId);
        const timestamp = Date.now();
        if (idx >= 0) {
          const updated = { ...prev[idx], timestamp, mainSessionId: sessionId };
          if (title && (!updated.title || updated.title === '对话')) {
            updated.title = title;
          }
          return [updated, ...prev.slice(0, idx), ...prev.slice(idx + 1)];
        }
        return [
          {
            sessionId,
            title: title || '压缩后的新会话',
            timestamp,
            mainSessionId: sessionId,
          },
          ...prev,
        ];
      });
      // S3：新后继会话的 sequence 从低位开始，且此处需要它的全部早段事件
      // （压缩来源事件与承接中的 turn），因此在上一步把**服务端刚创建**的会话游标记为权威 0；
      // 统一入口 ensure 随后按该游标开流（不再有绕过游标准备的 cursor:0 调用）。
      void ensureSessionEventStream(sessionId);
      refreshSessions({ preserveSessionId: sessionId });
    },
    [refreshSessions, ensureSessionEventStream],
  );

  bindCompactedSessionSwitch(switchToCompactedSessionPreservingTurns);

  const {
    sessionUnreadCounts,
    startWorkspaceNotificationStream,
    stopWorkspaceNotificationStream,
    clearSessionUnread,
  } = useWorkspaceNotifications({ onSessionCreated: refreshSessions });

  // 记录最新 turn，供持久 SSE 的异步事件路由使用。
  useEffect(() => {
    if (turns.length === 0) {
      latestTurnIdRef.current = null;
      return;
    }
    latestTurnIdRef.current = turns[turns.length - 1].turnId;
  }, [turns.length]);

  // ── handleSelectSession ────────────────────────────────────
  const { handleSelectSession } = useSessionSelection({
    catalog: {
      workspaceId,
      agentId,
      routeSelection,
      sessions,
      selectedSessionId,
      mainSessionId,
      setSelectedSessionId,
      sessionIdRef,
      selectedSessionIdRef,
      forceNewSessionRef,
    },
    turns: {
      turns,
      turnsRef,
      latestTurnIdRef,
      messageIdToTurnIdRef,
      setTurns,
      setLoading,
      reconcileWorkingAgents: reconcileSessionWorkingAgents,
    },
    history: {
      toTurnsFromHistory,
      setHistoryLoading,
      setHasMoreMessages,
      setOldestMessageCursor,
      resetHistoryPagination,
    },
    stream: {
      stop: stopSessionEventStream,
      ensure: ensureSessionEventStream,
      replayLatestTurn: replayLatestTurnSessionEvents,
      syncCompletedCursor: syncCompletedHistoryEventCursor,
      projectionOwnedSessionIdsRef,
      lastSequenceNumRef,
      sessionEventCursorRef,
    },
    lifecycle: {
      clearSessionUnread,
      clearRuntimeEvents: clearChatInteractionRuntimeEvents,
      resetCompaction,
    },
    onManualSwitch: markManualSessionSwitch,
    setViewportScrollIntent,
    messageApi,
  });

  const ensureAgentMainSession = useCallback(
    async (
      nextWorkspaceId?: string,
      selection?: string | WorkspaceAgentDto,
      options?: { isCurrent?: () => boolean; selectSession?: boolean },
    ) => {
      const isCurrent = options?.isCurrent ?? (() => true);
      const shouldSelectSession = options?.selectSession ?? true;
      const targetWorkspaceId = nextWorkspaceId ?? workspaceId;
      const targetAgent = typeof selection === 'object' ? selection
        : agents.find((item) => item.agentId === (selection ?? agentId));
      const targetAgentId = targetAgent?.agentId;
      // 只读账号直接查看已有会话，避免创建主会话。
      if (isReadOnlyWorkspace) {
        if (!isCurrent()) return undefined;
        const existing = targetAgent?.mainSessionId;
        setMainSessionId(existing ?? null);
        if (existing && shouldSelectSession) {
          await handleSelectSession(existing, { agentId: targetAgentId });
        } else {
          if (existing) projectionOwnedSessionIdsRef.current.add(existing);
          sessionIdRef.current = existing;
          setSelectedSessionId(existing ?? null);
          setTurns([]);
          turnsRef.current = [];
          resetHistoryPagination();
          resetCompaction();
        }
        return existing;
      }
      const request = buildAgentMainSessionRequest(
        targetWorkspaceId,
        targetAgent,
      );
      if (!request) return undefined;
      const traceId = `agent-main-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 8)}`;
      const ensureStartedAt = performance.now();

      resetMainSessionEnsureSuppression('explicit-ensure');
      setCreatingSession(true);
      try {
        const apiStartedAt = performance.now();
        const session = await ensureMainSession(request);
        logChatDiag('main.ensure.returned', {
          traceId,
          workspaceId: targetWorkspaceId,
          agentId: targetAgentId,
          returnedSessionId: session.sessionId,
          returnedTitle: session.title,
          previousSelectedSessionId: selectedSessionIdRef.current,
          previousSessionIdRef: sessionIdRef.current,
          routeSessionId: routeSelection.sessionId,
          shouldSelectSession,
        });
        recordPerfStep(
          'agent.mainSession',
          'api.ensureMainSession',
          apiStartedAt,
          {
            traceId,
            workspaceId: targetWorkspaceId,
            agentId: targetAgentId,
            sessionId: session.sessionId,
            title: session.title ?? null,
          },
        );
        if (!isCurrent()) return undefined;
        const title =
          session.title?.trim() || request.title || targetAgentId || '主线';
        setMainSessionId(session.sessionId);
        if (targetAgentId) {
          setAgents((prev) =>
            prev.map((item) =>
              item.agentId === targetAgentId
                ? { ...item, mainSessionId: session.sessionId }
                : item,
            ),
          );
        }
        setSessionCacheHitTokens(0);
        setSessionCacheMissTokens(0);
        const mainSessionItem = toSessionListItem(session, title);
        setSessions((prev) => {
          const idx = prev.findIndex(
            (item) => item.sessionId === session.sessionId,
          );
          if (idx >= 0)
            return [
              mainSessionItem,
              ...prev.slice(0, idx),
              ...prev.slice(idx + 1),
            ];
          return [mainSessionItem, ...prev];
        });
        if (!isCurrent()) return undefined;
        if (!shouldSelectSession) {
          projectionOwnedSessionIdsRef.current.add(session.sessionId);
          sessionIdRef.current = session.sessionId;
          setSelectedSessionId(session.sessionId);
          setTurns([]);
          turnsRef.current = [];
          resetHistoryPagination();
          resetCompaction();
          logChatDiag('main.ensure.selectSkipped', {
            traceId,
            sessionId: session.sessionId,
            reason: 'agent projection owns message loading',
          });
          recordPerfStep(
            'agent.mainSession',
            'session.selectSkipped',
            ensureStartedAt,
            {
              traceId,
              workspaceId: targetWorkspaceId,
              agentId: targetAgentId,
              sessionId: session.sessionId,
              reason: 'agent projection owns message loading',
            },
          );
          recordPerfStep(
            'agent.mainSession',
            'ensure.finish',
            ensureStartedAt,
            {
              traceId,
              workspaceId: targetWorkspaceId,
              agentId: targetAgentId,
              sessionId: session.sessionId,
              reason: 'session selection skipped',
            },
          );
          return session.sessionId;
        }
        const selectStartedAt = performance.now();
        const loadedTurnCount = await handleSelectSession(session.sessionId, {
          agentId: targetAgentId,
        });
        logChatDiag('main.ensure.selectMain.finish', {
          traceId,
          sessionId: session.sessionId,
          loadedTurnCount: loadedTurnCount ?? null,
          selectedSessionId: selectedSessionIdRef.current,
          sessionIdRef: sessionIdRef.current,
          isCurrent: isCurrent(),
        });
        recordPerfStep(
          'agent.mainSession',
          'session.selectMain',
          selectStartedAt,
          {
            traceId,
            workspaceId: targetWorkspaceId,
            agentId: targetAgentId,
            sessionId: session.sessionId,
            loadedTurnCount: loadedTurnCount ?? null,
            status: isCurrent() ? 'ok' : 'stale',
          },
        );
        if (!isCurrent()) return undefined;
        recordPerfStep('agent.mainSession', 'ensure.finish', ensureStartedAt, {
          traceId,
          workspaceId: targetWorkspaceId,
          agentId: targetAgentId,
          sessionId: session.sessionId,
          loadedTurnCount: loadedTurnCount ?? null,
        });
        return session.sessionId;
      } catch (error) {
        logChatDiag('main.ensure.error', {
          traceId,
          workspaceId: targetWorkspaceId,
          agentId: targetAgentId,
          error,
        });
        recordPerfStep('agent.mainSession', 'ensure.error', ensureStartedAt, {
          traceId,
          workspaceId: targetWorkspaceId,
          agentId: targetAgentId,
          status: 'error',
          error: error instanceof Error ? error.message : String(error),
        });
        messageApi.error('打开主线会话失败');
        return undefined;
      } finally {
        setCreatingSession(false);
      }
    },
    [
      agentId,
      agents,
      isReadOnlyWorkspace,
      handleSelectSession,
      messageApi,
      resetMainSessionEnsureSuppression,
      resetHistoryPagination,
      resetCompaction,
      routeSelection.sessionId,
      workspaceId,
    ],
  );

  useEffect(() => {
    if (!workspaceId || !agentId || routeSelection.sessionId) return;
    if (consumeMainSessionEnsureSuppression()) {
      logChatDiag('main.ensure.effectSkipped.suppressed', {
        workspaceId,
        agentId,
        reason: 'session-not-found',
      });
      return;
    }
    if (selectedSessionId) {
      logChatDiag('main.ensure.effectSkipped.selectedSession', {
        workspaceId,
        agentId,
        selectedSessionId,
        sessionIdRef: sessionIdRef.current,
        mainSessionId,
        routeSessionId: routeSelection.sessionId,
        turns: turnsRef.current.length,
      });
      return;
    }
    void ensureAgentMainSession(workspaceId, agentId, {
      selectSession: !agentProjectionOwnsMainSession,
    });
  }, [
    agentId,
    agentProjectionOwnsMainSession,
    consumeMainSessionEnsureSuppression,
    ensureAgentMainSession,
    mainSessionId,
    routeSelection.sessionId,
    selectedSessionId,
    workspaceId,
  ]);

  // ── handleSetMainSession ──────────────────────────────────
  const handleSetMainSession = useCallback((sessionId: string) => {
    setMainSessionId(sessionId);
    setSessionCacheHitTokens(0);
    setSessionCacheMissTokens(0);
  }, []);

  // 持久 SSE：跟随当前会话生命周期自动切换。
  useEffect(() => {
    if (!selectedSessionId) {
      stopSessionEventStream();
      return;
    }
    // History/bootstrap owns the initial cursor. Opening SSE before it finishes
    // starts at sequence 0 and replays the entire event log on every refresh.
    if (historyLoading) {
      stopSessionEventStream();
      return;
    }
    // 投影会话（agent 主会话）同样订阅 canonical 流：主消息由 Agent 投影负责并
    // 在投影层按会话域过滤掉，但子代理事实只有这条通道（诊断 2026-10-06：
    // 此前这里 stopSessionEventStream + 连接层再拒绝，运行坞只剩「启动中 / 0 /
    // 0 / 暂无运行事件」的占位）。
    // 统一入口：游标未就绪时先 bootstrap（顺带装载 subAgentEvents 快照），
    // 绝不以 0 兜底开流。
    void ensureSessionEventStream(selectedSessionId);
    return () => {
      stopSessionEventStream();
    };
  }, [
    historyLoading,
    selectedSessionId,
    ensureSessionEventStream,
    stopSessionEventStream,
  ]);

  // ── handleRenameStart ──────────────────────────────────────
  const handleRenameStart = openRenameModal;

  // ── P2#7 Checkpoint：Fork — 从快照分支一个新会话并切换过去 ──
  const forkCheckpointToNewSession = useCallback(
    async (checkpoint: ChatCheckpoint) => {
      if (!workspaceId || !agentId || creatingSession) return undefined;
      setCreatingSession(true);
      try {
        const targetAgent = agents.find((item) => item.agentId === agentId);
        const templateId =
          targetAgent?.sourceTemplateId || `global:${agentId}`;
        const agName = targetAgent ? getAgentName(targetAgent) : agentId;
        const title = `分支 · ${checkpoint.label || '快照'}`;
        const session = await createSession(
          workspaceId,
          templateId,
          title,
          agName,
        );
        const forkedSessionId = session.sessionId;
        const seededTurns = checkpointSnapshotToTurns(checkpoint.turns);
        sessionIdRef.current = forkedSessionId;
        selectedSessionIdRef.current = forkedSessionId;
        forceNewSessionRef.current = false;
        // 服务端刚创建的分支会话：游标 0 是权威值（事件日志为空），随后走统一入口开流。
        updateSessionCursor(
          sessionEventCursorRef.current,
          { kind: 'snapshot', sessionId: forkedSessionId, sequence: 0, replace: true },
          lastSequenceNumRef,
        );
        latestTurnIdRef.current = null;
        messageIdToTurnIdRef.current.clear();
        activeMessageIdsRef.current.clear();
        completedTurnsRef.current.clear();
        resetCompaction();
        turnsRef.current = seededTurns;
        setTurns(seededTurns);
        setSelectedSessionId(forkedSessionId);
        setSessions((prev) => [
          toSessionListItem(session, title),
          ...prev,
        ]);
        // S3：分支会话是新建的（日志为空），上一步已把它的权威游标声明为 0；
        // 这里通过统一入口开流，不再有绕过游标准备的显式 cursor:0 调用。
        void ensureSessionEventStream(forkedSessionId);
        refreshSessions({ preserveSessionId: forkedSessionId });
        logChatDiag('checkpoint.fork.created', {
          checkpointId: checkpoint.checkpointId,
          sourceSessionId: checkpoint.sessionId,
          forkedSessionId,
          turnCount: seededTurns.length,
        });
        return forkedSessionId;
      } catch (error) {
        logChatDiag('checkpoint.fork.error', {
          checkpointId: checkpoint.checkpointId,
          error: error instanceof Error ? error.message : String(error),
        });
        messageApi.error('创建分支会话失败');
        return undefined;
      } finally {
        setCreatingSession(false);
      }
    },
    [
      agentId,
      agents,
      creatingSession,
      messageApi,
      refreshSessions,
      resetCompaction,
      setCreatingSession,
      setSelectedSessionId,
      setSessions,
      setTurns,
      ensureSessionEventStream,
      workspaceId,
    ],
  );

  const checkpointTimeline = useCheckpointTimeline({
    sessionId: selectedSessionId,
    workspaceId,
    agentId,
    turnsRef,
    setTurns,
    onForkCheckpoint: forkCheckpointToNewSession,
  });

  const { abortRef, sendMessage } = useMessageSend({
    identity: {
      ownerUserId,
      isReadOnlyWorkspace,
      workspaceId,
      agentId,
      agents,
      mainSessionId,
      routeSessionId: routeSelection.sessionId,
      sessionIdRef,
      selectedSessionIdRef,
      mainSessionIdRef,
      forceNewSessionRef,
      resetMainSessionEnsureSuppression,
    },
    turns: {
      loading,
      setLoading,
      loadingRef,
      turnsRef,
      setTurns,
      activeMessageIdsRef,
      messageIdToTurnIdRef,
      latestTurnIdRef,
      completedTurnsRef,
      setViewportScrollIntent,
    },
    sessions: {
      setMainSessionId,
      setSelectedSessionId,
      setSessions,
      refreshSessions,
    },
    stream: {
      ensureSessionEventStream,
      sessionEventCursorRef,
      lastSequenceNumRef,
      resetStreamCursorForSessionChange,
      replayMissedSessionEvents,
      replayMissedSessionEventsIfNeeded,
      reconcileCompletedSessionMessages,
      pendingDeltaRef,
      pendingThinkingRef,
      duplicateDeltaReplayOffsetRef,
      streamStartAtRef,
      prepareForNewMessage,
    },
    activity: {
      setAgentIdsWorking,
      messageIdToAgentIdsRef,
      sessionIdToAgentIdsRef,
    },
    feedback: {
      setError,
      messageApi,
      handleCompactCommand,
      // 提交未被受理时恢复草稿：输入框为空才回填，不覆盖用户新输入。
      restoreDraft: (text: string) => {
        setInputValue((current) => current || text);
      },
    },
    checkpoint: {
      captureBeforeTurn: checkpointTimeline.captureBeforeTurn,
    },
  });

  bindSendMessage(sendMessage);
  // P1#6：取消全部 → 中止在途 HTTP 请求（SSE 事件仍会补偿收尾）
  bindCancelAll(() => {
    abortRef.current?.abort();
    abortRef.current = null;
  });

  // ── handleExport ───────────────────────────────────────────
  const handleExport = useCallback(() => {
    if (turns.length === 0) {
      messageApi.info('无对话');
      return;
    }
    const md = turns
      .map((t) => {
        const blocks: string[] = [];
        if (t.userMessage.text.trim())
          blocks.push(
            `## User · ${dayjs(t.userMessage.timestamp).format('YYYY-MM-DD HH:mm:ss')}\n\n${t.userMessage.text}`,
          );
        const items = t.assistant.timelineItems ?? [];
        const thinking = items.filter((i) => i.type === 'thinking');
        const steps = items.filter((i) => i.type !== 'thinking');
        const rawThinking = getThinkingRawText(thinking);
        if (rawThinking) blocks.push(`## Reasoning\n\n${rawThinking}`);
        if (steps.length > 0) {
          const stepLines = steps
            .map((i) => {
              const detail = sanitizeProcessText(
                i.message || i.output || i.arguments,
                { maxLength: 240 },
              );
              return `- [${i.status || i.type}] ${detail || i.name || i.type}`;
            })
            .join('\n');
          if (stepLines) blocks.push(`## Steps\n\n${stepLines}`);
        }
        blocks.push(
          `## 智能体 · ${dayjs(t.userMessage.timestamp).format('YYYY-MM-DD HH:mm:ss')}\n\n${t.assistant.answerMarkdown}`,
        );
        return blocks.join('\n\n');
      })
      .join('\n\n---\n\n');
    const b = new Blob([md], { type: 'text/markdown;charset=utf-8' });
    const u = URL.createObjectURL(b);
    const a = document.createElement('a');
    a.href = u;
    a.download = `pudding-chat-${dayjs().format('YYYYMMDD-HHmmss')}.md`;
    a.click();
    URL.revokeObjectURL(u);
  }, [turns, messageApi]);

  // ── onDeleteTurn / onToggleReasoning ──────────────────────
  const onDeleteTurn = useCallback((turnId: string) => {
    setTurns((p) => p.filter((t) => t.turnId !== turnId));
  }, []);

  const onToggleReasoning = useCallback((turnId: string, itemId: string) => {
    setTurns((prev) =>
      prev.map((t) =>
        t.turnId === turnId
          ? {
              ...t,
              assistant: {
                ...t.assistant,
                timelineItems: (t.assistant.timelineItems ?? []).map((item) =>
                  item.id === itemId
                    ? { ...item, collapsed: !item.collapsed }
                    : item,
                ),
              },
            }
          : t,
      ),
    );
  }, []);

  // ── derived ────────────────────────────────────────────────
  const groups = useMemo(
    () =>
      groupSessions(sessions).map((g) => ({
        ...g,
        items: g.items.map((s) => ({
          ...s,
          unreadCount: sessionUnreadCounts[s.sessionId] || undefined,
        })),
      })),
    [sessions, sessionUnreadCounts],
  );
  const tLimit = latestUsage?.contextWindowTokens ?? 0;
  const tUsed = latestUsage?.totalTokens ?? 0;
  const tPct =
    tLimit > 0 ? Math.min(100, Math.round((tUsed / tLimit) * 100)) : 0;

  const cacheTotalTokens = sessionCacheHitTokens + sessionCacheMissTokens;
  const cacheHitRate =
    cacheTotalTokens > 0
      ? Math.round((sessionCacheHitTokens / cacheTotalTokens) * 100)
      : undefined;
  const subAgentDockSessionId = resolveSubAgentDockSessionId(
    selectedSessionId,
    mainSessionId,
  );
  const visibleSubAgentCards = useMemo(
    () => filterSubAgentCardsForSession(subAgentCards, subAgentDockSessionId),
    [subAgentCards, subAgentDockSessionId],
  );
  const visibleTurns = useMemo(
    () => mergeCompactionLifecycleTurns(turns),
    [mergeCompactionLifecycleTurns, turns],
  );

  // Keep the sidebar actions stable while tokens arrive in the conversation.
  const updateAgentInList = useCallback((agent: WorkspaceAgentDto) => {
    setAgents(list => list.map(item => item.agentId === agent.agentId ? { ...item, ...agent } : item));
  }, [setAgents]);
  const removeAgentFromList = useCallback((agentId: string) => {
    setAgents(list => list.filter(item => item.agentId !== agentId));
  }, [setAgents]);

  return {
    workspaces,
    workspaceId,
    selectedWorkspace,
    isReadOnlyWorkspace,
    workspaceLoading,
    setWorkspaceId,
    setWorkspaces,
    agents,
    agentId,
    agentLoading,
    setAgentId,
    addCreatedAgent: (agent: WorkspaceAgentDto) =>
      setAgents((previous) => [...previous.filter((a) => a.agentId !== agent.agentId), agent]),
    updateAgentInList,
    removeAgentFromList,
    selectedAgent,
    sidebarOpen,
    setSidebarOpen,
    sessions,
    selectedSessionId,
    sessionsLoading,
    groups,
    turns: visibleTurns,
    chatInteractionRuntimeEvents,
    historyLoading,
    hasMoreMessages,
    loadingMore,
    inputValue,
    setInputValue,
    pendingSkills,
    setPendingSkills,
    reasoningEffort,
    setReasoningEffort,
    loading: executionLoading,
    workingAgentIds,
    interactionQueue,
    error,
    setError,
    latestUsage,
    latestTurnTimings,
    tLimit,
    tUsed,
    tPct,
    mainSessionId,
    sessionCacheHitTokens,
    sessionCacheMissTokens,
    cacheHitRate,
    compactionStatus,
    handleCompactCommand,
    permissionMode,
    setPermissionMode,
    checkpoints: checkpointTimeline.checkpoints,
    checkpointTimelineOpen: checkpointTimeline.timelineOpen,
    setCheckpointTimelineOpen: checkpointTimeline.setTimelineOpen,
    restoreCheckpoint: checkpointTimeline.restoreCheckpoint,
    forkCheckpoint: checkpointTimeline.forkCheckpoint,
    deleteCheckpoint: checkpointTimeline.deleteCheckpoint,
    clearAllCheckpoints: checkpointTimeline.clearAllCheckpoints,
    restoredCheckpointId: checkpointTimeline.restoredCheckpointId,
    clearRestoredMarker: checkpointTimeline.clearRestoredMarker,
    handleSetMainSession,
    subAgentCards: visibleSubAgentCards,
    getTurnProjection,
    sessionUnreadCounts,
    startWorkspaceNotificationStream,
    stopWorkspaceNotificationStream,
    clearSessionUnread,
    createSceneOpen,
    setCreateSceneOpen,
    createSceneLoading,
    createSceneForm,
    renameModalOpen,
    setRenameModalOpen,
    renameTitle,
    setRenameTitle,
    renameSessionId,
    handleSelectSession,
    handleDeleteSession,
    handleArchiveSession,
    handleRenameStart,
    handleRenameSubmit,
    ensureAgentMainSession,
    sendMessage,
    viewportScrollIntent,
    clearViewportScrollIntent,
    submitInteraction,
    submitSteeringInteraction,
    enqueueInteraction,
    updateQueuedInteraction,
    deleteQueuedInteraction,
        sendQueuedInteractionNow,
    steerQueuedInteraction,
    reorderQueuedInteraction,
    stopQueue,
    requestActiveTurnCancel,
    handleKeyDown,
    loadMoreMessages,
    resetConversation,
    handleExport,
    onDeleteTurn,
    onToggleReasoning,
    messageListRef,
    listEndRef,
    abortRef,
    formatTime,
    getStepTone,
    assistantStatusLabel,
    getAgentName,
    stringToColor,
    wsOpts,
    agOpts,
    creatingSession,
    reconnectCountRef,
    reconnectCount,
    connectionState,
  };
}
