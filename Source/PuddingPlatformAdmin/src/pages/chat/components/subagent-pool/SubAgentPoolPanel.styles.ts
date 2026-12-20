// ── 子代理池面板样式（任务 B 骨架阶段：只做结构，不含动效）──────────
// 颜色全部取自 `src/global.style.ts` 的 Pudding Chat Tokens，禁止硬编码 hex；
// 头像色相是派生数据（见 avatar.ts），通过内联 CSS 变量注入。
import { createStyles } from 'antd-style';

export const TREE_WIDTH = 320;

export const useSubAgentPoolStyles = createStyles(() => ({
  host: {
    display: 'flex',
    flexDirection: 'column' as const,
    minHeight: 0,
    height: '100%',
    width: '100%',
    color: 'var(--pudding-chat-text)',
  },
  toolbar: {
    display: 'flex',
    alignItems: 'center',
    gap: 12,
    padding: '0 0 10px',
    flex: '0 0 auto',
  },
  search: {
    width: TREE_WIDTH,
    maxWidth: '100%',
  },
  sessionToolbar: {
    flexWrap: 'wrap' as const,
  },
  sessionEntry: {
    '& summary': { alignItems: 'center', listStyle: 'none', boxSizing: 'border-box' },
    '& summary::-webkit-details-marker': { display: 'none' },
    '&[open] > summary': { background: 'var(--pudding-chat-surface-muted)' },
    '&[open] > summary > :last-child': { transform: 'rotate(90deg)' },
    '& summary > span': { minWidth: 0, overflowWrap: 'anywhere' },
    '@media (max-width: 600px)': {
      '& summary': { gap: 6, padding: '10px 8px' },
      '& summary > span:first-child': { display: 'none' },
    },
  },
  disclosure: {
    color: 'var(--pudding-chat-text-subtle)',
    fontSize: 11,
  },
  sessionFields: {
    margin: 0,
    padding: '8px 16px',
    '& dd': { margin: 0, whiteSpace: 'pre-wrap' },
    '& dt': { fontWeight: 400 },
    '@media (max-width: 600px)': {
      padding: '6px 8px',
      '& > div': { gridTemplateColumns: '64px minmax(0, 1fr)' },
    },
  },
  count: {
    marginLeft: 'auto',
    fontSize: 12,
    color: 'var(--pudding-chat-text-subtle)',
    fontVariantNumeric: 'tabular-nums' as const,
  },
  body: {
    display: 'grid',
    gridTemplateColumns: `${TREE_WIDTH}px minmax(0, 1fr)`,
    gap: 12,
    minHeight: 0,
    flex: 1,
  },
  tree: {
    display: 'flex',
    flexDirection: 'column' as const,
    minHeight: 0,
    margin: 0,
    padding: 0,
    listStyle: 'none' as const,
    overflow: 'auto',
    border: '1px solid var(--pudding-chat-border)',
    borderRadius: 'var(--pudding-chat-radius-md)',
    background: 'var(--pudding-chat-surface)',
  },
  treeEmpty: {
    padding: 24,
    textAlign: 'center' as const,
    fontSize: 12,
    color: 'var(--pudding-chat-text-subtle)',
  },
  treeItem: {
    display: 'block',
    padding: 0,
    borderBottom: '1px solid var(--pudding-chat-border)',
    '&:last-child': { borderBottom: 0 },
  },
  item: {
    display: 'flex',
    alignItems: 'flex-start',
    gap: 10,
    width: '100%',
    padding: '10px 12px',
    border: 0,
    background: 'transparent',
    textAlign: 'left' as const,
    cursor: 'pointer',
    color: 'inherit',
    font: 'inherit',
    '&:hover': { background: 'var(--pudding-chat-surface-muted)' },
    '&:focus-visible': {
      outline: '2px solid var(--pudding-chat-accent)',
      outlineOffset: -2,
    },
  },
  itemActive: {
    background: 'var(--pudding-chat-accent-soft)',
    '&:hover': { background: 'var(--pudding-chat-accent-soft)' },
  },
  itemMain: {
    display: 'flex',
    flexDirection: 'column' as const,
    gap: 2,
    minWidth: 0,
    flex: 1,
  },
  itemName: {
    fontSize: 13,
    fontWeight: 600,
    lineHeight: '20px',
    overflow: 'hidden',
    whiteSpace: 'nowrap' as const,
    textOverflow: 'ellipsis',
  },
  itemRole: {
    fontSize: 12,
    lineHeight: '18px',
    color: 'var(--pudding-chat-text-subtle)',
    overflow: 'hidden',
    whiteSpace: 'nowrap' as const,
    textOverflow: 'ellipsis',
  },
  itemMeta: {
    fontSize: 11,
    lineHeight: '16px',
    color: 'var(--pudding-chat-text-caption)',
    fontVariantNumeric: 'tabular-nums' as const,
  },
  /**
   * 右侧纵列：状态徽标在上、花费在下。
   *
   * 不把花费拼进 `itemMeta`：那一行已有「任务 N · 最近使用 时刻」，
   * 在 320px 宽度下再拼一段就会折行 —— 而 `itemMeta` 没有 nowrap，
   * 折行会把条目高度拉成两行，列表变得参差不齐。竖排不占横向空间。
   */
  itemRail: {
    display: 'flex',
    flexDirection: 'column' as const,
    alignItems: 'flex-end',
    gap: 2,
    flex: '0 0 auto',
  },
  /** 与徽标右对齐的金额列；tabular-nums 让多条金额能竖向对齐。 */
  itemSpend: {
    fontSize: 11,
    lineHeight: '14px',
    color: 'var(--pudding-chat-text-caption)',
    fontVariantNumeric: 'tabular-nums' as const,
    whiteSpace: 'nowrap' as const,
  },
  avatar: {
    flex: '0 0 auto',
    display: 'inline-flex',
    alignItems: 'center',
    justifyContent: 'center',
    width: 28,
    height: 28,
    borderRadius: '50%',
    fontSize: 12,
    fontWeight: 700,
    color: 'var(--pudding-chat-surface)',
    background: 'hsl(var(--sa-avatar-hue) 42% 44%)',
  },
  avatarText: {
    // avatarKey 是后端标识时按徽标渲染（不猜测 URL，避免 <img> 404 噪声）。
    flex: '0 0 auto',
    display: 'inline-flex',
    alignItems: 'center',
    justifyContent: 'center',
    minWidth: 28,
    height: 28,
    padding: '0 6px',
    borderRadius: 'var(--pudding-chat-radius-sm)',
    border: '1px solid var(--pudding-chat-border)',
    background: 'var(--pudding-chat-surface-muted)',
    fontSize: 11,
    fontWeight: 600,
    color: 'var(--pudding-chat-text-muted)',
  },
  badge: {
    display: 'inline-flex',
    alignItems: 'center',
    gap: 4,
    flex: '0 0 auto',
    padding: '1px 6px',
    borderRadius: 10,
    fontSize: 11,
    fontWeight: 600,
    lineHeight: '16px',
    border: '1px solid transparent',
  },
  dot: {
    width: 6,
    height: 6,
    borderRadius: '50%',
    background: 'currentColor',
  },
  badgeIdle: {
    color: 'var(--pudding-chat-text-muted)',
    background: 'var(--pudding-chat-surface-muted)',
    borderColor: 'var(--pudding-chat-border)',
  },
  badgeBusy: {
    color: 'var(--pudding-chat-accent)',
    background: 'var(--pudding-chat-accent-soft)',
    borderColor: 'var(--pudding-chat-accent-soft)',
  },
  badgeSuccess: {
    color: 'var(--pudding-status-success)',
    background: 'var(--pudding-chat-surface-muted)',
    borderColor: 'var(--pudding-chat-border)',
  },
  badgeSleeping: {
    color: 'var(--pudding-status-waiting)',
    background: 'var(--pudding-chat-surface-muted)',
    borderColor: 'var(--pudding-chat-border)',
  },
  badgeDead: {
    color: 'var(--pudding-chat-danger)',
    background: 'var(--pudding-chat-surface-muted)',
    borderColor: 'var(--pudding-chat-border)',
  },
  detail: {
    display: 'flex',
    flexDirection: 'column' as const,
    minHeight: 0,
    overflow: 'auto',
    padding: 16,
    border: '1px solid var(--pudding-chat-border)',
    borderRadius: 'var(--pudding-chat-radius-md)',
    background: 'var(--pudding-chat-surface)',
  },
  detailHeader: {
    display: 'flex',
    alignItems: 'center',
    gap: 10,
    paddingBottom: 12,
    marginBottom: 12,
    borderBottom: '1px solid var(--pudding-chat-border)',
  },
  detailName: {
    fontSize: 15,
    fontWeight: 700,
    lineHeight: '22px',
  },
  detailResponsibility: {
    marginTop: 4,
    fontSize: 12,
    lineHeight: '20px',
    color: 'var(--pudding-chat-text-muted)',
    whiteSpace: 'pre-wrap' as const,
  },
  detailRow: {
    display: 'grid',
    gridTemplateColumns: '96px minmax(0, 1fr)',
    gap: 8,
    padding: '6px 0',
    fontSize: 12,
    lineHeight: '18px',
  },
  detailLabel: {
    color: 'var(--pudding-chat-text-subtle)',
  },
  detailValue: {
    color: 'var(--pudding-chat-text)',
    wordBreak: 'break-all' as const,
    fontVariantNumeric: 'tabular-nums' as const,
  },
  detailEmpty: {
    margin: 'auto',
    fontSize: 12,
    color: 'var(--pudding-chat-text-subtle)',
  },
  stateBox: {
    margin: 'auto',
    display: 'flex',
    flexDirection: 'column' as const,
    alignItems: 'center',
    gap: 10,
    padding: 40,
    textAlign: 'center' as const,
  },
  stateTitle: {
    fontSize: 13,
    fontWeight: 600,
    color: 'var(--pudding-chat-text)',
  },
  stateText: {
    fontSize: 12,
    lineHeight: '20px',
    color: 'var(--pudding-chat-text-subtle)',
    maxWidth: 420,
    wordBreak: 'break-word' as const,
  },
  stateError: {
    color: 'var(--pudding-chat-danger)',
  },
}));
