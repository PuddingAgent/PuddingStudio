// ── ExecutionFlow 行式 chrome 样式（CU-05，对齐消息 UI §5.1 + §6.1）────────
// 服务 ExecutionDisclosureRow（共享行式折叠 chrome）与 TurnStatus（单行运行态）。
// 行规格（§6.1）：
//  - 可点击区 ≥32px（行高基准 32px）；leading 16px 固定槽；状态点 10px
//  - 标题 14px/22px 600；摘要 13px/20px 单行 ellipsis；行间距 4px
//  - 展开体左缩进对齐行内容（8 + 16 + 8 = 32px），圆角 10px
// token 全部走 --pudding-* / --accent-* 变量，组件内零字面量主色；
// 不触碰 message.styles.ts / process.styles.ts / global.style.ts。
import { createStyles } from 'antd-style';
import {
  CHAT_BLOCK_MAX_HEIGHT,
  scrollFocusRingStyle,
  thinScrollbarStyle,
} from './scrollTokens';

export const useExecutionFlowStyles = createStyles(() => ({
  /** 行容器：非可展开行无 hover/焦点反馈；chevron 占位保持对齐（harness 24px 行，规范下限 28px） */
  row: {
    position: 'relative',
    display: 'flex',
    alignItems: 'center',
    gap: 6,
    minHeight: 28,
    padding: '0 4px',
    boxSizing: 'border-box' as const,
    borderRadius: 6,
    width: '100%',
    maxWidth: '100%',
    transition: 'background 150ms ease',
  },
  /** 可展开行：整行可点（cursor + hover + :focus-visible 焦点环）；可点击区最小 32px（§6 规范）。
   *  S1c 渐进披露：悬停/键盘聚焦时行内 chevron 显现（a11y 硬要求：不得只靠 hover）。 */
  rowClickable: {
    cursor: 'pointer',
    minHeight: 32,
    '&:hover': {
      background:
        'color-mix(in srgb, var(--pudding-chat-text-subtle) 10%, transparent)',
    },
    '&:focus-visible': {
      outline: '2px solid var(--pudding-status-running)',
      outlineOffset: -2,
    },
    '&:hover .execution-flow-chevron': {
      opacity: 1,
    },
    '&:focus-visible .execution-flow-chevron': {
      opacity: 1,
    },
  },
  /** leading 16px 固定槽（状态点 10px / 图标 14–16px） */
  leading: {
    flexShrink: 0,
    display: 'inline-flex',
    alignItems: 'center',
    justifyContent: 'center',
    width: 16,
    height: 28,
  },
  /** 行主体：弹性填充；单行截断由内容自身处理 */
  body: {
    flex: 1,
    minWidth: 0,
    display: 'inline-flex',
    alignItems: 'center',
    gap: 6,
  },
  /** 标题与摘要之间的 2×2px 分隔点（harness 行式 chrome） */
  titleDot: {
    flexShrink: 0,
    width: 2,
    height: 2,
    borderRadius: 1,
    background: 'var(--pudding-chat-text-caption)',
    opacity: 0.85,
  },
  /** 折叠行尾部计量槽（耗时 / exit code）：caption 灰 + tabular-nums，不挤压摘要 */
  duration: {
    flexShrink: 0,
    fontSize: 11,
    lineHeight: '20px',
    color: 'var(--pudding-chat-text-caption)',
    fontVariantNumeric: 'tabular-nums' as const,
    whiteSpace: 'nowrap' as const,
  },
  /** exit code 非零时的错误色计量 */
  durationError: {
    color: 'var(--pudding-status-error)',
  },
  /** running 行扫光（与工具行 toolCallSweep 同参数家族；reasoning/委派行复用） */
  rowSweep: {
    '&::after': {
      content: '""',
      position: 'absolute',
      top: 0,
      left: 0,
      height: '100%',
      width: '38%',
      background:
        'linear-gradient(100deg, transparent, color-mix(in srgb, var(--pudding-status-running) 12%, transparent), transparent)',
      transform: 'translateX(-130%)',
      animation: 'executionFlowRowSweep 1.7s ease-in-out infinite',
      pointerEvents: 'none' as const,
    },
    overflow: 'hidden',
    '@media (prefers-reduced-motion: reduce)': {
      '&::after': {
        animation: 'none',
        transform: 'none',
        opacity: 0.16,
      },
    },
  },
  '@keyframes executionFlowRowSweep': {
    '0%': { transform: 'translateX(-130%)' },
    '55%, 100%': { transform: 'translateX(360%)' },
  },
  /** chevron 16px 固定槽；S1c 渐进披露：非悬停/未聚焦时 opacity:0 不可见，占位尺寸保留（行首不跳动）；
   *  悬停/:focus-visible 显现由 rowClickable 后代规则点亮；展开方向翻转由字符 ▸/▾ 表达 */
  chevron: {
    flexShrink: 0,
    display: 'inline-flex',
    alignItems: 'center',
    justifyContent: 'center',
    width: 16,
    height: 28,
    fontSize: 10,
    lineHeight: 1,
    color: 'var(--pudding-chat-text-caption)',
    transition: 'transform 150ms ease, opacity 150ms ease',
    opacity: 0,
  },
  chevronPlaceholder: {
    visibility: 'hidden',
  },
  /** 展开体：左缩进对齐行内容（leading 16 + gap 6 = 22px）；圆角 10px；表面由消费方定义 */
  expanded: {
    padding: '2px 8px 6px 22px',
    boxSizing: 'border-box' as const,
    maxWidth: '100%',
  },

  // ── TurnStatus（CU-05 §5.1；2026-10-03 视觉重设计：胶囊状态条）──
  turnStatusRow: {
    display: 'inline-flex',
    alignItems: 'center',
    gap: 7,
    minWidth: 0,
    color: 'var(--pudding-chat-text-secondary)',
    fontSize: 12,
    lineHeight: '20px',
  },
  waitingDots: {
    display: 'inline-flex',
    gap: 3,
    '& i': {
      width: 4,
      height: 4,
      borderRadius: '50%',
      background: 'currentColor',
      animation: 'turnWaitPulse 1.3s ease-in-out infinite',
    },
    '& i:nth-child(2)': { animationDelay: '150ms' },
    '& i:nth-child(3)': { animationDelay: '300ms' },
    '@media (prefers-reduced-motion: reduce)': { '& i': { animation: 'none' } },
  },
  '@keyframes turnWaitPulse': {
    '0%, 70%, 100%': { opacity: 0.35 },
    '35%': { opacity: 1 },
  },
  orbHost: {
    display: 'inline-flex',
    width: 20,
    height: 20,
    flexShrink: 0,
  },
  turnStatusLabel: {
    whiteSpace: 'nowrap',
    overflow: 'hidden',
    textOverflow: 'ellipsis',
  },
  turnStatusElapsed: {
    whiteSpace: 'nowrap',
    fontVariantNumeric: 'tabular-nums',
  },

  // ── ReasoningDisclosureRow（CU-06 §5.1 + §6.1 + 行为链 §3.3 计量 chip）──
  /** reasoning 标题「思考」：14px/22px 500（过程行标题 = secondary 档） */
  reasoningTitle: {
    fontSize: 14,
    fontWeight: 500,
    lineHeight: '22px',
    color: 'var(--pudding-chat-text-secondary)',
    whiteSpace: 'nowrap' as const,
  },
  /** 摘要单行 ellipsis：13px/20px，过程正文 = tertiary 档 */
  reasoningSummary: {
    fontSize: 13,
    lineHeight: '20px',
    color: 'var(--pudding-chat-text-tertiary)',
    whiteSpace: 'nowrap' as const,
    overflow: 'hidden',
    textOverflow: 'ellipsis',
    minWidth: 0,
  },
  /** 完成态计量 chip：「思考 · 12s」（tertiary 底 pill，对齐 harness "Thought for Ns"） */
  reasoningChip: {
    flexShrink: 0,
    fontSize: 11,
    lineHeight: '18px',
    padding: '0 8px',
    borderRadius: 999,
    // 用户反馈（2026-09-19）「颜色和对比度」：caption(#ab9c8e) 在浅底上对比度偏低，
    // 升为 tertiary 档，与过程正文摘要同一档。
    color: 'var(--pudding-chat-text-tertiary)',
    background:
      'color-mix(in srgb, var(--pudding-chat-text-tertiary) 12%, transparent)',
    fontVariantNumeric: 'tabular-nums' as const,
    whiteSpace: 'nowrap' as const,
  },
  /** 展开内容容器：标题/复制/正文纵向排布 */
  reasoningWrap: {
    display: 'flex',
    flexDirection: 'column' as const,
    gap: 6,
  },
  /** 复制按钮：小号次级文案按钮 */
  reasoningCopy: {
    alignSelf: 'flex-start' as const,
    fontSize: 11,
    lineHeight: '20px',
    color: 'var(--pudding-chat-text-caption)',
    background: 'transparent',
    border: 'none' as const,
    padding: 0,
    cursor: 'pointer',
    textDecoration: 'underline',
  },
  /** 展开体：完整可审计文本，块级限高内滚（token CHAT_BLOCK_MAX_HEIGHT=320；测试断言 max-height:320px / overflow:auto）；键盘可聚焦滚动 */
  reasoningBody: {
    maxHeight: CHAT_BLOCK_MAX_HEIGHT,
    overflow: 'auto',
    borderRadius: 8,
    // 用户反馈（2026-09-19）「颜色和对比度」：推理正文是散文而非代码，而
    // --pudding-chat-text(#1a1a2e) 落在 --pudding-chat-code-bg(#1e2430) 上
    // 对比度约 1.03:1（几乎不可读）。改用工具卡灰阶浅底 + 对应前景色，
    // 与 toolcall IN/OUT 参数面板同一族 token（浅/深主题均已定义）。
    background: 'var(--pudding-toolcard-bg)',
    border: '1px solid var(--pudding-toolcard-border)',
    padding: '8px 10px',
    boxSizing: 'border-box' as const,
    ...thinScrollbarStyle,
    ...scrollFocusRingStyle,
  },
  /** pre 保留换行；字体继承 UI 字体（推理是散文，等宽小字号可读性差） */
  reasoningText: {
    margin: 0,
    fontSize: 13,
    lineHeight: 1.65,
    fontFamily: 'inherit',
    color: 'var(--pudding-toolcard-fg)',
    whiteSpace: 'pre-wrap' as const,
    wordBreak: 'break-word' as const,
  },

  // ── ReasoningDisclosureRow inline-full（I-10 §7.8：行为组内完整推理自然换行，无二级披露）──
  /** 行容器：同执行流行左边界（16px leading 槽），纵向承载 meta + 全文 */
  reasoningFullRow: {
    display: 'flex',
    alignItems: 'flex-start' as const,
    gap: 6,
    width: '100%',
    maxWidth: '100%',
    padding: '2px 4px',
    boxSizing: 'border-box' as const,
  },
  /** 内容列：弹性填充 + minWidth:0，允许内部文本任意断行 */
  reasoningFullContent: {
    flex: 1,
    minWidth: 0,
    display: 'flex',
    flexDirection: 'column' as const,
    gap: 2,
  },
  /** 「思考 · 12s」meta：secondary 档（caption #ab9c8e 在浅底上对比度仅 ~2.1:1，过弱） */
  reasoningFullMeta: {
    fontSize: 11.5,
    lineHeight: '18px',
    color: 'var(--pudding-chat-text-tertiary)',
    fontVariantNumeric: 'tabular-nums' as const,
  },
  /** 完整推理正文：自然换行（禁止复用 reasoningSummary 的 nowrap/ellipsis 类名）；块级限高内滚（看板卡 73c87ea8，与 reasoningBody 同源 token） */
  reasoningFullText: {
    margin: 0,
    fontSize: 13,
    lineHeight: 1.65,
    color: 'var(--pudding-toolcard-fg)',
    whiteSpace: 'pre-wrap' as const,
    overflowWrap: 'anywhere' as const,
    wordBreak: 'break-word' as const,
    minWidth: 0,
    maxHeight: CHAT_BLOCK_MAX_HEIGHT,
    overflow: 'auto',
    // 用户反馈（2026-09-19）「颜色和对比度」：原用 --pudding-chat-code-bg 深底
    // 配 --pudding-chat-text 深字，对比度约 1.03:1 —— 几乎不可读。改用工具卡
    // 灰阶底/前景（与折叠展开体 reasoningBody 同源）。
    background: 'var(--pudding-toolcard-bg)',
    border: '1px solid var(--pudding-toolcard-border)',
    borderRadius: 8,
    padding: '8px 10px',
    boxSizing: 'border-box' as const,
    ...thinScrollbarStyle,
    ...scrollFocusRingStyle,
  },

  // ── TurnContentStream（AgentTurnCard 重构：正文段 ⇄ 行为组内容块流）──
  /** 内容块流容器：与时间线同规格（gap 4 / 随卡宽 100% 铺满，无固定 px 上限） */
  turnContentStream: {
    display: 'flex',
    flexDirection: 'column' as const,
    gap: 4,
    width: '100%',
    maxWidth: '100%',
    boxSizing: 'border-box' as const,
  },
  readingDisclosure: {
    minWidth: 0,
    width: '100%',
  },
  readingPreview: {
    overflow: 'hidden',
    display: 'flow-root',
    maskImage: 'linear-gradient(to bottom, black calc(100% - 32px), transparent)',
  },
  readingToggle: {
    display: 'block',
    border: 0,
    borderRadius: 6,
    padding: '6px 8px',
    marginTop: 4,
    background: 'transparent',
    color: 'var(--pudding-chat-accent)',
    fontSize: 12,
    lineHeight: '20px',
    cursor: 'pointer',
    '&:hover': { background: 'var(--pudding-chat-code-bg)' },
    '&:focus-visible': { outline: '2px solid currentColor', outlineOffset: 2 },
  },
  /** 行为组容器：仅承载组头折叠行 + 展开体，不叠加容器级 margin */
  activityGroup: {
    width: '100%',
    maxWidth: '100%',
  },
  /** 组展开体：成员行纵向排布 */
  activityGroupBody: {
    display: 'flex',
    flexDirection: 'column' as const,
    gap: 4,
  },
  /** 超长 Turn/行为组的渐进揭示入口；默认只挂载最新窗口，旧内容按需恢复。 */
  trajectoryWindowButton: {
    alignSelf: 'flex-start',
    border: 0,
    padding: '2px 0',
    background: 'transparent',
    color: 'var(--pudding-chat-text-tertiary)',
    fontSize: 12,
    lineHeight: '20px',
    cursor: 'pointer',
    '&:hover': {
      color: 'var(--pudding-chat-accent)',
    },
  },
  /** 交错文本段：与正文同款排版（15/1.75 全宽），区别于过程行的 tertiary 灰阶 */
  timelineMessageSegment: {
    width: '100%',
    maxWidth: '100%',
    fontSize: 15,
    lineHeight: 1.75,
    color: 'var(--pudding-chat-text)',
    wordBreak: 'break-word' as const,
    marginTop: 2,
    marginBottom: 2,
  },

  // ── TurnStatsLine（行为链 §3.3：turn 终态计量行）──  /** 统计行：正文下方一行 caption 灰计量（harness StatsLine 同语义） */
  statsLine: {
    display: 'flex',
    flexWrap: 'wrap',
    alignItems: 'center',
    gap: '2px 14px',
    marginTop: 6,
    // 对齐气泡内文本左边缘：气泡 1px 边框 + 14px 内边距。
    paddingInlineStart: 15,
    fontSize: 12,
    lineHeight: '20px',
    color: 'var(--pudding-chat-text-secondary)',
    fontVariantNumeric: 'tabular-nums',
    '& > span': { maxWidth: '100%', overflowWrap: 'anywhere' },
  },
  statsDetails: {
    width: 'fit-content',
    maxWidth: '100%',
    '& summary': { cursor: 'pointer', listStyle: 'none' },
    '& summary::-webkit-details-marker': { display: 'none' },
    '& summary:hover, & summary:focus-visible': { color: 'var(--pudding-chat-text)' },
    '& summary > span:last-child::after': {
      content: '""',
      display: 'inline-block',
      width: 5,
      height: 5,
      margin: '0 3px 3px 9px',
      borderRight: '1px solid currentColor',
      borderBottom: '1px solid currentColor',
      transform: 'rotate(45deg)',
    },
    '&[open] summary > span:last-child::after': { transform: 'rotate(225deg)' },
  },
  statsBreakdown: {
    marginTop: 4,
    padding: '6px 10px',
    borderLeft: '2px solid var(--pudding-chat-text-caption)',
    color: 'var(--pudding-chat-text-secondary)',
    fontSize: 12,
    lineHeight: '21px',
    fontVariantNumeric: 'tabular-nums',
    overflowWrap: 'anywhere',
  },
}));
