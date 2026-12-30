import { TaskPicture } from '@/components/tasks/TaskPicture';
import { CheckOutlined, CopyOutlined } from '@ant-design/icons';
import { Button } from 'antd';
import Prism from 'prismjs';
import React, { Suspense, useEffect, useRef } from 'react';
import ReactMarkdown from 'react-markdown';
import rehypeKatex from 'rehype-katex';
import rehypeRaw from 'rehype-raw';
import rehypeSanitize from 'rehype-sanitize';
import { markdownSanitizeSchema } from '@/utils/markdownSanitizeSchema';
import { getVisionArtifactUrl, visionArtifactPath } from '@/utils/visionArtifact';
import remarkGfm from 'remark-gfm';
import remarkMath from 'remark-math';
import { recordPerfEvent } from '@/utils/perfEventRuntime';
import { ZoomableImage } from './ImagePreviewOverlay';
import { resolveRichBlock } from './richblocks/RichBlockRegistry';
import { RichBlockBoundary } from './richblocks/RichBlockBoundary';
import { useArtifactData } from './richblocks/ArtifactDataContext';
import { OpenDeliverable } from '../documents/DeliverableProvider';
import { markedPath, rehypeDeliverableLinks } from '../documents/deliverableLinks';

interface MarkdownBlockProps {
  markdownText: string;
  styles: Record<string, string>;
  isStreaming?: boolean;
  workspaceId?: string;
  taskImages?: boolean;
}

// Keep the parser and its KaTeX/HTML dependencies behind this async boundary.
// MessageItem paints a plain-text fallback immediately while this module loads.
const MarkdownBlock = React.memo(
  function MarkdownBlock({
    markdownText,
    styles,
    isStreaming,
    workspaceId,
    taskImages,
  }: MarkdownBlockProps) {
    const renderStart = performance.now();
    // 图表数据解析器（宿主注入）。未挂 Provider 时为 null，图表会显式提示。
    const artifactData = useArtifactData();
    const open = React.useContext(OpenDeliverable);
    const preprocessMsRef = React.useRef(0);
    const processedMarkdown = React.useMemo(() => {
      const start = performance.now();
      const processed = preprocessMarkdown(markdownText);
      preprocessMsRef.current = performance.now() - start;
      return processed;
    }, [markdownText]);
    const components = React.useMemo(
      () => sharedComponents(styles, open, isStreaming, workspaceId, artifactData, taskImages),
      [styles, open, isStreaming, workspaceId, artifactData, taskImages],
    );
    React.useEffect(() => {
      recordPerfEvent(
        'chat.markdown.render',
        {
          chars: markdownText.length,
          processedChars: processedMarkdown.length,
          preprocessMs: Math.round(preprocessMsRef.current),
          commitMs: Math.round(performance.now() - renderStart),
        },
        { throttleMs: 500 },
      );
    });
    return (
      <ReactMarkdown
        remarkPlugins={[remarkGfm, remarkMath]}
        // 顺序有意为之：先解析原始 HTML（emoji span 需要它），立刻消毒，
        // 再交给 KaTeX——KaTeX 输出由库生成，排在消毒后会因白名单剥掉内联样式而错版。
        rehypePlugins={[
          rehypeRaw,
          ...(open ? [rehypeDeliverableLinks] : []),
          [rehypeSanitize, markdownSanitizeSchema],
          [rehypeKatex, { trust: false }],
        ]}
        components={components}
      >
        {processedMarkdown}
      </ReactMarkdown>
    );
  },
  (previous, next) =>
    previous.markdownText === next.markdownText &&
    previous.isStreaming === next.isStreaming &&
    previous.workspaceId === next.workspaceId &&
    previous.taskImages === next.taskImages,
);

// 只做逐行安全归一：不合并/吞并任何行。
// 历史「管道行收集 + 标题拆 |」hack 会把分隔行与后续正文 join 成一行、吞掉空行，
// 破坏 GFM「表头必须紧跟分隔行」的表格识别，导致整表降级为 <p> 原文。
//
// emoji 字号收敛（行为链 §UI 微调）：正文中的 emoji run 包一层
// <span data-md-emoji>（配合 markdown.styles 的 0.95em 样式，避免 emoji
// 渲染得比正文大一档）。跳过围栏代码块（fence 状态跟踪）与行内 `code` 段；
// KaTeX 公式内出现 emoji 属异常输入，不做特判。
const EMOJI_RUN_RE = /(?:\p{Extended_Pictographic}|\uFE0F|\u200D)+/gu;

const wrapEmojiRuns = (line: string): string => {
  if (!EMOJI_RUN_RE.test(line)) {
    EMOJI_RUN_RE.lastIndex = 0;
    return line;
  }
  EMOJI_RUN_RE.lastIndex = 0;
  // 行内 code 段（`...`）不包裹：按反引号分段，仅处理偶数索引（code 外）段。
  const segments = line.split('`');
  return segments
    .map((segment, index) =>
      index % 2 === 0
        ? segment.replace(
            EMOJI_RUN_RE,
            (run) => `<span data-md-emoji>${run}</span>`,
          )
        : segment,
    )
    .join('`');
};

const preprocessMarkdown = (markdown: string): string => {
  const lines = markdown.split('\n');
  const output: string[] = [];
  let inFencedCode = false;
  for (const line of lines) {
    if (line.trim() === '``') {
      output.push('```');
      continue;
    }
    // 围栏代码块内的内容原样保留（不包 emoji span，不破坏代码语义/高亮）
    if (/^\s*(```|~~~)/.test(line)) {
      inFencedCode = !inFencedCode;
      output.push(line);
      continue;
    }
    output.push(inFencedCode ? line : wrapEmojiRuns(line));
  }
  return output.join('\n');
};

const extractCodeLanguage = (className?: string): string => {
  const match = /\blanguage-([\w+-]+)/.exec(className ?? '');
  return match ? match[1] : 'code';
};

const CodeBlock: React.FC<{
  code: string;
  styles: Record<string, string>;
  className?: string;
  isStreaming?: boolean;
}> = ({ code, styles, className, isStreaming }) => {
  const open = React.useContext(OpenDeliverable);
  const ref = useRef<HTMLElement>(null);
  const lastHighlightRef = useRef(0);
  // P0-3: 复制成功 1s 反馈（setTimeout + 卸载保护 ref）
  const [copied, setCopied] = React.useState(false);
  const copyTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);
  const mountedRef = useRef(true);
  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
      if (copyTimerRef.current) clearTimeout(copyTimerRef.current);
    };
  }, []);

  useEffect(() => {
    if (!ref.current || isStreaming) return;
    const now = performance.now();
    if (now - lastHighlightRef.current < 300) return;
    lastHighlightRef.current = now;
    Prism.highlightElement(ref.current);
  }, [code, className, isStreaming]);

  const handleCopy = () => {
    navigator.clipboard.writeText(code).catch(() => {});
    if (copyTimerRef.current) clearTimeout(copyTimerRef.current);
    setCopied(true);
    copyTimerRef.current = setTimeout(() => {
      if (mountedRef.current) setCopied(false);
    }, 1000);
  };

  return (
    <div className={styles.codeBlockWrap}>
      {/* P0-3: sticky banner（语言标签 + 复制按钮行，同深底） */}
      <div className={styles.codeBlockBanner}>
        <span className={styles.codeLanguageLabel}>
          {extractCodeLanguage(className)}
        </span>
        {open && !isStreaming && (
          <Button
            style={{ marginLeft: 'auto' }}
            size="small"
            className={styles.codeCopyButton}
            onClick={() => open({ code, language: extractCodeLanguage(className).toLowerCase() })}
          >
            预览代码
          </Button>
        )}
        <Button
          size="small"
          className={styles.codeCopyButton}
          icon={copied ? <CheckOutlined /> : <CopyOutlined />}
          data-code-copy
          onClick={handleCopy}
        >
          {copied ? '复制成功' : '复制'}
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
  if (node === null || node === undefined || typeof node === 'boolean') return '';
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

function sharedComponents(
  styles: Record<string, string>,
  open: React.ContextType<typeof OpenDeliverable>,
  isStreaming?: boolean,
  workspaceId?: string,
  artifactData?: { resolveArtifactRows: (artifactId: string) => Array<Record<string, unknown>> | null } | null,
  taskImages?: boolean,
) {
  return {
    img: ({
      node: _node,
      ...props
    }: React.ImgHTMLAttributes<HTMLImageElement> & { node?: unknown }) => {
      if (taskImages) return <TaskPicture workspaceId={workspaceId || ''} src={props.src} alt={props.alt} />;
      const path =
        workspaceId && props.src && visionArtifactPath(props.src, workspaceId);
      if (!path) return <img {...props} alt={props.alt ?? ''} />;
      return (
        <ZoomableImage
          src={path}
          alt={props.alt || '智能体生成的图片'}
          imgClassName={styles.artifactImage}
          loading="lazy"
        />
      );
    },
    table: ({
      children,
      node: _node,
      ...props
    }: {
      children?: React.ReactNode;
      node?: unknown;
    }) => (
      <div className={styles.markdownTableScroll}>
        <table
          {...props}
          className={isLabelTable(children) ? styles.chatLabelTable : undefined}
        >
          {children}
        </table>
      </div>
    ),
    a: ({
      children,
      node: _node,
      title: _title,
      ...props
    }: React.AnchorHTMLAttributes<HTMLAnchorElement> & {
      children?: React.ReactNode;
      node?: unknown;
    }) => {
      const path = markedPath(props.href);
      if (!open || !path) return <a {...props}>{children}</a>;
      return (
        <button
          type="button"
          className={styles.deliverableLink}
          title={path}
          aria-haspopup="dialog"
          onClick={() => open({ path })}
        >
          {children}
        </button>
      );
    },
    code: ({
      inline,
      className,
      children,
      node: _node,
      ...props
    }: {
      inline?: boolean;
      className?: string;
      children?: React.ReactNode;
      node?: unknown;
    }) => {
      const code = String(children ?? '').replace(/\n$/, '');
      if (className === 'language-image' && workspaceId) {
        const artifactId = resolveVisionArtifactId(code);
        if (artifactId) {
          return (
            // 点击放大查看原图（Agent 生成的图片往往很大，会话内缩略看不清）。
            <ZoomableImage
              src={getVisionArtifactUrl(workspaceId, artifactId)}
              alt="智能体生成的图片"
              wrapperClassName={styles.artifactImageWrap}
              imgClassName={styles.artifactImage}
              loading="lazy"
            />
          );
        }
      }
      const hasLanguageClass = /\blanguage-/.test(className ?? '');
      // 富媒体围栏（```mermaid 等）：识别是同步查表，加载是 React.lazy。
      // 放在行内判断之前，否则 ```mermaid 会被当成普通多行代码块。
      if (hasLanguageClass) {
        const RichBlock = resolveRichBlock(extractCodeLanguage(className));
        if (RichBlock) {
          return (
            // 双层保护：Suspense 管“加载中”，Boundary 管“加载失败”。
            // 少了 Boundary，一次 chunk 404 会把整条消息打白。
            <RichBlockBoundary code={code}>
              <Suspense
                fallback={
                  <div style={{ fontSize: 12, opacity: 0.6 }}>正在加载可视化组件…</div>
                }
              >
                <RichBlock code={code} resolveArtifactRows={artifactData?.resolveArtifactRows} />
              </Suspense>
            </RichBlockBoundary>
          );
        }
      }
      const isInlineCode =
        inline === true || (!hasLanguageClass && !String(children).includes('\n'));
      if (isInlineCode) {
        return (
          <code className={styles.inlineCode} {...props}>
            {children}
          </code>
        );
      }
      return (
        <CodeBlock
          code={code}
          styles={styles}
          className={className}
          isStreaming={isStreaming}
        />
      );
    },
  };
}

const VISION_ARTIFACT_ID = /^vision-[a-f0-9]{32}$/i;
const VISION_ARTIFACT_FILE =
  /(?:^|[\\/])(vision-[a-f0-9]{32})\.(?:jpe?g|png|webp|gif|bmp)$/i;

function resolveVisionArtifactId(reference: string): string | undefined {
  const value = reference.trim();
  if (!value || value.includes('\n') || /^https?:\/\//i.test(value)) {
    return undefined;
  }
  if (VISION_ARTIFACT_ID.test(value)) return value.toLowerCase();
  return VISION_ARTIFACT_FILE.exec(value)?.[1].toLowerCase();
}

export default MarkdownBlock;
