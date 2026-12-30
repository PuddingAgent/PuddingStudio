import { TaskPicture, TaskPictureGroup } from '@/components/tasks/TaskPicture';
import React from 'react';
import ReactMarkdown from 'react-markdown';
import remarkGfm from 'remark-gfm';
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

/**
 * 任务描述 / 验收标准 / 备注的安全 Markdown 渲染器。
 *
 * 安全约定（对齐 MarkdownPreview）：
 * - 不启用 rehype-raw，原始 HTML 一律按普通文本展示，不执行脚本；
 * - 链接由 react-markdown 默认 URL 过滤，并以 target="_blank" rel="noreferrer noopener" 打开。
 */
export const TaskMarkdown: React.FC<TaskMarkdownProps> = ({
  content,
  workspaceId,
  emptyText = '—',
  compact = false,
}) => {
  const { styles, cx } = useTaskBoardStyles();
  const trimmed = (content ?? '').trim();

  // Keep image subscriptions alive while typing or updating a different form field.
  const components = React.useMemo<React.ComponentProps<typeof ReactMarkdown>['components']>(
    () => ({
      img: ({ src, alt }) => <TaskPicture workspaceId={workspaceId || ''} src={src} alt={alt} />,
      a: ({ children, node: _node, ...props }) => (
        <a {...props} target="_blank" rel="noreferrer noopener">
          {children}
        </a>
      ),
      table: ({ children, node: _node, ...props }) => (
        <div className={styles.markdownTableWrap}>
          <table {...props}>{children}</table>
        </div>
      ),
    }),
    [workspaceId, styles.markdownTableWrap],
  );

  if (!trimmed) {
    return <span className={styles.emptyPlaceholder}>{emptyText}</span>;
  }

  return (
    <div
      className={cx(styles.markdown, compact && styles.markdownCompact)}
      data-testid="task-markdown"
    >
      <TaskPictureGroup>
        <ReactMarkdown remarkPlugins={[remarkGfm]} components={components}>
          {trimmed}
        </ReactMarkdown>
      </TaskPictureGroup>
    </div>
  );
};

export default TaskMarkdown;
