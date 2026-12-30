import { useViewportMode } from '@/hooks/useViewportMode';
// ── ChatLayout：整体布局（Sidebar + Main）───────────────────
import React from 'react';
import type {
  WorkspaceAgentDto,
  WorkspaceWithPermDto,
} from '@/services/platform/api';
import type { AgentConversationView } from '../client/types';
import type {
  ChatInteractionQueueItem,
  ChatInteractionRuntimeEvent,
} from '../hooks/useChatState';
import { StudioProvider } from '../studio/StudioContext';
import { StudioWorkspace, taskTools } from '../studio/StudioWorkspace';
import { useChatStyles } from '../styles';
import type { ChatTurn, SessionGroup, SubAgentCardMap } from '../types';
import type { PermissionMode } from '../types/chatStateTypes';
import { getAgentName } from '../utils/chatStateUtils';
import '../studio/studio.less';
import ChatMain from './ChatMain';
import SessionSidebar, {
  type AgentStatusChipProjection,
} from './SessionSidebar';

interface ChatLayoutProps {
  reconnectCount?: number;
  // sidebar
  historyId?: string;
  sidebarOpen: boolean;
  onToggleSidebar: () => void;
  sessionsLoading: boolean;
  groups: SessionGroup[];
  selectedSessionId: string | null;
  mainSessionId?: string | null;
  creatingSession: boolean;
  onNewSession: () => void;
  onCreateAgent?: () => void;
  onOpenMcpShare?: () => void;
  onEditAgent?: (agent: WorkspaceAgentDto) => void;
  onAgentUpdated?: (agent: WorkspaceAgentDto) => void;
  onToggleAgentEnabled?: (agent: WorkspaceAgentDto) => void;
  onDeleteAgent?: (agent: WorkspaceAgentDto) => void;
  onSelectSession: (sid: string) => void;
  onRenameStart: (sid: string, title: string) => void;
  onArchiveSession: (sid: string) => void;
  onDeleteSession: (sid: string) => void;
  /** T-201: 会话未读计数 */
  unreadCounts?: Record<string, number>;
  // main (delegated to ChatMain)
  workspaces: WorkspaceWithPermDto[];
  workspaceId: string | undefined;
  isReadOnlyWorkspace?: boolean;
  workspaceLoading: boolean;
  wsOpts: { value: string; label: string; disabled: boolean }[];
  onWorkspaceChange: (v: string | undefined) => void;
  agents: WorkspaceAgentDto[];
  /** 本轮待附加技能（chip 展示）；发送时由 ChatPage 转为文本附加到消息末尾。 */
  pendingSkills?: { skillId: string; name: string }[];
  onPendingSkillsChange?: (skills: { skillId: string; name: string }[]) => void;
  /** 执行偏好（思考强度）；与 pendingSkills 同理托管在 chat 状态层。 */
  reasoningEffort?: 'high' | 'max';
  onReasoningEffortChange?: (effort: 'high' | 'max') => void;
  agentId: string | undefined;
  agentLoading: boolean;
  agOpts: { value: string; label: React.ReactNode; disabled: boolean }[];
  selectedAgent: WorkspaceAgentDto | undefined;
  onAgentChange: (v: string | undefined) => void;
  onCreateWorkspace: () => void;
  turns: ChatTurn[];
  conversationView?: AgentConversationView | null;
  chatInteractionRuntimeEvents?: ChatInteractionRuntimeEvent[];
  historyLoading: boolean;
  loadingMore: boolean;
  hasMoreMessages: boolean;
  error: string | null;
  onClearError: () => void;
  onLoadMore: () => void;
  connectionState?: string;
  onExpandMessage?: (messageId: string) => void;
  inputValue: string;
  onInputChange: (v: string) => void;
  onKeyDown: (e: React.KeyboardEvent<HTMLTextAreaElement>) => void;
  loading: boolean;
  workingAgentIds: string[];
  agentStatuses?: Record<string, AgentStatusChipProjection>;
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
  tLimit: number;
  tUsed: number;
  tPct: number;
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
  getTurnProjection?: (
    turnId: string,
  ) =>
    | import('../projections/executionFlowProjector').ExecutionFlowProjection
    | undefined;
  onTurnVisible?: (turnId: string) => void;
  onTurnInvisible?: (turnId: string) => void;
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
  messageListRef: React.RefObject<HTMLDivElement | null>;
  listEndRef: React.RefObject<HTMLDivElement | null>;
  subAgentCards: SubAgentCardMap;
  currentUser?: { name?: string; userid?: string; avatar?: string };
  viewportScrollIntent?: import('../viewport/types').ScrollIntent;
  onViewportScrollIntentHandled?: () => void;
  /** P1#4：权限模式（全局状态，经 useChatState 下传） */
  permissionMode?: PermissionMode;
  /** P1#4：权限模式变更回调 */
  onPermissionModeChange?: (mode: PermissionMode) => void;
  /** P2#7：Checkpoint 时间线 — 当前会话快照列表 */
  checkpoints?: import('../client/checkpointStore').ChatCheckpoint[];
  /** P2#7：Checkpoint 时间线面板开关 */
  checkpointTimelineOpen?: boolean;
  onToggleCheckpointTimeline?: () => void;
  onRestoreCheckpoint?: (checkpointId: string) => void;
  onForkCheckpoint?: (checkpointId: string) => void;
  onDeleteCheckpoint?: (checkpointId: string) => void;
  onClearAllCheckpoints?: () => void;
  restoredCheckpointId?: string | null;
  clearRestoredMarker?: () => void;
}

const ChatLayout: React.FC<ChatLayoutProps> = (props) => {
  const { styles } = useChatStyles();
  const workingAgentIds = Array.from(new Set(props.workingAgentIds));
  const session = props.groups
    .flatMap((group) => group.items)
    .find((s) => s.sessionId === props.selectedSessionId);
  const channelConversation =
    session?.principalKind === 'channel' ? session : undefined;
  // 压缩或改名后，主会话保存的标题可能仍是旧名称。历史和渠道会话保留自己的标题。
  const mainSessionId =
    props.mainSessionId ??
    props.conversationView?.mainSessionId ??
    props.selectedAgent?.mainSessionId;
  const isMainSession =
    !props.selectedSessionId ||
    (mainSessionId
      ? props.selectedSessionId === mainSessionId
      : session?.sessionRole === 'Main');
  const isAgentChat =
    !session?.principalKind || session.principalKind === 'agent';
  const mobile = useViewportMode() === 'mobile';
  const title =
    isAgentChat && isMainSession && props.selectedAgent
      ? getAgentName(props.selectedAgent)
      : session?.title;
  return (
    <StudioProvider
      taskTools={taskTools}
      readOnly={props.isReadOnlyWorkspace}
      key={props.workspaceId}
      historyId={props.historyId}
      agentStatuses={props.agentStatuses}
      workingAgentIds={workingAgentIds}
      unreadCounts={props.unreadCounts}
      inputValue={props.inputValue}
      onNewSession={props.onNewSession}
      onAgentChange={props.onAgentChange}
      onSelectSession={props.onSelectSession}
      workspaceId={props.workspaceId}
      sessionId={
        props.selectedSessionId ||
        props.conversationView?.mainSessionId ||
        props.selectedAgent?.mainSessionId ||
        null
      }
      agentId={props.agentId}
      agents={props.agents}
      title={title}
      loading={props.loading}
      onCreateWorkspace={props.onCreateWorkspace}
    >
      <StudioWorkspace
        className={styles.layout}
        sidebarOpen={props.sidebarOpen}
        sidebar={
          <>
            {props.sidebarOpen && (
              <button
                type="button"
                tabIndex={-1}
                aria-label="关闭导航"
                className="ps-scrim"
                onClick={props.onToggleSidebar}
              />
            )}
            <SessionSidebar
              workspaceId={props.workspaceId}
              isReadOnlyWorkspace={props.isReadOnlyWorkspace}
              sidebarOpen={props.sidebarOpen}
              onToggleSidebar={props.onToggleSidebar}
              sessionsLoading={props.sessionsLoading}
              groups={props.groups}
              selectedSessionId={props.selectedSessionId}
              creatingSession={props.creatingSession}
              onNewSession={props.onNewSession}
              onCreateAgent={props.onCreateAgent}
              onOpenMcpShare={props.onOpenMcpShare}
              onEditAgent={props.onEditAgent}
              onAgentUpdated={props.onAgentUpdated}
              onToggleAgentEnabled={props.onToggleAgentEnabled}
              onDeleteAgent={props.onDeleteAgent}
              onSelectSession={props.onSelectSession}
              onRenameStart={props.onRenameStart}
              onArchiveSession={props.onArchiveSession}
              onDeleteSession={props.onDeleteSession}
              unreadCounts={props.unreadCounts}
              agents={props.agents}
              agentId={props.agentId}
              agentLoading={props.agentLoading}
              onAgentChange={props.onAgentChange}
              agentStatuses={props.agentStatuses}
              workingAgentIds={workingAgentIds}
            />
          </>
        }
      >
        <ChatMain
          reconnectCount={props.reconnectCount}
          sidebarOpen={!mobile || props.sidebarOpen}
          getTurnProjection={props.getTurnProjection}
          onTurnVisible={props.onTurnVisible}
          onTurnInvisible={props.onTurnInvisible}
          onToggleSidebar={props.onToggleSidebar}
          workspaces={props.workspaces}
          workspaceId={props.workspaceId}
          isReadOnlyWorkspace={props.isReadOnlyWorkspace}
          workspaceLoading={props.workspaceLoading}
          wsOpts={props.wsOpts}
          onWorkspaceChange={props.onWorkspaceChange}
          agents={props.agents}
          pendingSkills={props.pendingSkills}
          onPendingSkillsChange={props.onPendingSkillsChange}
          reasoningEffort={props.reasoningEffort}
          onReasoningEffortChange={props.onReasoningEffortChange}
          agentId={props.agentId}
          agentLoading={props.agentLoading}
          agOpts={props.agOpts}
          selectedAgent={props.selectedAgent}
          onAgentChange={props.onAgentChange}
          onCreateWorkspace={props.onCreateWorkspace}
          selectedSessionId={props.selectedSessionId}
          turns={props.turns}
          conversationView={props.conversationView}
          chatInteractionRuntimeEvents={props.chatInteractionRuntimeEvents}
          historyLoading={props.historyLoading}
          loadingMore={props.loadingMore}
          hasMoreMessages={props.hasMoreMessages}
          error={props.error}
          onClearError={props.onClearError}
          onLoadMore={props.onLoadMore}
          connectionState={props.connectionState}
          onExpandMessage={props.onExpandMessage}
          inputValue={props.inputValue}
          onInputChange={props.onInputChange}
          onKeyDown={props.onKeyDown}
          loading={props.loading}
          interactionQueue={props.interactionQueue}
          onUpdateQueuedInteraction={props.onUpdateQueuedInteraction}
          onDeleteQueuedInteraction={props.onDeleteQueuedInteraction}
          onSendQueuedInteractionNow={props.onSendQueuedInteractionNow}
          onSteerQueuedInteraction={props.onSteerQueuedInteraction}
          onReorderQueuedInteraction={props.onReorderQueuedInteraction}
          onStopAll={props.onStopAll}
          onSend={props.onSend}
          onSendWithMetadata={props.onSendWithMetadata}
          onStop={props.onStop}
          onSteerCurrent={props.onSteerCurrent}
          onExport={props.onExport}
          disabled={props.disabled || !!channelConversation}
          channelConversationTitle={channelConversation?.title}
          tLimit={props.tLimit}
          tUsed={props.tUsed}
          tPct={props.tPct}
          cacheHitTokens={props.cacheHitTokens}
          cacheMissTokens={props.cacheMissTokens}
          cacheHitRate={props.cacheHitRate}
          turnTimings={props.turnTimings}
          latestUsage={props.latestUsage}
          compactionStatus={props.compactionStatus}
          formatTime={props.formatTime}
          onDeleteTurn={props.onDeleteTurn}
          onContextMenu={props.onContextMenu}
          onRerunTurn={props.onRerunTurn}
          onPinTurn={props.onPinTurn}
          messageListRef={props.messageListRef}
          listEndRef={props.listEndRef}
          subAgentCards={props.subAgentCards}
          currentUser={props.currentUser}
          viewportScrollIntent={props.viewportScrollIntent}
          onViewportScrollIntentHandled={props.onViewportScrollIntentHandled}
          permissionMode={props.permissionMode}
          onPermissionModeChange={props.onPermissionModeChange}
          checkpoints={props.checkpoints}
          checkpointTimelineOpen={props.checkpointTimelineOpen}
          onToggleCheckpointTimeline={props.onToggleCheckpointTimeline}
          onRestoreCheckpoint={props.onRestoreCheckpoint}
          onForkCheckpoint={props.onForkCheckpoint}
          onDeleteCheckpoint={props.onDeleteCheckpoint}
          onClearAllCheckpoints={props.onClearAllCheckpoints}
          restoredCheckpointId={props.restoredCheckpointId}
          clearRestoredMarker={props.clearRestoredMarker}
        />
      </StudioWorkspace>
    </StudioProvider>
  );
};

export default ChatLayout;
