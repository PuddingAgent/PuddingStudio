import { createStyles } from 'antd-style';
import { markdownStyles } from '@/components/markdown/markdown.styles';

export const useMarkdownStyles = createStyles(() => ({
  ...markdownStyles,
  deliverableLink: {
    border: 0,
    padding: 0,
    background: 'transparent',
    color: 'var(--pudding-chat-accent)',
    font: 'inherit',
    textAlign: 'inherit' as const,
    cursor: 'pointer',
    overflowWrap: 'anywhere' as const,
    textDecoration: 'underline',
    textUnderlineOffset: '0.18em',
    '& code': { color: 'inherit' },
  },
  // ── P0-1：Agent 错误摘要行（批 B 范围内唯一可改的样式文件；类名并入聚合 styles，
  //    由 AgentMessageBubble 经 useChatMessageStyles 消费）──
  agentErrorSummaryRow: {
    display: 'flex',
    alignItems: 'center' as const,
    gap: 6,
    padding: '6px 4px 0',
    flexWrap: 'wrap' as const,
  },
  agentErrorSummaryTitle: {
    fontSize: 12,
    lineHeight: '16px',
    fontWeight: 600,
    color: 'var(--pudding-status-error)',
    whiteSpace: 'nowrap' as const,
    userSelect: 'none' as const,
  },
  // cancelled 态标题用警告色（--pudding-status-waiting 为已定义的双主题 token）
  agentErrorSummaryTitleWarning: {
    color: 'var(--pudding-status-waiting)',
  },
  agentErrorSummaryText: {
    fontSize: 12,
    lineHeight: '16px',
    color: 'var(--pudding-chat-text-muted)',
    overflow: 'hidden',
    textOverflow: 'ellipsis',
    whiteSpace: 'nowrap' as const,
    minWidth: 0,
    flex: '1 1 auto',
  },
  artifactImageWrap: {
    display: 'block',
    maxWidth: '100%',
    margin: '10px 0',
    lineHeight: 0,
  },
  artifactImage: {
    display: 'block',
    maxWidth: '100%',
    maxHeight: '70vh',
    width: 'auto',
    height: 'auto',
    borderRadius: 10,
    objectFit: 'contain' as const,
    boxShadow: '0 4px 18px color-mix(in srgb, var(--earth-brown) 14%, transparent)',
  },
  inkChunk: {
    display: 'inline' as const,
  },
  '@keyframes inkBloom': {
    '0%': { opacity: 0.35 },
    '100%': { opacity: 1 },
  },
  inkCursor: {
    display: 'inline-block' as const,
    width: 2,
    height: '1em',
    marginLeft: 2,
    verticalAlign: '-0.12em',
    background: 'color-mix(in srgb, var(--earth-brown) 55%, transparent)',
    animation: 'inkCursorBreath 1.4s ease-in-out infinite',
  },
  '@keyframes inkCursorBreath': {
    '0%, 100%': { opacity: 0.28 },
    '50%': { opacity: 0.75 },
  },
}));
