// ── user styles ─────────────────────────────────
import { createStyles } from 'antd-style';
import { MEDIA_MOBILE } from '@/utils/viewport';

export const useUserStyles = createStyles(() => ({
  userContent: { alignItems: 'flex-end' },
  userRow: { justifyContent: 'flex-end' },
  sendingText: { color: 'var(--earth-brown)', opacity: 0.7, fontSize: 12 },
  userAvatarGroup: {
    display: 'flex',
    gap: 12,
    width: '100%',
    alignItems: 'flex-start',
    flexDirection: 'row-reverse' as const,
  },
  userMetaRow: {
    maxWidth: '100%',
    display: 'flex',
    alignItems: 'center',
    gap: 8,
    // 与 agent 侧 agentHeaderRow 的 marginBottom 4 对称（2026-09-19 头部对齐改造）。
    marginBottom: 4,
    // 右轴对齐机制（2026-09-19 头像上移，与 agent 侧对称）：头像由 userBubbleRow
    // 迁入本行最右，本行右边界即头像右边缘；气泡行不再含头像，气泡右边界同样
    // 落在该右轴上——故原 paddingRight 40（为头像让位）已失效并移除。
    minHeight: 20,
  },
  // 元信息行与 agent 侧（agentNameText / agentTimeText）逐项对称：
  // 同字号 12px、同灰度、同字重。
  userNameText: {
    [`@media ${MEDIA_MOBILE}`]: { minWidth: 0, overflowWrap: 'anywhere' },
    fontSize: 12,
    fontWeight: 600,
    color: 'var(--pudding-chat-text-muted, #6b7280)',
    lineHeight: '20px',
  },
  userTimeText: {
    fontSize: 12,
    color: 'var(--pudding-chat-text-muted, #6b7280)',
    lineHeight: '20px',
  },
  userBubbleRow: {
    display: 'flex',
    alignItems: 'flex-end',
    // 原 gap 8 只用于分隔「气泡 / 头像」两列，头像上移后已无第二列。
    maxWidth: '100%',
  },
  userBubbleArea: {
    display: 'flex',
    flexDirection: 'column' as const,
    alignItems: 'flex-end',
    minWidth: 0,
    flex: '0 1 auto',
  },
  userBubbleNew: {
    position: 'relative' as const,
    background: 'color-mix(in srgb, var(--pudding-chat-text) 6%, var(--pudding-chat-surface))',
    border: 'none',
    // 与 agent 气泡同圆角（16px，仅靠头像一侧的角收为 5px）与内边距。
    borderRadius: '16px 5px 16px 16px',
    padding: '10px 14px',
    [`@media ${MEDIA_MOBILE}`]: { padding: '8px 10px', maxWidth: '100%' },
    minWidth: 56,
    boxSizing: 'border-box' as const,
    fontSize: 15,
    lineHeight: 1.65,
    color: 'var(--text-primary)',
    wordBreak: 'break-word' as const,
    whiteSpace: 'pre-wrap' as const,
    contain: 'layout style',
    boxShadow: 'none',
    transition: 'background 200ms ease',
  },
  userBubbleEntrance: {
    transformOrigin: 'bottom right',
    animation:
      'messageGlowIn 680ms ease-out, messageBounceIn 460ms cubic-bezier(0.22, 1, 0.36, 1)',
    animationFillMode: 'backwards',
    '@media (prefers-reduced-motion: reduce)': {
      animation: 'none',
    },
  },
  userBubbleSending: {
    opacity: 0.7,
  },
  /** 视觉输入（图片/摄像头）气泡内嵌图片 */
  userVisionImageWrap: {
    display: 'flex',
    flexDirection: 'column' as const,
    gap: 6,
  },
  userVisionGallery: {
    display: 'grid',
    gridTemplateColumns: 'repeat(2, minmax(0, 1fr))',
    gap: 6,
    '&:has(> :only-child)': {
      gridTemplateColumns: 'minmax(0, 1fr)',
    },
  },
  userVisionImage: {
    display: 'block',
    maxWidth: 280,
    maxHeight: 200,
    width: '100%',
    borderRadius: 8,
    objectFit: 'cover' as const,
    cursor: 'zoom-in' as const,
    border: '1px solid',
    borderColor: 'color-mix(in srgb, var(--accent-purple) 22%, transparent)',
    transition: 'transform 200ms ease, box-shadow 200ms ease',
    '&:hover': {
      transform: 'scale(1.02)',
      boxShadow: '0 4px 14px rgba(0,0,0,0.12)',
    },
  },
  userVisionImageFallback: {
    display: 'flex',
    alignItems: 'center',
    gap: 6,
    padding: '8px 12px',
    fontSize: 12,
    color: 'var(--earth-brown)',
    opacity: 0.7,
  },
  userSendingIndicator: {
    fontSize: 11,
    color: 'var(--earth-brown)',
    opacity: 0.5,
    marginTop: 2,
    paddingRight: 4,
  },
  userAvatarShell: {
    flex: '0 0 auto',
  },
  userAvatarFallback: {
    background:
      'color-mix(in srgb, var(--accent-purple) 15%, var(--soft-white))',
    color: 'var(--accent-purple)',
    border: '1px solid',
    borderColor: 'color-mix(in srgb, var(--accent-purple) 20%, transparent)',
  },
  typewriterLiveText: {
    whiteSpace: 'pre-wrap' as const,
    wordBreak: 'break-word' as const,
    overflowWrap: 'anywhere' as const,
  },
  liveTextSpan: {
    whiteSpace: 'pre-wrap' as const,
    wordBreak: 'break-word' as const,
  },
}));
