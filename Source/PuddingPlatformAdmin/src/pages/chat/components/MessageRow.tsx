import { plainText } from '@/taskPresentation';
// ── MessageRow：单条消息行（路由到 User/Agent/Heartbeat 气泡）──
import { CheckCircleFilled, HeartOutlined, MessageOutlined } from '@ant-design/icons';
import React, { useEffect, useMemo, useRef, useState } from 'react';
import type { TurnMetrics } from '../hooks/useTurnMetrics';
import type { ExecutionFlowProjection } from '../projections/executionFlowProjector';
import { useChatMessageStyles } from '../styles/messageStyleContext';
import type { ChatMessageBlock, ParentDelegationActivity } from '../types';
import { COMPACTION_TURN_PREFIX } from '../utils/chatStateUtils';
import AgentMessageBubble from './AgentMessageBubble';
import FocusViewRow, { type FocusViewRowTone } from './FocusViewRow';
import MessageItem from './MessageItem';
import { VoiceAutoplayScope } from './richblocks/VoiceAutoplayContext';
import { getCurrentRunActivity, sanitizeProcessText } from './processPreview';
import type { TranscriptMode } from './TranscriptModeSwitch';
import UserMessageBubble from './UserMessageBubble';
import ConversationProcessDetails from './ConversationProcessDetails';

const peerStates: Record<string, { label: string; tone: string; reason?: string; advice?: string }> = {
  pending: { label: '待处理', tone: 'pending' },
  leased: { label: '处理中', tone: 'active' },
  running: { label: '处理中', tone: 'active' },
  succeeded: { label: '已处理', tone: 'done' },
  cancelled: { label: '已取消', tone: 'pending' },
  interrupted: {
    label: '已中断', tone: 'warning',
    reason: '处理过程中断，结果待确认。',
    advice: '部分操作可能已经完成。请先核对操作记录，确认没有重复执行的风险后，再决定是否重发。',
  },
  failed: {
    label: '处理失败', tone: 'error',
    reason: '本轮未能正常完成。',
    advice: '请检查助手的连接和操作记录，确认原因后再重试。',
  },
};

interface MessageRowProps {
  block: ChatMessageBlock;
  metrics?: TurnMetrics;
  cliDriver?: string;
  sessionId?: string | null;
  channelProcessDetails?: boolean;
  /** 当前工作空间 ID，用于用户视觉消息的图片加载 */
  workspaceId?: string;
  defaultAvatarUrl?: string;
  formatTime: (ts: number) => string;
  onContextMenu?: (
    e: React.MouseEvent,
    turnId: string,
    role: 'user' | 'assistant',
    content: string,
  ) => void;
  onRerunTurn?: (turnId: string) => void;
  onPinTurn?: (turnId: string) => void;
  onDeleteTurn?: (turnId: string) => void;
  parentDelegationActivity?: ParentDelegationActivity;
  /** P0#2：转录视图分级 */
  transcriptMode?: TranscriptMode;
  onTranscriptModeChange?: (mode: TranscriptMode) => void;
  /** P2#8：Focus view 单行折叠模式 */
  focusView?: boolean;
  /** 当前 Turn 的 canonical 投影；未变化的 Turn 保持对象引用稳定。 */
  executionFlowProjection?: ExecutionFlowProjection;
  /** 进入消息视口附近时上报 turnId，驱动有界懒水合。 */
  onTurnVisible?: (turnId: string) => void;
  /** 离开预取区/卸载时上报（与 onTurnVisible 配对），停止尚未开始的预取。 */
  onTurnInvisible?: (turnId: string) => void;
}

const optionalRecordEquals = (
  previous: object | undefined,
  next: object | undefined,
): boolean => {
  if (previous === next) return true;
  if (!previous || !next) return false;
  const previousEntries = Object.entries(previous);
  const nextEntries = Object.entries(next);
  return (
    previousEntries.length === nextEntries.length &&
    previousEntries.every(([key, value]) =>
      Object.is(value, (next as Record<string, unknown>)[key]),
    )
  );
};

const optionalStringArrayEquals = (
  previous: string[] | undefined,
  next: string[] | undefined,
): boolean =>
  previous === next ||
  Boolean(
    previous &&
      next &&
      previous.length === next.length &&
      previous.every((value, index) => value === next[index]),
  );

const processItemsEqual = (
  previous: ChatMessageBlock['processItems'],
  next: ChatMessageBlock['processItems'],
): boolean =>
  previous === next ||
  Boolean(
    previous &&
      next &&
      previous.length === next.length &&
      previous.every((item, index) => {
        const candidate = next[index];
        return (
          item.id === candidate.id &&
          item.type === candidate.type &&
          item.status === candidate.status &&
          item.timestamp === candidate.timestamp &&
          item.collapsed === candidate.collapsed &&
          item.text === candidate.text &&
          item.name === candidate.name &&
          item.arguments === candidate.arguments &&
          item.output === candidate.output &&
          item.exitCode === candidate.exitCode &&
          optionalRecordEquals(item.compaction, candidate.compaction) &&
          item.message === candidate.message
        );
      }),
  );

const messageBlockEquals = (
  previous: ChatMessageBlock,
  next: ChatMessageBlock,
): boolean =>
  previous === next ||
  (previous.id === next.id &&
    previous.turnId === next.turnId &&
    previous.role === next.role &&
    previous.content === next.content &&
    previous.expandMessageId === next.expandMessageId &&
    previous.executionError === next.executionError &&
    previous.errorDiagnostic === next.errorDiagnostic &&
    previous.status === next.status &&
    previous.createdAt === next.createdAt &&
    previous.modality === next.modality &&
    previous.visionArtifactId === next.visionArtifactId &&
    optionalStringArrayEquals(
      previous.visionArtifactIds,
      next.visionArtifactIds,
    ) &&
    previous.userName === next.userName &&
    previous.userAvatarUrl === next.userAvatarUrl &&
    previous.agentId === next.agentId &&
    previous.sourceType === next.sourceType &&
    previous.agentName === next.agentName &&
    previous.agentAvatarUrl === next.agentAvatarUrl &&
    previous.agentAvatarColor === next.agentAvatarColor &&
    previous.agentAvatarEmoji === next.agentAvatarEmoji &&
    previous.processMessageId === next.processMessageId &&
    previous.groupedWithPrevious === next.groupedWithPrevious &&
    previous.isStreaming === next.isStreaming &&
    optionalRecordEquals(previous.metadata, next.metadata) &&
    processItemsEqual(previous.processItems, next.processItems) &&
    optionalRecordEquals(previous.processSummary, next.processSummary) &&
    previous.providerTtftMs === next.providerTtftMs &&
    optionalRecordEquals(previous.usage, next.usage) &&
    optionalRecordEquals(previous.quotedMessage, next.quotedMessage) &&
    optionalRecordEquals(previous.approvalCard, next.approvalCard) &&
    optionalRecordEquals(previous.planCard, next.planCard));

export const areMessageRowPropsEqual = (
  previous: MessageRowProps,
  next: MessageRowProps,
): boolean =>
  messageBlockEquals(previous.block, next.block) &&
  previous.metrics === next.metrics &&
  previous.cliDriver === next.cliDriver &&
  previous.sessionId === next.sessionId &&
  previous.workspaceId === next.workspaceId &&
  previous.defaultAvatarUrl === next.defaultAvatarUrl &&
  previous.formatTime === next.formatTime &&
  previous.onContextMenu === next.onContextMenu &&
  previous.onRerunTurn === next.onRerunTurn &&
  previous.onPinTurn === next.onPinTurn &&
  previous.onDeleteTurn === next.onDeleteTurn &&
  previous.transcriptMode === next.transcriptMode &&
  previous.onTranscriptModeChange === next.onTranscriptModeChange &&
  (previous.focusView ?? false) === (next.focusView ?? false) &&
  previous.executionFlowProjection === next.executionFlowProjection &&
  previous.onTurnVisible === next.onTurnVisible &&
  previous.onTurnInvisible === next.onTurnInvisible &&
  previous.channelProcessDetails === next.channelProcessDetails &&
  optionalRecordEquals(
    previous.parentDelegationActivity,
    next.parentDelegationActivity,
  );

// ── P2#8 Focus view 单行摘要 ─────────────────────────────────
const FOCUS_SUMMARY_MAX_LENGTH = 120;

const getFocusViewTone = (block: ChatMessageBlock): FocusViewRowTone => {
  if (block.status === 'error' || block.status === 'cancelled') return 'error';
  if (
    block.isStreaming ||
    block.status === 'thinking' ||
    block.status === 'streaming'
  ) {
    return 'running';
  }
  return 'done';
};

const getFocusViewSummary = (block: ChatMessageBlock): string => {
  if (block.role === 'user') {
    if (block.modality === 'voice') return '语音消息';
    if (block.modality === 'camera' || block.modality === 'image') {
      return '图片消息';
    }
    return (
      sanitizeProcessText(block.content, {
        maxLength: FOCUS_SUMMARY_MAX_LENGTH,
      }) || '（空消息）'
    );
  }

  const isRunning =
    block.isStreaming ||
    block.status === 'thinking' ||
    block.status === 'streaming';
  if (isRunning) {
    // 运行中优先显示当前真实活动（工具调用 / 子代理 / 工具结果处理）
    const activity = getCurrentRunActivity(block.processItems, block.status);
    if (activity && activity.kind !== 'thinking' && activity.title) {
      return activity.title;
    }
    if (block.isStreaming && block.content.trim()) {
      return `${sanitizeProcessText(block.content, {
        maxLength: FOCUS_SUMMARY_MAX_LENGTH,
      })}…`;
    }
    return '正在处理…';
  }

  if (block.status === 'error' || block.status === 'cancelled') {
    return (
      sanitizeProcessText(block.content, {
        maxLength: FOCUS_SUMMARY_MAX_LENGTH,
      }) || '任务失败'
    );
  }

  if (block.quotedMessage) {
    if (block.quotedMessage.sourceKind === 'agent') {
      return sanitizeProcessText(block.quotedMessage.content, { maxLength: FOCUS_SUMMARY_MAX_LENGTH });
    }
    return `引用 ${block.quotedMessage.sourceName}：${sanitizeProcessText(
      block.quotedMessage.content,
      { maxLength: 60 },
    )}`;
  }

  return (
    sanitizeProcessText(block.content, {
      maxLength: FOCUS_SUMMARY_MAX_LENGTH,
    }) || '（无文本回复）'
  );
};

const MessageRow: React.FC<MessageRowProps> = ({
  block,
  sessionId,
  channelProcessDetails,
  workspaceId,
  defaultAvatarUrl,
  formatTime,
  onContextMenu,
  onRerunTurn,
  onPinTurn,
  onDeleteTurn,
  parentDelegationActivity,
  transcriptMode,
  onTranscriptModeChange,
  focusView = false,
  metrics,
  cliDriver,
  executionFlowProjection,
  onTurnVisible,
  onTurnInvisible,
}) => {
  const { styles, cx } = useChatMessageStyles();
  const agentRowRef = useRef<HTMLDivElement | null>(null);
  const registeredVisibleTurnRef = useRef<string | null>(null);
  // P2#8：Focus view 单行展开状态（折叠/展开同一行内切换，保持完整内容在同一
  // 虚拟行内渲染，避免折叠展开引发整列重渲染）。
  const [focusExpanded, setFocusExpanded] = useState(false);
  useEffect(() => {
    const turnId = block.turnId;
    if (
      block.role !== 'agent' ||
      !turnId ||
      !onTurnVisible ||
      registeredVisibleTurnRef.current === turnId
    ) {
      return;
    }

    // 注册/注销必须配对（引用计数）：进入预取区注册、离开或卸载注销；
    // 已取得的明细不回滚，仅停止尚未开始的预取。
    const reportVisible = (visible: boolean) => {
      if (visible && registeredVisibleTurnRef.current !== turnId) {
        registeredVisibleTurnRef.current = turnId;
        onTurnVisible(turnId);
      } else if (!visible && registeredVisibleTurnRef.current === turnId) {
        registeredVisibleTurnRef.current = null;
        onTurnInvisible?.(turnId);
      }
    };
    const row = agentRowRef.current;
    if (!row || typeof IntersectionObserver === 'undefined') {
      // JSDOM / 旧 WebView 降级：保持功能可用；产品 WebView2 走真实近视口观察。
      reportVisible(true);
      return () => {
        reportVisible(false);
      };
    }

    const root = row.closest<HTMLElement>('[data-testid="chat-message-list"]');
    const observer = new IntersectionObserver(
      (entries) => {
        reportVisible(entries.some((entry) => entry.isIntersecting));
      },
      {
        root,
        // 提前一屏水合，既避免滚入时空壳，又不把正常流中的全部历史误判为可见。
        rootMargin: '600px 0px',
      },
    );
    observer.observe(row);
    return () => {
      observer.disconnect();
      reportVisible(false);
    };
  }, [block.role, block.turnId, onTurnVisible, onTurnInvisible]);
  const focusSummary = useMemo(() => getFocusViewSummary(block), [block]);
  const focusTone = useMemo(() => getFocusViewTone(block), [block]);
  // A compaction already has a single-line disclosure and no channel execution log.
  const isCompaction = block.turnId.startsWith(COMPACTION_TURN_PREFIX);

  const renderUserBubble = () => (
    <UserMessageBubble
      content={block.content}
      createdAt={block.createdAt}
      status={block.status}
      modality={block.modality}
      visionArtifactId={block.visionArtifactId}
      visionArtifactIds={block.visionArtifactIds}
      workspaceId={workspaceId}
      userName={block.userName}
      userAvatarUrl={block.userAvatarUrl}
      metadata={block.metadata}
      skillBadges={block.skillBadges}
      formatTime={formatTime}
      onContextMenu={onContextMenu && ((e) =>
        onContextMenu(e, block.turnId, 'user', block.content)
      )}
    />
  );

  const renderAgentBubble = () => {
    const peer = block.quotedMessage;
    if (peer?.sourceKind === 'agent' && !block.content && !block.isStreaming) {
      const time = (
        <time dateTime={new Date(peer.createdAt).toISOString()} className={styles.peerTime}>
          {formatTime(peer.createdAt)}
        </time>
      );
      if (peer.messageType === 'agent_receipt') {
        return (
          <div className={styles.peerReceipt} data-testid="peer-receipt">
            <CheckCircleFilled aria-hidden />
            <span>{peer.sourceName} {peer.content}</span>
            {time}
          </div>
        );
      }
      const state = peer.peerStatus ? peerStates[peer.peerStatus] : undefined;
      const kind = peer.messageType === 'agent_delivery_status' ? '处理通知'
        : peer.messageType === 'agent_reply' ? '回信' : '来信';
      return (
        <div className={styles.peerMessage} data-testid="peer-message" data-tone={state?.tone}>
          <div className={styles.peerHeader}>
            <MessageOutlined aria-hidden />
            <strong>{peer.sourceName}</strong>
            <span>{kind}</span>
            {time}
            {state && <span className={styles.peerStatus} role="status">{state.label}</span>}
          </div>
          <VoiceAutoplayScope generating={false}>
            <MessageItem markdownText={peer.content} stableMarkdown={peer.content} isStreaming={false} />
          </VoiceAutoplayScope>
          {state?.reason && (
            <details className={styles.peerDetails}>
              <summary>{plainText(state.reason)} <span>查看处理建议</span></summary>
              <div>收到时间 {new Date(peer.createdAt).toLocaleString('zh-CN', { hour12: false })}</div>
              <div>{state.advice}</div>
            </details>
          )}
        </div>
      );
    }
    const bubble = <AgentMessageBubble
      id={block.id}
      content={block.content}
      status={block.status}
      createdAt={block.createdAt}
      agentName={block.agentName || 'Pudding'}
      executionError={block.executionError}
      errorDiagnostic={block.errorDiagnostic}
      agentAvatarEmoji={block.agentAvatarEmoji}
      agentAvatarColor={block.agentAvatarColor}
      agentAvatarUrl={block.agentAvatarUrl || defaultAvatarUrl}
      processItems={block.processItems}
      processSummary={block.processSummary}
      processMessageId={block.processMessageId}
      workspaceId={workspaceId}
      agentId={block.agentId}
      // The live stream carries only the most recent invocation. Wait for the
      // complete per-turn count when the session has an authoritative ledger.
      usage={sessionId ? undefined : block.usage}
      providerTtftMs={block.providerTtftMs}
      metrics={metrics}
      cliDriver={cliDriver}
      quotedMessage={block.quotedMessage}
      groupedWithPrevious={block.groupedWithPrevious}
      isStreaming={block.isStreaming}
      formatTime={formatTime}
      turnId={block.turnId}
      sessionId={sessionId}
      onContextMenu={onContextMenu}
      onRerun={onRerunTurn ? () => onRerunTurn(block.turnId) : undefined}
      onPin={onPinTurn ? () => onPinTurn(block.turnId) : undefined}
      onDelete={onDeleteTurn ? () => onDeleteTurn(block.turnId) : undefined}
      parentDelegationActivity={parentDelegationActivity}
      transcriptMode={transcriptMode}
      onTranscriptModeChange={onTranscriptModeChange}
      executionFlowProjection={executionFlowProjection}
    />;
    return channelProcessDetails && sessionId && !isCompaction && !block.turnId.startsWith('hist-')
      ? <div style={{ display: 'flex', flexDirection: 'column', width: '100%', minWidth: 0 }}>
          {bubble}
          <ConversationProcessDetails key={`${sessionId}:${block.turnId}`} conversationId={sessionId}
            turnId={block.turnId} running={block.isStreaming} />
        </div>
      : bubble;
  };

  if (block.role === 'user') {
    if (focusView) {
      return (
        <div className={cx(styles.messageRow, styles.messageRowUser)}>
          <FocusViewRow
            sender="user"
            name={block.userName || '我'}
            timeText={formatTime(block.createdAt)}
            summary={focusSummary}
            tone={focusTone}
            expanded={focusExpanded}
            onToggle={() => setFocusExpanded((value) => !value)}
          >
            {renderUserBubble()}
          </FocusViewRow>
        </div>
      );
    }
    return (
      <div className={cx(styles.messageRow, styles.messageRowUser)}>
        {renderUserBubble()}
      </div>
    );
  }

  if (block.role === 'agent') {
    const rowClassName = cx(
      styles.messageRow,
      styles.messageRowAgent,
      block.groupedWithPrevious && styles.messageRowGrouped,
    );
    if (focusView && !isCompaction) {
      return (
        <div
          ref={agentRowRef}
          className={rowClassName}
          data-agent={block.agentName}
          data-streaming={block.isStreaming ? 'true' : undefined}
        >
          <FocusViewRow
            sender="agent"
            name={block.agentName || 'Pudding'}
            avatarEmoji={block.agentAvatarEmoji}
            avatarColor={block.agentAvatarColor}
            avatarUrl={block.agentAvatarUrl || defaultAvatarUrl}
            timeText={formatTime(block.createdAt)}
            summary={focusSummary}
            tone={focusTone}
            expanded={focusExpanded}
            onToggle={() => setFocusExpanded((value) => !value)}
          >
            {renderAgentBubble()}
          </FocusViewRow>
        </div>
      );
    }
    return (
      <div
        ref={agentRowRef}
        className={rowClassName}
        data-agent={block.agentName}
        data-streaming={block.isStreaming ? 'true' : undefined}
      >
        {renderAgentBubble()}
      </div>
    );
  }

  if (block.role === 'heartbeat') {
    const heartbeatStatus =
      block.status === 'error'
        ? ' · 执行失败'
        : block.status === 'cancelled'
          ? ' · 已取消'
          : '';
    // 心跳正文是系统提示词，对用户没有阅读价值：默认折叠为一行，点击才展开。
    return (
      <div className={cx(styles.messageRow, styles.messageRowHeartbeat)}>
        <details className={styles.heartbeatContainer}>
          <summary className={styles.heartbeatHeader}>
            <HeartOutlined className={styles.heartbeatIcon} />
            <span className={styles.heartbeatLabel}>系统心跳{heartbeatStatus}</span>
            <span className={styles.heartbeatTime}>{formatTime(block.createdAt)}</span>
          </summary>
          <div className={styles.heartbeatBody}>
            {block.executionError && <div role="alert">{block.executionError}</div>}
            <MessageItem markdownText={block.content} />
          </div>
        </details>
      </div>
    );
  }

  // system 消息暂不渲染
  return null;
};

export default React.memo(MessageRow, areMessageRowPropsEqual);
