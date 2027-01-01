import { TaskPicture, TaskPictureGroup } from '@/components/tasks/TaskPicture';
import { markdownSanitizeSchema } from '@/utils/markdownSanitizeSchema';
import { visionArtifactPath } from '@/utils/visionArtifact';
import { CheckOutlined, CopyOutlined } from '@ant-design/icons';
import { Button } from 'antd';
import Prism from 'prismjs';
import React, { Suspense, useEffect, useRef } from 'react';
import ReactMarkdown, {
  type Components,
  defaultUrlTransform,
  type Options,
  type UrlTransform,
} from 'react-markdown';
import rehypeKatex from 'rehype-katex';
import rehypeRaw from 'rehype-raw';
import rehypeSanitize from 'rehype-sanitize';
import remarkGfm from 'remark-gfm';
import remarkMath from 'remark-math';
import { useRichMarkdownStyles } from './markdown.styles';
import { literalHtml, rehypePresentation } from './markdownPresentation';
import { LazyMermaidBlock, RichBlockBoundary } from './RichBlockBoundary';
import 'katex/dist/katex.min.css';
import './RichMarkdown.less';

export interface RichMarkdownProps {
  content: string;
  workspaceId?: string;
  styles?: Record<string, string>;
  isStreaming?: boolean;
  /** 默认按任务权限渲染。聊天宿主可单独开放公开图片和经过消毒的 HTML。 */
  allowPublicImages?: boolean;
  allowHtml?: boolean;
  hasPictureGroup?: boolean;
  extraRichBlocks?: (language: string, code: string) => React.ReactNode;
  link?: Components['a'];
  beforeSanitize?: Options['rehypePlugins'];
  onPreviewCode?: (target: { code: string; language: string }) => void;
  onRendered?: (metrics: {
    chars: number;
    processedChars: number;
    preprocessMs: number;
    commitMs: number;
  }) => void;
}

const pendingImage = /^uploading:\/\/[a-zA-Z0-9-]+$/;
const transformUrl: UrlTransform = (url, key, node) =>
  node.tagName === 'img' && key === 'src' && pendingImage.test(url)
    ? url
    : defaultUrlTransform(url);

// 仅修正单独成行的双反引号围栏。普通段落、空行和 GFM 表格分隔行保持原样。
function preprocessMarkdown(markdown: string) {
  return markdown.replace(/^[ \t]*``[ \t]*\r?$/gm, '```');
}

type StyledProps = RichMarkdownProps & { styles: Record<string, string> };

function MarkdownBody({
  content,
  styles,
  isStreaming,
  workspaceId,
  allowPublicImages,
  allowHtml,
  hasPictureGroup,
  extraRichBlocks,
  link,
  beforeSanitize,
  onPreviewCode,
  onRendered,
}: StyledProps) {
  const renderStart = performance.now();
  const processed = React.useMemo(() => {
    const start = performance.now();
    const text = preprocessMarkdown(content);
    return { text, elapsed: performance.now() - start };
  }, [content]);
  const components = React.useMemo(
    () =>
      sharedComponents({
        styles,
        isStreaming,
        workspaceId,
        allowPublicImages,
        extraRichBlocks,
        link,
        onPreviewCode,
      }),
    [
      styles,
      isStreaming,
      workspaceId,
      allowPublicImages,
      extraRichBlocks,
      link,
      onPreviewCode,
    ],
  );
  useEffect(() => {
    onRendered?.({
      chars: content.length,
      processedChars: processed.text.length,
      preprocessMs: Math.round(processed.elapsed),
      commitMs: Math.round(performance.now() - renderStart),
    });
  });
  const body = (
    <ReactMarkdown
      remarkPlugins={[remarkGfm, remarkMath]}
      remarkRehypeOptions={allowHtml ? undefined : literalHtml}
      rehypePlugins={[
        ...(allowHtml ? [rehypeRaw] : []),
        ...(beforeSanitize ?? []),
        [rehypeSanitize, markdownSanitizeSchema],
        rehypePresentation,
        // KaTeX 生成的受信样式应保留。禁止公式加载外部资源。
        [rehypeKatex, { trust: false }],
      ]}
      urlTransform={transformUrl}
      components={components}
    >
      {processed.text}
    </ReactMarkdown>
  );
  return hasPictureGroup || !/!\[|<img\b/i.test(content) ? (
    body
  ) : (
    <TaskPictureGroup>{body}</TaskPictureGroup>
  );
}

function StyledMarkdown(props: RichMarkdownProps) {
  const { styles } = useRichMarkdownStyles();
  return (
    <div className={styles.markdownBody}>
      <MarkdownBody {...props} styles={styles} />
    </div>
  );
}

export const RichMarkdown = React.memo(function RichMarkdown(
  props: RichMarkdownProps,
) {
  return props.styles ? (
    <MarkdownBody {...props} styles={props.styles} />
  ) : (
    <StyledMarkdown {...props} />
  );
});

const extractCodeLanguage = (className?: string): string => {
  const match = /\blanguage-([\w+-]+)/.exec(className ?? '');
  return match ? match[1] : 'code';
};

const CodeBlock: React.FC<{
  code: string;
  styles: Record<string, string>;
  className?: string;
  isStreaming?: boolean;
  onPreviewCode?: RichMarkdownProps['onPreviewCode'];
}> = ({ code, styles, className, isStreaming, onPreviewCode }) => {
  const ref = useRef<HTMLElement>(null);
  const language = extractCodeLanguage(className).toLowerCase();
  const [copyLabel, setCopyLabel] = React.useState('复制');
  useEffect(() => {
    if (copyLabel === '复制') return;
    const timeout = setTimeout(() => setCopyLabel('复制'), 1800);
    return () => clearTimeout(timeout);
  }, [copyLabel]);

  useEffect(() => {
    const element = ref.current;
    if (!element || isStreaming) return;
    if (language === 'code' || !Prism.languages || Prism.languages[language]) {
      Prism.highlightElement(element);
      return;
    }
    // 非基础语法与文件预览共享按需加载的语言包；加载失败时保留可复制的明文。
    let active = true;
    void import('./prismLanguages')
      .then(() => {
        if (active) Prism.highlightElement(element);
      })
      .catch(() => {});
    return () => {
      active = false;
    };
  }, [code, language, isStreaming]);

  const handleCopy = async () => {
    try {
      await navigator.clipboard.writeText(code);
      setCopyLabel('复制成功');
    } catch {
      setCopyLabel('复制失败，点此重试');
    }
  };

  return (
    <div className={styles.codeBlockWrap}>
      {/* P0-3: sticky banner（语言标签 + 复制按钮行，同深底） */}
      <div className={styles.codeBlockBanner}>
        <span className={styles.codeLanguageLabel}>
          {extractCodeLanguage(className)}
        </span>
        {onPreviewCode && !isStreaming && (
          <Button
            style={{ marginLeft: 'auto' }}
            size="small"
            className={styles.codeCopyButton}
            onClick={() => onPreviewCode({ code, language })}
          >
            预览代码
          </Button>
        )}
        <Button
          size="small"
          className={styles.codeCopyButton}
          icon={copyLabel === '复制成功' ? <CheckOutlined /> : <CopyOutlined />}
          data-code-copy
          onClick={handleCopy}
        >
          {copyLabel}
        </Button>
      </div>
      <pre>
        <code ref={ref} className={className}>
          {code}
        </code>
      </pre>
    </div>
  );
};

/**
 * §13.5：只有「首列是短标签」的规格/状态表才该套 `chatLabelTable`（首列最小宽 + 不换行）。
 * LLM 生成的表格无法知道语义，所以按**表头词**判定 —— 真实会话里这类表的表头就是
 * 「项 / 项目 / 字段 / 标签」这类短标签词；判定不中一律走默认（允许换行 + 容器横滚），
 * 不会把普通数据表锁成不可换行。
 */
const LABEL_TABLE_HEADERS = new Set([
  '项',
  '项目',
  '字段',
  '标签',
  '键',
  '属性',
]);

/** 把一段 React 子树里的文本拼起来（表格表头判定只需要文字）。 */
function flattenText(node: React.ReactNode): string {
  if (node === null || node === undefined || typeof node === 'boolean')
    return '';
  if (typeof node === 'string' || typeof node === 'number') return String(node);
  if (Array.isArray(node)) return node.map(flattenText).join('');
  if (React.isValidElement(node)) {
    return flattenText(
      (node.props as { children?: React.ReactNode }).children ?? null,
    );
  }
  return '';
}

/** 取 markdown 表格第一个表头单元格的文字（找不到则返回空串）。 */
export function firstHeaderText(children: React.ReactNode): string {
  let found: React.ReactNode = null;
  const walk = (nodes: React.ReactNode): boolean => {
    for (const child of React.Children.toArray(nodes)) {
      if (!React.isValidElement(child)) continue;
      const inner = (child.props as { children?: React.ReactNode }).children;
      if (child.type === 'th') {
        found = inner ?? null;
        return true;
      }
      if (walk(inner ?? null)) return true;
    }
    return false;
  };
  walk(children ?? null);
  return flattenText(found).trim();
}

/** 该 markdown 表格是否属于「短标签首列」的规格/状态表（决定是否套 chatLabelTable）。 */
export function isLabelTable(children: React.ReactNode): boolean {
  return LABEL_TABLE_HEADERS.has(firstHeaderText(children));
}

function sharedComponents({
  styles,
  isStreaming,
  workspaceId,
  allowPublicImages,
  extraRichBlocks,
  link,
  onPreviewCode,
}: Omit<StyledProps, 'content'>): Components {
  return {
    img: ({ node: _node, src, alt, ...props }) => {
      if (
        allowPublicImages &&
        src &&
        !pendingImage.test(src) &&
        !(workspaceId && visionArtifactPath(src, workspaceId))
      ) {
        return <img {...props} src={src} alt={alt ?? ''} />;
      }
      return (
        <TaskPicture workspaceId={workspaceId || ''} src={src} alt={alt} />
      );
    },
    table: ({ children, node: _node, ...props }) => (
      <div className={styles.markdownTableScroll}>
        <table
          {...props}
          className={isLabelTable(children) ? styles.chatLabelTable : undefined}
        >
          {children}
        </table>
      </div>
    ),
    a:
      link ??
      (({ children, node: _node, ...props }) => (
        <a {...props} target="_blank" rel="noreferrer noopener">
          {children}
        </a>
      )),
    code: ({ node: _node, children, ...props }) => (
      <code {...props} className={styles.inlineCode}>
        {children}
      </code>
    ),
    // 在 pre 层识别围栏，避免把图表或另一个 pre 嵌进原来的 pre。
    pre: ({ node, children, ...props }) => {
      const child = node?.children[0];
      if (
        node?.children.length !== 1 ||
        child?.type !== 'element' ||
        child.tagName !== 'code' ||
        child.children.some((item) => item.type !== 'text')
      ) {
        return <pre {...props}>{children}</pre>;
      }
      const code = child.children
        .map((item) => (item.type === 'text' ? item.value : ''))
        .join('')
        .replace(/\n$/, '');
      const className = [child.properties.className].flat().join(' ');
      const language = extractCodeLanguage(className).toLowerCase();
      const block =
        language === 'mermaid' ? (
          <LazyMermaidBlock code={code} />
        ) : (
          extraRichBlocks?.(language, code)
        );
      const source = (
        <CodeBlock
          code={code}
          className={className}
          styles={styles}
          isStreaming={isStreaming}
          onPreviewCode={onPreviewCode}
        />
      );
      if (!block) return source;
      return (
        <RichBlockBoundary code={code} fallback={source}>
          <Suspense fallback={<span role="status">正在加载可视化组件…</span>}>
            {block}
          </Suspense>
        </RichBlockBoundary>
      );
    },
  };
}

export default RichMarkdown;
