// ── agent styles ─────────────────────────────────
import { createStyles } from 'antd-style';
import { MEDIA_MOBILE } from '@/utils/viewport';

export const useAgentStyles = createStyles(({ token }) => ({
  agentStatusTag: {
    flexShrink: 0,
    minWidth: 38,
    padding: '2px 6px',
    borderRadius: 999,
    fontSize: 11,
    lineHeight: '16px',
    textAlign: 'center' as const,
    border: '1px solid transparent',
  },
  agentStatusTag_working: {
    // IMG09：原来是硬编码浅色实块（#fff4d6 底 + #f2cf7a 边 + #8a4b00 字），
    // 深色主题下就成了近白亮块、比主操作还抢眼。改为语义状态色 + 轻底：
    // 浅色下深文字浅底、深色下浅文字深底，两种主题都成立。
    color: 'var(--pudding-status-waiting)',
    background:
      'color-mix(in srgb, var(--pudding-status-waiting) 14%, transparent)',
    borderColor:
      'color-mix(in srgb, var(--pudding-status-waiting) 34%, transparent)',
  },
  agentStatusTag_idle: {
    // 同上：原 #dcfce7 / #9be5b7 / #216e48 在深色下是亮绿实块
    color: 'var(--pudding-status-success)',
    background:
      'color-mix(in srgb, var(--pudding-status-success) 12%, transparent)',
    borderColor:
      'color-mix(in srgb, var(--pudding-status-success) 30%, transparent)',
  },
  agentStatusTag_disabled: {
    color: 'var(--pudding-chat-text-subtle)',
    background: 'var(--pudding-chat-surface-muted)',
    borderColor: 'var(--pudding-chat-border)',
  },
  agentStatusDotIdle: {
    flexShrink: 0,
    width: 7,
    height: 7,
    borderRadius: '50%',
    background: 'var(--pudding-status-success)',
    opacity: 0.72,
    marginRight: 4,
  },
  agentContent: { alignItems: 'flex-start' },
  agentRow: { justifyContent: 'flex-start' },
  assistantStatusMeta: {
    display: 'flex',
    alignItems: 'center',
    gap: 8,
    flexWrap: 'wrap' as const,
    fontSize: 12,
  },
  assistantStatusTag: {
    fontSize: 12,
    borderRadius: 999,
    padding: '2px 8px',
    border: '1px solid',
    borderColor: token.colorBorderSecondary,
    background: token.colorFillSecondary,
    color: token.colorTextSecondary,
  },
  agentThinking: {
    position: 'relative' as const,
  },
  agentSearching: {
    position: 'relative' as const,
  },
  agentRecall: {},

  /* ── Error ── */
  agentError: {
    animation: 'glitchShake 0.4s ease-in-out',
    borderLeft: '3px solid #ff4d4f',
  },
  agentSuccess: {
    animation: 'softDiffuse 1s ease-in-out 1',
  },
  agentAvatarWrapper: {
    width: 24,
    height: 24,
    borderRadius: '50%',
    display: 'flex',
    alignItems: 'center',
    justifyContent: 'center',
    flexShrink: 0,
    fontSize: 13,
    userSelect: 'none' as const,
    overflow: 'hidden',
    // 2026-09-19 头像上移至卡外头部行（WorkBuddy 式）：不再需要光学下移；
    // 头部行用 gap 统一间距，这里保留 8px 右距兼容 FocusViewRow / 引用块等
    // 自行横排的场景。
    marginTop: 0,
    marginRight: 8,
  },
  agentAvatarImg: {
    width: 24,
    height: 24,
    borderRadius: '50%',
    objectFit: 'cover' as const,
  },
  // 已随头像上移废弃（2026-09-19）：连续消息改为不渲染头部行与头像，
  // 隐形占位不再有消费方；键位暂时保留，避免外部样式引用断裂。
  agentAvatarGrouped: {
    visibility: 'hidden' as const,
    marginRight: 10,
    width: 32,
    flexShrink: 0,
  },
  // 头部行（原卡内 agentNameRow 上移而来，键随结构更名）：置于 agentTurnCard
  // 之前，使头像左边界 == 头部行左边界 == 正文卡片左边界，同一条竖直左轴。
  agentHeaderRow: {
    display: 'flex',
    alignItems: 'center',
    gap: 8,
    marginBottom: 4,
    minHeight: 20,
  },
  // 与 user 侧 userNameText / userTimeText 逐项对称：同字号 12px、同灰度。
  agentNameText: {
    [`@media ${MEDIA_MOBILE}`]: { minWidth: 0, overflowWrap: 'anywhere' },
    fontSize: 12,
    fontWeight: 600,
    color: 'var(--pudding-chat-text-muted, #6b7280)',
    lineHeight: '20px',
  },
  agentTimeText: {
    fontSize: 12,
    color: 'var(--pudding-chat-text-muted, #6b7280)',
    lineHeight: '20px',
  },
  agentBubbleNew: {
    position: 'relative' as const,
    isolation: 'isolate' as const,
    background: 'var(--pudding-chat-surface)',
    border: '1px solid var(--pudding-chat-border)',
    borderRadius: '5px 16px 16px 16px',
    padding: '10px 14px',
    [`@media ${MEDIA_MOBILE}`]: { padding: '8px 10px' },
    boxSizing: 'border-box' as const,
    maxWidth: '100%',
    minWidth: 0,
    fontSize: 15,
    lineHeight: 1.75,
    color: 'var(--text-primary)',
    wordBreak: 'break-word' as const,
    width: 'fit-content',
    contain: 'layout style',
    transition: 'background 200ms ease',
  },
  agentBubbleEntrance: {
    transformOrigin: 'bottom left',
    animation:
      'messageGlowIn 680ms ease-out, messageBounceIn 460ms cubic-bezier(0.22, 1, 0.36, 1)',
    animationFillMode: 'backwards',
    '@media (prefers-reduced-motion: reduce)': {
      animation: 'none',
    },
  },
  agentBubbleGrouped: { borderTopLeftRadius: 5 },
  agentBubbleStreaming: { boxShadow: 'none' },
  agentWaitingBubble: {
    display: 'flex',
    flexDirection: 'column' as const,
    alignItems: 'stretch',
    gap: 7,
    width: '100%',
    maxWidth: '100%',
    minHeight: 96,
    padding: '12px 16px',
    contain: 'layout style',
  },
  waitingHeader: {
    display: 'flex',
    alignItems: 'center',
    gap: 8,
    flexWrap: 'wrap' as const,
    position: 'relative' as const,
    zIndex: 2,
  },
  waitingTitle: {
    color: 'var(--pudding-chat-text)',
    fontSize: 13,
    fontWeight: 600,
    lineHeight: '20px',
  },
  waitingElapsed: {
    marginLeft: 'auto',
    color: 'var(--pudding-chat-text-muted)',
    fontSize: 11,
    fontVariantNumeric: 'tabular-nums' as const,
  },
  waitingDots: {
    display: 'flex',
    alignItems: 'center',
    gap: 5,
    height: 20,
    position: 'relative' as const,
    zIndex: 2,
  },
  waitingDot: {
    width: 7,
    height: 7,
    borderRadius: '50%',
    background: 'var(--accent-purple)',
    opacity: 0.5,
    animation: 'waitingBounce 1.4s ease-in-out infinite',
    '@media (prefers-reduced-motion: reduce)': {
      animation: 'none',
      opacity: 0.6,
    },
  },
  waitingDotSlow: {
    background: 'var(--pudding-status-warning)',
    boxShadow:
      '0 0 6px color-mix(in srgb, var(--pudding-status-warning) 45%, transparent)',
  },
  waitingLabel: {
    fontSize: 13,
    color:
      'color-mix(in srgb, var(--accent-purple) 68%, var(--text-secondary))',
    fontWeight: 500,
    lineHeight: '20px',
    position: 'relative' as const,
    zIndex: 2,
  },
  waitingLabelWarning: {
    color: 'color-mix(in srgb, var(--pudding-status-warning) 65%, var(--text-secondary))',
  },
  waitingTrack: {
    display: 'flex',
    alignItems: 'center',
    gap: 7,
    color: 'var(--pudding-chat-text-muted)',
    fontSize: 11,
    position: 'relative' as const,
    zIndex: 2,
  },
  waitingTrackDone: {
    color: 'color-mix(in srgb, #6f8f72 72%, var(--pudding-chat-text))',
  },
  waitingTrackArrow: { opacity: 0.45 },
  waitingTrackCurrent: {
    color:
      'color-mix(in srgb, var(--accent-purple) 68%, var(--pudding-chat-text-muted))',
  },
  waitingHint: {
    color: 'var(--pudding-chat-text-muted)',
    fontSize: 11,
    lineHeight: 1.5,
    opacity: 0.78,
    position: 'relative' as const,
    zIndex: 2,
  },
  /* ── P2: 等待粒子 (Waiting Particles) ── */
  particleContainer: {
    position: 'absolute' as const,
    inset: '-18px -14px -4px',
    pointerEvents: 'none' as const,
    zIndex: 1,
  },
  particleDot: {
    position: 'absolute' as const,
    borderRadius: '50%',
    background:
      'radial-gradient(circle at 35% 30%, #ffffff 0 10%, #c4b5fd 34%, #9f67dd 74%)',
    boxShadow:
      '0 0 5px 1px rgba(139, 63, 232, 0.3), 0 0 9px rgba(167, 139, 250, 0.14)',
    animationName: 'particleFloatUp',
    animationDuration: '2.4s',
    animationIterationCount: 'infinite',
    animationTimingFunction: 'cubic-bezier(0.22, 1, 0.36, 1)',
    opacity: 0,
    '@media (prefers-reduced-motion: reduce)': {
      animationName: 'none',
    },
  },

  /* ── P3: 完成粒子 (Completion Particles) ── */
  answerParticlesContainer: {
    position: 'absolute' as const,
    bottom: 10,
    right: 14,
    pointerEvents: 'none' as const,
    zIndex: 3,
  },
  answerParticle: {
    position: 'absolute' as const,
    borderRadius: '50%',
    background:
      'radial-gradient(circle at 35% 30%, #ffffff 0 10%, #c4b5fd 32%, #9f67dd 74%)',
    boxShadow:
      '0 0 4px 1px rgba(139, 63, 232, 0.32), 0 0 8px rgba(167, 139, 250, 0.16)',
    animation: 'particleBurst 640ms cubic-bezier(0.16, 1, 0.3, 1) forwards',
    opacity: 0,
    '@media (prefers-reduced-motion: reduce)': {
      animation: 'none',
    },
  },

  agentBubbleError: {
    borderColor: 'color-mix(in srgb, var(--pudding-status-error) 30%, transparent)',
    background: 'color-mix(in srgb, var(--pudding-status-error) 4%, var(--soft-white))',
  },
  // E2: 流式停滞警告（琥珀色慢脉冲边框）
  agentBubbleWarning: {
    borderColor: 'color-mix(in srgb, var(--pudding-status-warning) 23%, transparent)',
    animation: 'stallPulse 2s ease-in-out infinite',
  },
  pulseDotWarning: {
    background: 'var(--pudding-status-warning)',
    boxShadow:
      '0 0 8px color-mix(in srgb, var(--pudding-status-warning) 50%, transparent)',
  },
  agentQuotedMessage: {
    margin: '0 0 10px',
    padding: '8px 10px',
    borderLeft:
      '3px solid color-mix(in srgb, var(--pudding-chat-accent) 35%, var(--pudding-chat-border))',
    borderRadius: 6,
    background:
      'color-mix(in srgb, var(--pudding-chat-surface-muted) 72%, transparent)',
    color: 'var(--pudding-chat-text-muted)',
  },
  agentQuotedMessageHeader: {
    marginBottom: 4,
    fontSize: 12,
    fontWeight: 600,
    color: 'var(--earth-brown)',
    opacity: 0.78,
  },
  agentQuotedMessageBody: {
    display: '-webkit-box',
    WebkitBoxOrient: 'vertical' as const,
    WebkitLineClamp: 4,
    overflow: 'hidden',
    whiteSpace: 'pre-wrap' as const,
    wordBreak: 'break-word' as const,
    fontSize: 13,
    lineHeight: 1.55,
  },
  agentActiveOutputSurface: {
    // 平铺正文后不再叠加流光辉光（运行态由 TurnStatus shimmer 与行内状态点表达）。
    // 保留类名以兼容消费方 cx 组合。
    position: 'relative' as const,
  },
  '@keyframes waitingBounce': {
    '0%, 80%, 100%': { transform: 'translateY(0) scale(0.6)', opacity: 0.35 },
    '40%': { transform: 'translateY(-5px) scale(1)', opacity: 1 },
  },
  '@keyframes agentActiveOutputGlow': {
    '0%, 100%': {
      opacity: 0.16,
      backgroundPosition: '105% 0',
    },
    '50%': {
      opacity: 0.42,
      backgroundPosition: '-15% 0',
    },
  },
}));
