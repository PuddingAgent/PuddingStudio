import { useRichMarkdownStyles } from '@/components/markdown/markdown.styles';
import { RichMarkdown } from '@/components/markdown/RichMarkdown';
import React from 'react';
import { useTaskBoardStyles } from './styles';

/**
 * 将 Markdown 文本清洗为单行/多行卡片预览用的纯文本摘要。
 * 去除标题 `#`、粗斜体 `*`/`_`、行内代码反引号、代码块围栏、链接语法与列表前缀，
 * 避免看板卡片出现 `## 2026-09-21 ... **xxx**` 这类原始标记。
 */
export function stripMarkdownPreview(markdown?: string): string {
  if (!markdown) return '';
  return markdown
    .replace(/```[\s\S]*?```/g, (block) =>
      block.replace(/^```[^\n]*\n?/, '').replace(/```$/, ''),
    )
    .replace(/^#{1,6}\s+/gm, '')
    .replace(/!\[([^\]]*)\]\([^)]*\)/g, '$1')
    .replace(/\[([^\]]+)\]\([^)]*\)/g, '$1')
    .replace(/`([^`]+)`/g, '$1')
    .replace(/(\*\*|__)(.*?)\1/g, '$2')
    .replace(/(\*|_)(.*?)\1/g, '$2')
    .replace(/~~(.*?)~~/g, '$1')
    .replace(/^\s*>\s?/gm, '')
    .replace(/^\s*[-*+]\s+/gm, '')
    .replace(/^\s*\d+\.\s+/gm, '')
    .replace(/\s+/g, ' ')
    .trim();
}

export interface TaskMarkdownProps {
  content?: string;
  workspaceId?: string;
  emptyText?: string;
  compact?: boolean;
}

/** 任务侧保留 HTML 字面文本，外链安全打开，仅加载当前工作区图片。 */
export const TaskMarkdown: React.FC<TaskMarkdownProps> = ({
  content,
  workspaceId,
  emptyText = '—',
  compact = false,
}) => {
  const { styles, cx } = useTaskBoardStyles();
  const { styles: richStyles } = useRichMarkdownStyles();
  const trimmed = (content ?? '').trim();

  if (!trimmed) {
    return <span className={styles.emptyPlaceholder}>{emptyText}</span>;
  }

  return (
    <div
      className={cx(styles.markdown, compact && styles.markdownCompact)}
      data-testid="task-markdown"
    >
      <RichMarkdown
        content={trimmed}
        workspaceId={workspaceId}
        styles={richStyles}
      />
    </div>
  );
};

export default TaskMarkdown;
