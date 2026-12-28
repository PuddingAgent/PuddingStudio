// ── ToolCallRow 工具调用行样式（P1-1，对齐 deepseek-harness D5 ToolRow）──
// 单行 24px 摘要（StateDot + 工具名 + 2×2 分隔点 + summary FILL）+ 整行展开 IN/OUT 卡。
// token 全部走 --pudding-* / --accent-* 变量，组件内零字面量主色；
// 不触碰 message.styles.ts / process.styles.ts / global.style.ts。
import { createStyles } from 'antd-style';
import { MEDIA_MOBILE } from '@/utils/viewport';
import {
  CHAT_TOOLCARD_MAX_HEIGHT,
  scrollFocusRingStyle,
  thinScrollbarStyle,
} from './scrollTokens';

export const useToolCallStyles = createStyles(() => ({
  /** 列表容器：仅在有 tool_call 行时渲染 */
  list: {
    display: 'flex',
    flexDirection: 'column',
    gap: 4,
    width: '100%',
    maxWidth: '100%',
    marginTop: 6,
    boxSizing: 'border-box' as const,
  },
  /** 单行：24px 高；button role 整行可点；hover/focus-visible 反馈 */
  row: {
    position: 'relative',
    display: 'flex',
    alignItems: 'center',
    gap: 8,
    minHeight: 24,
    padding: '0 8px',
    boxSizing: 'border-box' as const,
    borderRadius: 6,
    cursor: 'pointer',
    transition: 'background 150ms ease',
    overflow: 'hidden',
    '&:hover': {
      background:
        'color-mix(in srgb, var(--pudding-chat-text-subtle) 10%, transparent)',
    },
    '&:focus-visible': {
      outline: '2px solid var(--pudding-status-running)',
      outlineOffset: -2,
    },
  },
  /** running 行：CSS sweep 扫光（prefers-reduced-motion 降级为静态弱光） */
  rowRunning: {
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
      animation: 'toolCallSweep 1.7s ease-in-out infinite',
      pointerEvents: 'none' as const,
    },
    '@media (prefers-reduced-motion: reduce)': {
      '&::after': {
        animation: 'none',
        transform: 'none',
        opacity: 0.16,
      },
    },
  },
  '@keyframes toolCallSweep': {
    '0%': { transform: 'translateX(-130%)' },
    '55%, 100%': { transform: 'translateX(360%)' },
  },
  /** leading：16px 状态点（StateDot） */
  leading: {
    flexShrink: 0,
    display: 'inline-flex',
    alignItems: 'center',
    justifyContent: 'center',
    width: 16,
    height: 24,
  },
  /** 工具名 14px（过程行标题 = secondary 档，§3.2） */
  title: {
    flexShrink: 0,
    fontSize: 14,
    fontWeight: 600,
    lineHeight: '24px',
    whiteSpace: 'nowrap' as const,
    color: 'var(--pudding-chat-text-secondary)',
  },
  /** 2×2 分隔点（caption 档） */
  dotGrid: {
    flexShrink: 0,
    display: 'grid',
    gridTemplateColumns: 'repeat(2, 2px)',
    gridTemplateRows: 'repeat(2, 2px)',
    gap: 2,
  },
  dot: {
    width: 2,
    height: 2,
    borderRadius: '50%',
    background: 'var(--pudding-chat-text-caption)',
    opacity: 0.55,
  },
  /** summary FILL 单行截断（过程正文 = tertiary 档） */
  summary: {
    flex: 1,
    minWidth: 0,
    fontSize: 12,
    lineHeight: '24px',
    whiteSpace: 'nowrap' as const,
    overflow: 'hidden',
    textOverflow: 'ellipsis',
    color: 'var(--pudding-chat-text-tertiary)',
  },
  /** error 摘要：红色（错误首行） */
  summaryError: {
    color: 'var(--pudding-status-error)',
  },
  /** 标题换行安全（I-10 §7.8）：长工具名自然折行，替代强制 nowrap 挤压摘要 */
  titleWrap: {
    whiteSpace: 'normal' as const,
    overflowWrap: 'anywhere' as const,
    wordBreak: 'break-word' as const,
  },
  /**
   * 多行摘要（I-10 §7.8）：主参数 command/path/query/task 原文自然换行，
   * 替代单行 ellipsis；有界截断在数据层（truncateMultiline）完成，样式只管换行。
   */
  summaryMulti: {
    flex: 1,
    minWidth: 0,
    fontSize: 12,
    lineHeight: '20px',
    whiteSpace: 'pre-wrap' as const,
    overflowWrap: 'anywhere' as const,
    wordBreak: 'break-word' as const,
    color: 'var(--pudding-chat-text-tertiary)',
  },
  /** chevron：展开旋转 180°（caption 档） */
  chevron: {
    flexShrink: 0,
    display: 'inline-flex',
    alignItems: 'center',
    justifyContent: 'center',
    width: 16,
    height: 24,
    fontSize: 10,
    lineHeight: 1,
    color: 'var(--pudding-chat-text-caption)',
    transition: 'transform 150ms ease',
  },
  chevronOpen: {
    transform: 'rotate(180deg)',
  },
  /** 展开体：IN/OUT 卡列 */
  expanded: {
    display: 'flex',
    flexDirection: 'column',
    gap: 6,
    padding: '0 8px 6px 32px',
    boxSizing: 'border-box' as const,
  },
  /** IN/OUT 卡：深底 + 等宽 + 块级限高内滚（token CHAT_TOOLCARD_MAX_HEIGHT=260；presentation 卡沿用）；键盘可聚焦滚动（看板卡 73c87ea8） */
  card: {
    position: 'relative',
    maxHeight: CHAT_TOOLCARD_MAX_HEIGHT,
    minWidth: 0,
    maxWidth: '100%',
    [`@media ${MEDIA_MOBILE}`]: { '& pre': { whiteSpace: 'pre', wordBreak: 'normal' } },
    overflow: 'auto',
    borderRadius: 6,
    background: 'var(--pudding-chat-code-bg)',
    border: '1px solid color-mix(in srgb, #e6edf3 12%, transparent)',
    ...thinScrollbarStyle,
    ...scrollFocusRingStyle,
  },
  /**
   * IN/OUT 参数面板：走主题感知变量（浅色=灰阶浅底，深色=终端深底）。
   * 参数是结构化数据而非代码内容，浅色主题下不再套大块深底；
   * 终端/diff presentation 卡仍用上方 card（深底质感是 renderer 约定）。
   */
  docCard: {
    position: 'relative',
    maxHeight: CHAT_TOOLCARD_MAX_HEIGHT,
    minWidth: 0,
    maxWidth: '100%',
    [`@media ${MEDIA_MOBILE}`]: { '& pre': { whiteSpace: 'pre', wordBreak: 'normal' } },
    overflow: 'auto',
    borderRadius: 6,
    background: 'var(--pudding-toolcard-bg)',
    border: '1px solid var(--pudding-toolcard-border)',
    ...thinScrollbarStyle,
    ...scrollFocusRingStyle,
  },
  /** sticky 标签：随卡滚动吸附顶部（doc 版，主题感知） */
  docLabel: {
    position: 'sticky',
    top: 0,
    zIndex: 2,
    padding: '4px 10px',
    fontSize: 10,
    fontWeight: 700,
    letterSpacing: '0.08em',
    lineHeight: '16px',
    fontFamily: "'Cascadia Code', 'Fira Code', 'JetBrains Mono', monospace",
    background: 'var(--pudding-toolcard-bg)',
    color: 'var(--pudding-toolcard-fg)',
    opacity: 0.9,
    borderBottom: '1px solid var(--pudding-toolcard-border)',
    userSelect: 'none' as const,
    pointerEvents: 'none' as const,
  },
  /** 卡内容：等宽字体（doc 版，主题感知） */
  docPre: {
    margin: 0,
    padding: '8px 10px 10px',
    fontSize: 12,
    lineHeight: 1.55,
    fontFamily: "'Cascadia Code', 'Fira Code', 'JetBrains Mono', monospace",
    color: 'var(--pudding-toolcard-fg)',
    whiteSpace: 'pre-wrap' as const,
    wordBreak: 'break-word' as const,
  },
  /** sticky 标签：随卡滚动吸附顶部 */
  cardLabel: {
    position: 'sticky',
    top: 0,
    zIndex: 2,
    padding: '4px 10px',
    fontSize: 10,
    fontWeight: 700,
    letterSpacing: '0.08em',
    lineHeight: '16px',
    fontFamily: "'Cascadia Code', 'Fira Code', 'JetBrains Mono', monospace",
    background: 'var(--pudding-chat-code-bg)',
    color: '#e6edf3',
    opacity: 0.9,
    borderBottom: '1px solid color-mix(in srgb, #e6edf3 14%, transparent)',
    userSelect: 'none' as const,
    pointerEvents: 'none' as const,
  },
  /** error 时 OUT 标签红 */
  cardLabelError: {
    color: 'var(--pudding-status-error)',
    opacity: 1,
  },
  /** 卡内容：等宽字体 + 浅字（深底） */
  cardPre: {
    margin: 0,
    padding: '8px 10px 10px',
    fontSize: 12,
    lineHeight: 1.55,
    fontFamily: "'Cascadia Code', 'Fira Code', 'JetBrains Mono', monospace",
    color: '#e6edf3',
    whiteSpace: 'pre-wrap' as const,
    wordBreak: 'break-word' as const,
  },
  /** 代码块语言标签条（S1 批注 2）：sticky 吸附卡顶，对齐 cardLabel 视觉族 */
  langBar: {
    position: 'sticky',
    top: 0,
    zIndex: 2,
    padding: '4px 10px',
    background: 'var(--pudding-chat-code-bg)',
    borderBottom: '1px solid color-mix(in srgb, #e6edf3 14%, transparent)',
    userSelect: 'none' as const,
  },
  /** 语言标签本体：mono 小字（与 cardLabel 同族，弱化透明度） */
  langTag: {
    fontSize: 10,
    fontWeight: 700,
    letterSpacing: '0.08em',
    lineHeight: '16px',
    fontFamily: "'Cascadia Code', 'Fira Code', 'JetBrains Mono', monospace",
    color: '#e6edf3',
    opacity: 0.75,
  },
  /** error 时 OUT 首行红 */
  errorText: {
    color: 'var(--pudding-status-error)',
  },
  /** 超长输出：查看完整输出按钮（验收 4） */
  outExpand: {
    display: 'inline-flex',
    margin: '4px 0 0 0',
    padding: '4px 10px',
    fontSize: 11,
    lineHeight: 1.4,
    color: 'var(--pudding-chat-text)',
    background:
      'color-mix(in srgb, var(--pudding-chat-text-subtle) 10%, transparent)',
    border:
      '1px solid color-mix(in srgb, var(--pudding-chat-text-subtle) 24%, transparent)',
    borderRadius: 6,
    cursor: 'pointer',
    userSelect: 'none' as const,
    '&:hover': {
      background:
        'color-mix(in srgb, var(--pudding-chat-text-subtle) 16%, transparent)',
    },
    '&:focus-visible': {
      outline: '2px solid var(--pudding-status-running)',
      outlineOffset: -2,
    },
  },
  /** 展开体底部结果态行（S1 批注 2）：✓ 运行成功（success 色） */
  resultRow: {
    display: 'inline-flex',
    alignItems: 'center',
    gap: 6,
    fontSize: 11,
    lineHeight: '16px',
    color: 'var(--pudding-status-success)',
    userSelect: 'none' as const,
  },
  /** 失败态：✕ 运行失败（error 色） */
  resultRowError: {
    color: 'var(--pudding-status-error)',
  },
  /** 折叠行尾部 diff 摘要（S1b 批注 1）：`编辑 <path> +N −N`，沿用 duration 槽字号族 */
  diffSummary: {
    flexShrink: 0,
    display: 'inline-flex',
    alignItems: 'center',
    gap: 4,
    maxWidth: '40%',
    fontSize: 11,
    lineHeight: '20px',
    fontVariantNumeric: 'tabular-nums' as const,
    whiteSpace: 'nowrap' as const,
  },
  /** 弱化动作前缀「编辑」（caption 档） */
  diffAction: {
    color: 'var(--pudding-chat-text-caption)',
  },
  /** 目标文件路径（tertiary 档；超长省略，完整路径走 title 悬停） */
  diffPath: {
    minWidth: 0,
    overflow: 'hidden',
    textOverflow: 'ellipsis',
    color: 'var(--pudding-chat-text-tertiary)',
  },
  /** +N：成功色 token */
  diffAdds: {
    color: 'var(--pudding-status-success)',
  },
  /** −N：错误色 token */
  diffDels: {
    color: 'var(--pudding-status-error)',
  },

  // ── ToolCallTree（CU-07 递归调用树）──
  /** 单分支容器：子列表缩进在其下方 */
  treeBranch: {
    display: 'flex',
    flexDirection: 'column',
    gap: 0,
  },
  /** 子列表：左缩进 24px（相对父行）+ 左侧竖线（调用树层级视觉） */
  treeChildren: {
    display: 'flex',
    flexDirection: 'column',
    gap: 4,
    marginLeft: 24,
    paddingLeft: 8,
    borderLeft: '1px solid color-mix(in srgb, var(--pudding-chat-text-subtle) 24%, transparent)',
    boxSizing: 'border-box' as const,
  },
}));
