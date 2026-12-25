// ── ChatPage 壳：路由入口，组装布局 + 模态框 ────────────────

import { history, useLocation, useModel } from '@umijs/max';
import { App, ConfigProvider, Form, Input, Modal } from 'antd';
import React, {
  useCallback,
  useEffect,
  useMemo,
  useRef,
  useState,
} from 'react';
import {
  createWorkspace,
  deleteWorkspaceAgent,
  getWorkspaceAgent,
  listTeams,
  listWorkspaceAgents,
  listWorkspaces,
  updateWorkspaceAgent,
  type WorkspaceAgentDto,
} from '@/services/platform/api';
import { recordPerfStep } from '@/utils/perfEventRuntime';
import {
  buildCreateProjectBasePathPayload,
  extractApiErrorMessage,
} from '@/components/WorkspacePathPicker/pathValidation';
import { WorkspaceAccessGuard } from '@/components/WorkspaceAccessGuard';
import {
  buildChatPath,
  buildChatPathWithQuery,
  parseWorkspaceRouteContext,
} from '@/utils/workspaceNavigation';
import { shouldIgnoreAgentContactClick } from './agentMainSessionSelection';
import { getAgentConversation, getAgentConversationFromSnapshot, listAgentStatuses } from './client/agentChatApi';
import { getConversationHistory, getConversationMessageContent } from './client/conversationOpenApi';
import { conversationNeedsProjectionCatchUp } from './client/chatClientStore';
import { isAgentClientArchitectureEnabled } from './client/featureFlag';
import { createIndexedDbAgentChatCache } from './client/localCache';
import type { AgentStatusProjection } from './client/types';
import ChatLayout from './components/ChatLayout';
import { CompactionRetryContext } from './components/CompactionCard';
import { UiSubmissionProvider } from './uiSubmission/UiSubmissionContext';
import { ShellBridgeHost } from './integration/ShellBridgeHost';
import { buildUiSubmission } from './panel/submission';
import type { ContextMenuState } from './components/ContextMenu';
import { useAgentChatClient } from './hooks/useAgentChatClient';
import { useChatState } from './hooks/useChatState';
import { useTtsPlayer } from './hooks/useTtsPlayer';
import { useTurnSurfaceStore } from './hooks/useTurnSurfaceStore';
import {
  savePinnedMessage,
  summarizePinnedMessage,
} from './utils/pinnedMessage';

const AgentCreateDrawer = React.lazy(() => import('./components/AgentCreateDrawer'));
// 路径选择器仅在「新建工作空间」弹窗打开时才需要，懒加载以保持 chat 首屏 bundle 预算
const WorkspacePathFormItems = React.lazy(() =>
  import('@/components/WorkspacePathPicker').then((m) => ({ default: m.WorkspacePathFormItems })),
);
const AgentQuickEditDrawer =
  process.env.NODE_ENV === 'test'
    ? (require('./components/AgentQuickEditDrawer')
        .default as typeof import('./components/AgentQuickEditDrawer').default)
    : React.lazy(() => import('./components/AgentQuickEditDrawer'));
const QuickSettingsModal = React.lazy(() => import('@/components/QuickSettings/QuickSettingsModal'));
const loadContextMenu = () => import('./components/ContextMenu');
type ProjectedAgentStatus = Pick<AgentStatusProjection, 'status' | 'summary'>;
const ContextMenu =
  process.env.NODE_ENV === 'test'
    ? (require('./components/ContextMenu')
        .default as typeof import('./components/ContextMenu').default)
    : React.lazy(loadContextMenu);

/** 浅比较两个 Record 是否内容相同（用于避免轮询状态创建新引用导致下游重渲染） */
function shallowEqualRecord(
  a: Record<string, unknown>,
  b: Record<string, unknown>,
): boolean {
  const keysA = Object.keys(a);
  const keysB = Object.keys(b);
  if (keysA.length !== keysB.length) return false;
  for (const key of keysA) {
    if (!(key in b)) return false;
    const va = a[key];
    const vb = b[key];
    if (va === vb) continue;
    if (
      typeof va === 'object' &&
      typeof vb === 'object' &&
      va !== null &&
      vb !== null
    ) {
      if (JSON.stringify(va) !== JSON.stringify(vb)) return false;
    } else {
      return false;
    }
  }
  return true;
}

const ChatPageContent: React.FC<{
  currentUser?: API.CurrentUser;
  location: { search: string };
  guardReadOnly?: boolean;
}> = ({ currentUser, location, guardReadOnly = false }) => {
  const useAgentClientArchitecture = useMemo(
    isAgentClientArchitectureEnabled,
    [],
  );
  const { message: messageApi } = App.useApp();
  const agentChatCache = useMemo(() => createIndexedDbAgentChatCache(), []);
  const agentChatApi = useMemo(
    () => ({
      listStatuses: listAgentStatuses,
      getConversation: getAgentConversation,
      getConversationFromSnapshot: getAgentConversationFromSnapshot,
      getHistoryPage: (
        conversationId: string,
        beforeCreatedAt: number | null,
        beforeMessageId: string | null,
        limit: number,
        signal?: AbortSignal,
      ) =>
        getConversationHistory(conversationId, {
          beforeCreatedAt,
          beforeMessageId,
          limit,
          signal,
        }),
      getMessageContent: getConversationMessageContent,
    }),
    [],
  );
  const agentClient = useAgentChatClient({
    cache: agentChatCache,
    api: agentChatApi,
    ownerUserId: currentUser?.userid || currentUser?.name,
  });
  const chat = useChatState(location.search, {
    agentProjectionOwnsMainSession: useAgentClientArchitecture,
    projectedConversation: agentClient.snapshot.conversation,
    onProjectionOwnedMainEvent: (event) => {
      const { workspaceId, agentId } = agentClient.snapshot;
      if (workspaceId && agentId) {
        agentClient.applyLiveEvent(workspaceId, agentId, event);
      }
    },
    resolveProjectionCursor: (sessionId) => {
      const conversation = agentClient.snapshot.conversation;
      return conversation?.mainSessionId === sessionId
        ? conversation.eventCursor
        : null;
    },
  });
  const [createLoading, setCreateLoading] = useState(false);
  const [createKind, setCreateKind] = useState<'builtin' | 'cli' | 'mcp'>('builtin');
  const [createAgentWorkspace, setCreateAgentWorkspace] = useState<string>();
  const [editingAgent, setEditingAgent] = useState<WorkspaceAgentDto | null>(null);
  const [quickSettingsOpen, setQuickSettingsOpen] = useState(false);
  useEffect(() => {
    setCreateAgentWorkspace(undefined);
    setEditingAgent(null);
    setQuickSettingsOpen(false);
  }, [chat.workspaceId]);
  useEffect(() => {
    const params = new URLSearchParams(location.search);
    if (!chat.workspaceId || params.get('workspaceId') !== chat.workspaceId) return undefined;
    if (params.has('externalChat')) {
      const oldId = params.get('externalChat');
      let active = true;
      listWorkspaceAgents(chat.workspaceId).then(agents => {
        if (!active) return;
        const matches = agents.filter(a => a.cliDriver && a.cliInstallationId === oldId);
        const target = agents.find(a => a.agentId === oldId) ?? (matches.length === 1 ? matches[0] : undefined);
        const url = new URL(window.location.href);
        url.searchParams.delete('externalChat');
        url.searchParams.delete('sessionId');
        if (target) url.searchParams.set('agentId', target.agentId);
        else url.searchParams.set('createLocalCli', '1');
        window.location.replace(url);
      }).catch(() => { if (active) messageApi.error('读取工作区通讯录失败，请刷新重试'); });
      return () => { active = false; };
    } else if (params.get('createLocalCli') === '1') {
      setCreateKind('cli');
      setCreateAgentWorkspace(chat.workspaceId);
      params.delete('createLocalCli');
      history.replace(buildChatPathWithQuery({ workspaceId: chat.workspaceId }, params.toString()));
    }
    return undefined;
  }, [chat.workspaceId, location.search, messageApi]);
  const agentSwitchSeqRef = useRef(0);
  const projectedStatusesRef = useRef<Record<string, ProjectedAgentStatus>>({});
  const projectedAgentStatuses = useMemo(() => {
    if (!useAgentClientArchitecture)
      return {} as Record<string, ProjectedAgentStatus>;
    const next = Object.fromEntries(
      agentClient.snapshot.statuses.map((status) => [
        status.agentId,
        { status: status.status, summary: status.summary },
      ]),
    ) as Record<string, ProjectedAgentStatus>;
    // 与上次结果做深度比较，内容未变则返回旧引用避免下游重渲染
    const prev = projectedStatusesRef.current;
    if (prev && shallowEqualRecord(prev, next)) return prev;
    projectedStatusesRef.current = next;
    return next;
  }, [agentClient.snapshot.statuses, useAgentClientArchitecture]);
  const projectedConversation =
    useAgentClientArchitecture &&
    agentClient.snapshot.workspaceId === chat.workspaceId &&
    agentClient.snapshot.agentId === chat.agentId &&
    (!chat.selectedSessionId || agentClient.snapshot.conversation?.mainSessionId === chat.selectedSessionId)
      ? agentClient.snapshot.conversation
      : null;
  // 行为链重构（2026-08-24）：完成 turn 的过程明细懒水合进 TurnSurfaceStore，
  // 终态/刷新后 reasoning/tool/delegation 轨迹从同一事件流重建；live 投影
  // （useChatState getTurnProjection）作为无 surface 时的回退。
  const turnSurface = useTurnSurfaceStore({
    workspaceId: chat.workspaceId,
    agentId: chat.agentId,
    conversationView: projectedConversation,
  });
  const getTurnProjectionWithSurface = useCallback(
    (turnId: string) =>
      turnSurface.getSurfaceProjection(turnId) ??
      chat.getTurnProjection(turnId),
    // 依赖 surface.revision：agent-client 架构下 SSE 关闭会让
    // chat.getTurnProjection 身份恒定，若组合函数也恒定，MessageRow 的
    // memo 比较器会判定 props 未变，水合完成后气泡永不重渲染。
    [turnSurface.getSurfaceProjection, turnSurface.revision, chat.getTurnProjection],
  );
  const selectedAgentStatus = useMemo(
    () =>
      agentClient.snapshot.statuses.find(
        (status) => status.agentId === chat.agentId,
      ),
    [agentClient.snapshot.statuses, chat.agentId],
  );

  useEffect(() => {
    if (!useAgentClientArchitecture || !chat.workspaceId) return;
    void agentClient.refreshStatuses(chat.workspaceId);
  }, [
    agentClient.refreshStatuses,
    chat.workspaceId,
    useAgentClientArchitecture,
  ]);

  useEffect(() => {
    if (!useAgentClientArchitecture || !chat.workspaceId) return;
    const workspaceId = chat.workspaceId;
    const timer = window.setInterval(() => {
      void agentClient.syncStatuses(workspaceId);
    }, 3000);
    return () => window.clearInterval(timer);
  }, [agentClient.syncStatuses, chat.workspaceId, useAgentClientArchitecture]);

  useEffect(() => {
    if (!useAgentClientArchitecture || !chat.workspaceId || !chat.agentId)
      return;
    void agentClient.selectAgent(chat.workspaceId, chat.agentId);
  }, [
    agentClient.selectAgent,
    chat.agentId,
    chat.workspaceId,
    useAgentClientArchitecture,
  ]);

  useEffect(() => {
    if (!useAgentClientArchitecture || !chat.workspaceId || !chat.agentId)
      return;
    const isActive =
      projectedConversation?.activeRun ||
      conversationNeedsProjectionCatchUp(projectedConversation) ||
      selectedAgentStatus?.status === 'running' ||
      selectedAgentStatus?.status === 'waiting';
    // SSE 已把活动 Turn 正文/过程缝入 Store 时，健康期降级旧整页轮询到 5s；
    // 终态仍需一次有界快照校正来物化消息行，因此终态 Run 保持 1.2s 档位。
    const liveRecentlyActive =
      agentClient.snapshot.lastLiveEventAt !== null &&
      Date.now() - agentClient.snapshot.lastLiveEventAt < 10_000;
    const liveActiveRunRunning =
      projectedConversation?.activeRun?.status === 'running';
    const liveConnected = chat.connectionState === 'connected';
    // 阶段 D3c：健康 SSE 连接下不再整页轮询；仅活动 Turn 保留 5s 有界校正、
    // 终态后保留 1.2s 一次快照物化，物化完成后 isActive=false 即停止。
    if (!isActive && liveConnected) return;
    const intervalMs =
      isActive && !(liveConnected || (liveRecentlyActive && liveActiveRunRunning))
        ? 1200
        : 5000;
    const timer = window.setInterval(() => {
      void agentClient.syncSelectedAgent();
    }, intervalMs);
    return () => window.clearInterval(timer);
  }, [
    agentClient.syncSelectedAgent,
    chat.agentId,
    chat.workspaceId,
    chat.connectionState,
    projectedConversation?.activeRun,
    projectedConversation?.activeRun?.status,
    selectedAgentStatus?.status,
    agentClient.snapshot.lastLiveEventAt,
    useAgentClientArchitecture,
  ]);

  // T-201: 工作区通知 SSE — 页面级，跟随 workspaceId 自动启停
  useEffect(() => {
    if (chat.workspaceId) {
      chat.startWorkspaceNotificationStream(chat.workspaceId);
    }
    return () => {
      chat.stopWorkspaceNotificationStream();
    };
  }, [
    chat.workspaceId,
    chat.startWorkspaceNotificationStream,
    chat.stopWorkspaceNotificationStream,
  ]);

  // ── 右键菜单状态 ──────────────────────────────────────────
  const [contextMenu, setContextMenu] = useState<ContextMenuState>({
    visible: false,
    x: 0,
    y: 0,
    turnId: '',
    role: 'user',
    content: '',
  });
  const tts = useTtsPlayer(chat.selectedSessionId ?? undefined);

  const handleContextMenu = useCallback(
    (
      e: React.MouseEvent,
      turnId: string,
      role: 'user' | 'assistant',
      content: string,
    ) => {
      e.preventDefault();
      void loadContextMenu();
      setContextMenu({
        visible: true,
        x: e.clientX,
        y: e.clientY,
        turnId,
        role,
        content,
      });
    },
    [],
  );

  const closeContextMenu = useCallback(() => {
    setContextMenu((prev) => ({ ...prev, visible: false }));
  }, []);

  // ── 右键菜单回调 ──────────────────────────────────────────
  const inputValueRef = useRef(chat.inputValue);
  inputValueRef.current = chat.inputValue;

  const ctxCallbacks = useMemo(
    () => ({
      onCopy: async (turnId: string) => {
        const turn = chat.turns.find((t) => t.turnId === turnId);
        const text =
          contextMenu.content ||
          (turn
            ? contextMenu.role === 'user'
              ? turn.userMessage.text
              : turn.assistant.answerMarkdown
            : '');
        if (!text) return;
        try {
          await navigator.clipboard.writeText(text);
          messageApi.success('已复制');
          closeContextMenu();
        } catch {
          messageApi.error('复制失败，请手动复制');
        }
      },
      onQuote: (turnId: string) => {
        const turn = chat.turns.find((t) => t.turnId === turnId);
        const text =
          contextMenu.content ||
          (turn
            ? contextMenu.role === 'user'
              ? turn.userMessage.text
              : turn.assistant.answerMarkdown
            : '');
        if (!text) return;

        // 结构化引用格式：消息ID + 摘要（截取前三行）
        const dbMessageId = turn?.userMessage.dbMessageId;
        const previewLines = text.split('\n').slice(0, 3).join('\n');
        const lines = [
          dbMessageId
            ? `> 消息ID：${dbMessageId}`
            : `> 消息ID：请通过Query Session Log查询 turnId=${turnId}`,
          '> 请通过Query Session Log工具获取原始信息',
          `> 摘要：${previewLines.length > 120 ? previewLines.substring(0, 120) + '…' : previewLines}`,
        ];
        const quote = lines.join('\n') + '\n';
        const currentInput = inputValueRef.current;
        chat.setInputValue(currentInput ? currentInput + '\n' + quote : quote);
      },
      onDelete: (turnId: string) => {
        chat.onDeleteTurn(turnId);
      },
      onSpeak: (turnId: string) => {
        const turn = chat.turns.find((t) => t.turnId === turnId);
        const text = turn?.assistant?.answerMarkdown || contextMenu.content;
        if (text) {
          tts.speak(text);
          closeContextMenu();
        }
      },
      onRerun: (turnId: string) => {
        const turn = chat.turns.find((t) => t.turnId === turnId);
        if (turn) {
          chat.setInputValue(turn.userMessage.text);
        }
      },
      /* #10：原本还有一项 onEditAndRerun（菜单标签「修改指令并重跑」），
         其实现与 onRerun 逐字相同、并不存在任何「重跑」，已合并删除。 */
      onAddToMemory: (_turnId: string) => {
        messageApi.info('「加入记忆」尚未实现');
      },
      onPin: (turnId: string) => {
        const turn = chat.turns.find((t) => t.turnId === turnId);
        const text =
          contextMenu.content ||
          (turn
            ? contextMenu.role === 'user'
              ? turn.userMessage.text
              : turn.assistant.answerMarkdown
            : '');
        if (!text) return;
        savePinnedMessage({
          messageId:
            contextMenu.role === 'user'
              ? turn?.userMessage.dbMessageId
              : undefined,
          turnId,
          preview: summarizePinnedMessage(text),
          fullText: text,
          pinnedAt: Date.now(),
        });
        messageApi.success('已钉住');
        closeContextMenu();
      },
      onBranch: (_turnId: string) => {
        // #10：原为空 TODO，点击毫无反应 ⇒ 至少给出明确反馈，不再静默。
        messageApi.info('「从这里创建分支」尚未实现');
      },
    }),
    [
      chat.turns,
      contextMenu.content,
      contextMenu.role,
      chat.setInputValue,
      chat.onDeleteTurn,
      closeContextMenu,
      messageApi,
      tts.speak,
    ],
  );

  // ── 内联操作回调 ──────────────────────────────────────────
  const handleRerunTurn = useCallback(
    (turnId: string) => {
      const turn = chat.turns.find((t) => t.turnId === turnId);
      if (turn) {
        chat.setInputValue(turn.userMessage.text);
      }
    },
    [chat.turns, chat.setInputValue],
  );

  const handlePinTurn = useCallback(
    (turnId: string) => {
      const turn = chat.turns.find((t) => t.turnId === turnId);
      const text =
        turn?.assistant.answerMarkdown || turn?.userMessage.text || '';
      if (!turn || !text.trim()) return;
      savePinnedMessage({
        turnId,
        preview: summarizePinnedMessage(text),
        fullText: text,
        pinnedAt: Date.now(),
      });
      messageApi.success('已钉住');
    },
    [chat.turns, messageApi],
  );

  const handleCreateWorkspace = useCallback(async () => {
    try {
      const v = await chat.createSceneForm.validateFields();
      setCreateLoading(true);
      const teams = await listTeams();
      const tid = teams[0]?.teamId;
      if (!tid) {
        chat.setError('无可用分组');
        return;
      }
      const wsId =
        (v.name
          .trim()
          .toLowerCase()
          .replace(/[^a-z0-9]+/g, '-')
          .replace(/^-+|-+$/g, '')
          .slice(0, 48) || 'ws') +
        '-' +
        Date.now().toString().slice(-6);
      await createWorkspace({
        workspaceId: wsId,
        teamId: tid,
        name: v.name,
        teamAccessPolicy: 'Write',
        companyAccessPolicy: 'None',
        ...buildCreateProjectBasePathPayload(v),
      });
      const items = await listWorkspaces();
      chat.setWorkspaces(items);
      const nextWid = items[items.length - 1]?.workspaceId;
      chat.setWorkspaceId(nextWid);
      const sessionId = await chat.resetConversation(nextWid);
      history.replace(buildChatPath({ workspaceId: nextWid, sessionId }));
      chat.setCreateSceneOpen(false);
    } catch (e: unknown) {
      if (e && typeof e === 'object' && 'errorFields' in e) return;
      chat.setError(extractApiErrorMessage(e, '创建工作区失败'));
    } finally {
      setCreateLoading(false);
    }
  }, [chat]);

  // ── 布局回调（提取为 useCallback 以避免每次 render 破坏子组件 memo）──
  const handleToggleSidebar = useCallback(() => {
    chat.setSidebarOpen(!chat.sidebarOpen);
  }, [chat.setSidebarOpen, chat.sidebarOpen]);

  const handleNewSession = useCallback((targetAgentId?: string) => {
    const agentId = typeof targetAgentId === 'string' ? targetAgentId : chat.agentId;
    agentSwitchSeqRef.current++;
    if (agentId !== chat.agentId) chat.setAgentId(agentId);
    void (async () => {
      history.replace(
        buildChatPathWithQuery(
          {
            workspaceId: chat.workspaceId,
            agentId,
            sessionId: null,
          },
          location.search,
        ),
      );
      await chat.resetConversation(chat.workspaceId, agentId);
      // 主会话不暴露 sessionId 到 URL — 后端通过 "main" sentinel 解析
    })();
  }, [chat.workspaceId, chat.agentId, chat.setAgentId, chat.resetConversation, location.search]);

  const handleSelectSession = useCallback(
    (sessionId: string) => {
      agentSwitchSeqRef.current++;
      const session = chat.sessions.find((item) => item.sessionId === sessionId);
      const ownerAgentId = session?.agentInstanceId || (session?.principalKind === 'agent' ? session.principalId : undefined) || chat.agentId;
      if (ownerAgentId && ownerAgentId !== chat.agentId) chat.setAgentId(ownerAgentId);
      history.replace(
        buildChatPathWithQuery(
          { workspaceId: chat.workspaceId, agentId: ownerAgentId, sessionId },
          location.search,
        ),
      );
      void chat.handleSelectSession(sessionId, { agentId: ownerAgentId });
    },
    [chat.workspaceId, chat.agentId, chat.sessions, chat.setAgentId, chat.handleSelectSession, location.search],
  );

  const handleWorkspaceChange = useCallback(
    (v: string | undefined) => {
      if (!v) return;
      chat.setWorkspaceId(v);
      history.replace(
        buildChatPathWithQuery(
          { workspaceId: v, agentId: null, sessionId: null },
          location.search,
        ),
      );
    },
    [chat.setWorkspaceId, location.search],
  );

  const handleAgentChange = useCallback(
    (selection: string | WorkspaceAgentDto | undefined) => {
      const v = typeof selection === 'string' ? selection : selection?.agentId;
      if (!v) return;
      if (
        shouldIgnoreAgentContactClick({
          clickedAgentId: v,
          currentAgentId: chat.agentId,
          selectedSessionId: chat.selectedSessionId,
          mainSessionId:
            chat.mainSessionId ?? chat.selectedAgent?.mainSessionId,
          turnCount: chat.turns.length,
        })
      )
        return;
      const switchStartedAt = performance.now();
      const traceId = `agent-switch-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 8)}`;
      const switchSeq = agentSwitchSeqRef.current + 1;
      agentSwitchSeqRef.current = switchSeq;
      recordPerfStep('agent.switch', 'click', switchStartedAt, {
        traceId,
        workspaceId: chat.workspaceId,
        fromAgentId: chat.agentId,
        agentId: v,
        selectedSessionId: chat.selectedSessionId,
        turnCount: chat.turns.length,
      });
      const commitStartedAt = performance.now();
      chat.setAgentId(v);
      // 主会话不暴露 sessionId 到 URL — 后端通过 "main" sentinel 解析实际 session
      history.replace(
        buildChatPathWithQuery(
          { workspaceId: chat.workspaceId, agentId: v, sessionId: null },
          location.search,
        ),
      );
      recordPerfStep(
        'agent.switch',
        'route.optimisticReplace',
        commitStartedAt,
        {
          traceId,
          workspaceId: chat.workspaceId,
          agentId: v,
        },
      );
      void (async () => {
        const ensureStartedAt = performance.now();
        const sessionId = await chat.ensureAgentMainSession(
          chat.workspaceId,
          selection,
          {
            isCurrent: () => agentSwitchSeqRef.current === switchSeq,
            selectSession: !useAgentClientArchitecture,
          },
        );
        recordPerfStep('agent.switch', 'mainSession.ensure', ensureStartedAt, {
          traceId,
          workspaceId: chat.workspaceId,
          agentId: v,
          sessionId: sessionId ?? null,
          selectSession: !useAgentClientArchitecture,
          status: agentSwitchSeqRef.current === switchSeq ? 'ok' : 'stale',
        });
        if (agentSwitchSeqRef.current !== switchSeq) {
          recordPerfStep('agent.switch', 'switch.stale', switchStartedAt, {
            traceId,
            workspaceId: chat.workspaceId,
            agentId: v,
            status: 'stale',
          });
          return;
        }
        const finalizeStartedAt = performance.now();
        // 主会话不暴露 sessionId 到 URL
        history.replace(
          buildChatPathWithQuery(
            { workspaceId: chat.workspaceId, agentId: v, sessionId: null },
            location.search,
          ),
        );
        recordPerfStep(
          'agent.switch',
          'route.finalReplace',
          finalizeStartedAt,
          {
            traceId,
            workspaceId: chat.workspaceId,
            agentId: v,
            sessionId: sessionId ?? null,
          },
        );
        recordPerfStep('agent.switch', 'switch.finish', switchStartedAt, {
          traceId,
          workspaceId: chat.workspaceId,
          agentId: v,
          sessionId: sessionId ?? null,
        });
      })();
    },
    [
      chat.agentId,
      chat.selectedSessionId,
      chat.mainSessionId,
      chat.selectedAgent,
      chat.turns.length,
      chat.workspaceId,
      chat.setAgentId,
      chat.ensureAgentMainSession,
      useAgentClientArchitecture,
      location.search,
    ],
  );

  const handleCreateWorkspaceClick = useCallback(() => {
    chat.createSceneForm.resetFields();
    chat.setCreateSceneOpen(true);
  }, [chat.createSceneForm, chat.setCreateSceneOpen]);

  const handleSend = useCallback((draft: string, metadata?: Record<string, string>) => {
    const t = draft.trim();
    // 空文本但已选技能时仍应发出：技能提示由 chat 的出站装饰并入（见 useChatState），
    // 此处只负责判定“有没有东西可发”。
    if (!t && chat.pendingSkills.length === 0) return;
    chat.setInputValue('');
    // 与 handleSendWithMetadata 同链：兜底路径也必须透传 metadata，
    // 否则思考强度等产品级选择会在他处静默丢失。
    void chat.submitInteraction(t, metadata ? { metadata } : undefined);
  }, [
    chat.setInputValue,
    chat.submitInteraction,
    chat.pendingSkills.length,
  ]);

  const handleSendWithMetadata = useCallback(
    async (
      content: string,
      metadata?: Record<string, string>,
      imageParts?: { type: 'image'; artifactId: string; detail?: 'original' | 'low' | 'high' | 'auto' }[],
    ) => {
      const text = content.trim();
      // 同上：技能提示由出站装饰并入，这里不拼接。
      if (
        !text &&
        chat.pendingSkills.length === 0 &&
        !(imageParts && imageParts.length > 0)
      ) {
        return;
      }
      chat.setInputValue('');
      await chat.submitInteraction(text, { metadata, imageParts });
    },
    [chat.setInputValue, chat.submitInteraction, chat.pendingSkills.length],
  );

  const handleStop = useCallback(() => {
    // 1) 中断本地在途提交（202 受理前）；
    // 2) 已受理的执行向服务端请求协作取消（ADR-059），由 turn.cancelled 投影确认。
    chat.abortRef.current?.abort();
    void chat.requestActiveTurnCancel();
  }, [chat.abortRef, chat.requestActiveTurnCancel]);

  /** 运行中把草稿补充给当前 Turn（与 Ctrl/Cmd+Enter 同链）；受理才清空草稿。 */
  const handleSteerCurrent = useCallback(
    async (text: string): Promise<boolean> => {
      const trimmed = text.trim();
      if (!trimmed) return false;
      const accepted = await chat.submitSteeringInteraction(trimmed);
      if (accepted) {
        chat.setInputValue('');
      } else {
        chat.setInputValue((current) => current || trimmed);
      }
      return accepted;
    },
    [chat.setInputValue, chat.submitSteeringInteraction],
  );

  const handleToggleAgentEnabled = useCallback(
    async (target: WorkspaceAgentDto) => {
      if (!chat.workspaceId) return;
      try {
        const full = await getWorkspaceAgent(chat.workspaceId, target.agentId);
        const updated = await updateWorkspaceAgent(chat.workspaceId, target.agentId, {
          name: full.name,
          description: full.description,
          isEnabled: !target.isEnabled,
          preferredProviderId: full.preferredProviderId,
          preferredModelId: full.preferredModelId,
          maxRounds: full.maxRounds,
          maxToolCallsTotal: full.maxToolCallsTotal,
          avatarId: full.avatarId,
          avatarUrl: full.avatarUrl,
        });
        chat.updateAgentInList({
          ...updated,
          cliDriver: updated.cliDriver ?? target.cliDriver,
          cliInstallationId: updated.cliInstallationId ?? target.cliInstallationId,
        });
        messageApi.success(updated.isEnabled ? '智能体已启用' : '智能体已停用');
      } catch {
        messageApi.error('操作失败，请稍后重试');
      }
    },
    [chat.workspaceId, chat.updateAgentInList, messageApi],
  );

  const handleDeleteAgent = useCallback(
    async (target: WorkspaceAgentDto) => {
      if (!chat.workspaceId) return;
      try {
        await deleteWorkspaceAgent(chat.workspaceId, target.agentId);
        chat.removeAgentFromList(target.agentId);
        if (chat.agentId === target.agentId) {
          const fallback = chat.agents.find(
            (a) => a.agentId !== target.agentId && a.isEnabled && !a.isFrozen,
          );
          handleAgentChange(fallback?.agentId);
        }
        messageApi.success(`已删除「${target.name || target.agentId}」`);
      } catch {
        messageApi.error('删除失败，请稍后重试');
      }
    },
    [chat.workspaceId, chat.agentId, chat.agents, chat.removeAgentFromList, handleAgentChange, messageApi],
  );

  const handleClearError = useCallback(() => {
    chat.setError(null);
  }, [chat.setError]);

  const isReadOnlyWorkspace = guardReadOnly || chat.isReadOnlyWorkspace;

  return (
    <UiSubmissionProvider
      onSubmit={(payload) => {
        // 回填到输入框而不是直接发送：提交内容可能需要补一句说明，
        // 也避免误触发送。用函数式 setter —— 闭包里的 chat.inputValue 是旧的。
        const text = buildUiSubmission(payload);
        chat.setInputValue((prev) => (prev ? `${prev}\n${text}` : text));
      }}
    >
      <>
      {/* 外壳桥：文档面板打开时通知原生收起工具面板；反之亦然。
          没挂 WebView2（浏览器开发）时它整体是 no-op。 */}
      <ShellBridgeHost />
      <CompactionRetryContext.Provider value={chat.handleCompactCommand}>
      {/* StudioProvider is keyed by workspace. Avoid mounting an empty workspace
          only to discard the entire sidebar, timeline and composer on selection. */}
      {!chat.workspaceId && chat.workspaceLoading ? (
        <div role="status" className="ps-workspace-loading">正在打开工作区…</div>
      ) : (
      <ChatLayout
        historyId={new URLSearchParams(location.search).get("sessionId") || undefined}
        sidebarOpen={chat.sidebarOpen}
        onToggleSidebar={handleToggleSidebar}
        sessionsLoading={chat.sessionsLoading}
        groups={chat.groups}
        selectedSessionId={chat.selectedSessionId}
        mainSessionId={chat.mainSessionId}
        creatingSession={chat.creatingSession}
        onNewSession={handleNewSession}
        onCreateAgent={chat.workspaceId && !chat.agentLoading && !isReadOnlyWorkspace
          ? () => { setCreateKind('builtin'); setCreateAgentWorkspace(chat.workspaceId); } : undefined}
        onOpenMcpShare={chat.workspaceId && !isReadOnlyWorkspace ? () => setQuickSettingsOpen(true) : undefined}
        onEditAgent={!isReadOnlyWorkspace ? (agent) => setEditingAgent(agent) : undefined}
        onAgentUpdated={(updated) => chat.updateAgentInList(updated)}
        onToggleAgentEnabled={!isReadOnlyWorkspace ? (agent) => void handleToggleAgentEnabled(agent) : undefined}
        onDeleteAgent={!isReadOnlyWorkspace ? (agent) => void handleDeleteAgent(agent) : undefined}
        onSelectSession={handleSelectSession}
        onRenameStart={chat.handleRenameStart}
        onArchiveSession={chat.handleArchiveSession}
        onDeleteSession={chat.handleDeleteSession}
        unreadCounts={chat.sessionUnreadCounts}
        workspaces={chat.workspaces}
        workspaceId={chat.workspaceId}
        isReadOnlyWorkspace={isReadOnlyWorkspace}
        pendingSkills={chat.pendingSkills}
        onPendingSkillsChange={chat.setPendingSkills}
        reasoningEffort={chat.reasoningEffort}
        onReasoningEffortChange={chat.setReasoningEffort}
        workspaceLoading={chat.workspaceLoading}
        wsOpts={chat.wsOpts}
        onWorkspaceChange={handleWorkspaceChange}
        agents={chat.agents}
        agentId={chat.agentId}
        agentLoading={chat.agentLoading}
        agOpts={chat.agOpts}
        selectedAgent={chat.selectedAgent}
        onAgentChange={handleAgentChange}
        onCreateWorkspace={handleCreateWorkspaceClick}
        turns={chat.turns}
        connectionState={chat.connectionState}
        onExpandMessage={projectedConversation ? agentClient.expandMessage : undefined}
        chatInteractionRuntimeEvents={chat.chatInteractionRuntimeEvents}
        historyLoading={
          chat.historyLoading ||
          (useAgentClientArchitecture && agentClient.snapshot.isOpening)
        }
        loadingMore={
          useAgentClientArchitecture
            ? agentClient.snapshot.isLoadingOlder
            : chat.loadingMore
        }
        hasMoreMessages={
          useAgentClientArchitecture
            ? agentClient.snapshot.hasMoreHistory
            : chat.hasMoreMessages
        }
        error={chat.error}
        onClearError={handleClearError}
        onLoadMore={
          useAgentClientArchitecture
            ? agentClient.loadOlder
            : chat.loadMoreMessages
        }
        inputValue={chat.inputValue}
        onInputChange={chat.setInputValue}
        onKeyDown={chat.handleKeyDown}
        loading={chat.loading}
        agentStatuses={projectedAgentStatuses}
        conversationView={projectedConversation}
        workingAgentIds={chat.workingAgentIds}
                interactionQueue={chat.interactionQueue}
        onUpdateQueuedInteraction={chat.updateQueuedInteraction}
        onDeleteQueuedInteraction={chat.deleteQueuedInteraction}
        onSendQueuedInteractionNow={chat.sendQueuedInteractionNow}
        onSteerQueuedInteraction={chat.steerQueuedInteraction}
        onReorderQueuedInteraction={chat.reorderQueuedInteraction}
        onStopAll={chat.stopQueue}
        onSend={handleSend}
        onSendWithMetadata={handleSendWithMetadata}
        onStop={handleStop}
        onSteerCurrent={handleSteerCurrent}
        onExport={chat.handleExport}
        disabled={!chat.workspaceId || !chat.agentId || isReadOnlyWorkspace}
        tLimit={chat.tLimit}
        tUsed={chat.tUsed}
        tPct={chat.tPct}
        cacheHitTokens={chat.sessionCacheHitTokens}
        cacheMissTokens={chat.sessionCacheMissTokens}
        cacheHitRate={chat.cacheHitRate}
        turnTimings={chat.latestTurnTimings}
        latestUsage={chat.latestUsage}
        compactionStatus={chat.compactionStatus}
        getTurnProjection={getTurnProjectionWithSurface}
        onTurnVisible={turnSurface.registerVisibleTurn}
        onTurnInvisible={turnSurface.unregisterVisibleTurn}
        formatTime={chat.formatTime}
        onDeleteTurn={chat.onDeleteTurn}
        onContextMenu={handleContextMenu}
        onRerunTurn={handleRerunTurn}
        onPinTurn={handlePinTurn}
        messageListRef={chat.messageListRef}
        listEndRef={chat.listEndRef}
        subAgentCards={chat.subAgentCards}
        reconnectCount={chat.reconnectCount}
        currentUser={currentUser}
        viewportScrollIntent={chat.viewportScrollIntent}
        onViewportScrollIntentHandled={chat.clearViewportScrollIntent}
        permissionMode={chat.permissionMode}
        onPermissionModeChange={chat.setPermissionMode}
        checkpoints={chat.checkpoints}
        checkpointTimelineOpen={chat.checkpointTimelineOpen}
        onToggleCheckpointTimeline={() =>
          chat.setCheckpointTimelineOpen(!chat.checkpointTimelineOpen)
        }
        onRestoreCheckpoint={chat.restoreCheckpoint}
        onForkCheckpoint={async (checkpointId) => {
          await chat.forkCheckpoint(checkpointId);
        }}
        onDeleteCheckpoint={chat.deleteCheckpoint}
        onClearAllCheckpoints={chat.clearAllCheckpoints}
        restoredCheckpointId={chat.restoredCheckpointId}
        clearRestoredMarker={chat.clearRestoredMarker}
      />
      )}
      </CompactionRetryContext.Provider>

      {createAgentWorkspace && createAgentWorkspace === chat.workspaceId && (
        <React.Suspense fallback={null}>
          <AgentCreateDrawer
            initialKind={createKind}
            workspaceId={createAgentWorkspace}
            onClose={() => setCreateAgentWorkspace(undefined)}
            onCreated={agent => {
              chat.addCreatedAgent(agent);
              handleAgentChange(agent);
              setCreateAgentWorkspace(undefined);
            }}
          />
        </React.Suspense>
      )}
      {editingAgent && chat.workspaceId && (
        <React.Suspense fallback={null}>
          <AgentQuickEditDrawer
            workspaceId={chat.workspaceId}
            agent={editingAgent}
            onClose={() => setEditingAgent(null)}
            onUpdated={(updated) => chat.updateAgentInList(updated)}
            onDeleted={chat.removeAgentFromList}
            onPermissionModeChanged={(mode) => {
              if (editingAgent.agentId === chat.agentId) {
                chat.setPermissionMode(mode);
              }
            }}
          />
        </React.Suspense>
      )}
      {quickSettingsOpen && chat.workspaceId && (
        <React.Suspense fallback={null}>
          <QuickSettingsModal
            open={quickSettingsOpen}
            onClose={() => setQuickSettingsOpen(false)}
            workspaceId={chat.workspaceId}
            workspaceName={
              chat.workspaces.find((w) => w.workspaceId === chat.workspaceId)?.name
            }
            initialSection="mcp"
          />
        </React.Suspense>
      )}
      <Modal
        title="新建工作区"
        open={chat.createSceneOpen}
        onOk={handleCreateWorkspace}
        onCancel={() => chat.setCreateSceneOpen(false)}
        confirmLoading={createLoading}
        okText="创建"
        cancelText="取消"
        destroyOnHidden
      >
        <Form form={chat.createSceneForm} layout="vertical">
          <Form.Item
            name="name"
            label="名称"
            rules={[{ required: true, message: '请输入名称' }, { max: 128 }]}
          >
            <Input placeholder="例如：研发协作空间" />
          </Form.Item>
          <React.Suspense fallback={null}>
            <WorkspacePathFormItems />
          </React.Suspense>
        </Form>
      </Modal>

      <Modal
        title="重命名会话"
        open={chat.renameModalOpen}
        onOk={chat.handleRenameSubmit}
        onCancel={() => chat.setRenameModalOpen(false)}
        okText="确定"
        cancelText="取消"
      >
        <Input
          value={chat.renameTitle}
          onChange={(e) => chat.setRenameTitle(e.target.value)}
          onPressEnter={chat.handleRenameSubmit}
          placeholder="输入新标题"
          maxLength={50}
          autoFocus
        />
      </Modal>

      {contextMenu.visible && (
        <React.Suspense fallback={null}>
          <ContextMenu
            state={contextMenu}
            onClose={closeContextMenu}
            onCopy={ctxCallbacks.onCopy}
            onQuote={ctxCallbacks.onQuote}
            onDelete={ctxCallbacks.onDelete}
            onSpeak={ctxCallbacks.onSpeak}
            onRerun={ctxCallbacks.onRerun}
            onAddToMemory={ctxCallbacks.onAddToMemory}
            onPin={ctxCallbacks.onPin}
            onBranch={ctxCallbacks.onBranch}
          />
        </React.Suspense>
      )}
      </>
    </UiSubmissionProvider>
  );
};

const ChatPage: React.FC = () => {
  const location = useLocation();
  const { initialState } = useModel('@@initialState');
  const owner = initialState?.currentUser;
  const routeContext = parseWorkspaceRouteContext(location.search);
  const requested = routeContext.sessionId;
  // A task conversation id is never a valid resident selection. Do not bootstrap a fallback
  // agent, or let a pasted task conversation id drive the resident send queue.
  if (requested && /^tchat-/i.test(requested)) {
    return <div role="alert">请从对应任务打开此会话。</div>;
  }
  const ownerKey = owner?.userid || owner?.name || 'anonymous';
  return (
    <ConfigProvider
      theme={{ token: { colorPrimary: 'var(--accent-purple)', borderRadius: 8 } }}
    >
      <App>
        <WorkspaceAccessGuard
          requestedWorkspaceId={routeContext.workspaceId}
          currentUser={owner}
          onSelectWorkspace={(ws) => {
            history.replace(buildChatPath({ workspaceId: ws.workspaceId }));
          }}
        >
          {({ workspace, isReadOnly }) => (
            <ChatPageContent
              key={`${ownerKey}:${workspace.workspaceId}`}
              currentUser={owner}
              location={location}
              guardReadOnly={isReadOnly}
            />
          )}
        </WorkspaceAccessGuard>
      </App>
    </ConfigProvider>
  );
};

export default ChatPage;
