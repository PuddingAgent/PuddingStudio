import {
  DownloadOutlined,
  ExportOutlined,
  FileTextOutlined,
  FileImageOutlined,
  FileOutlined,
  CodeOutlined,
} from '@ant-design/icons';
import { Alert, Button, Segmented, Spin, Typography } from 'antd';
import Prism from 'prismjs';
import React, { memo, useEffect, useMemo, useRef, useState } from 'react';
import 'prismjs/components/prism-typescript';
import 'prismjs/components/prism-jsx';
import 'prismjs/components/prism-tsx';
import 'prismjs/components/prism-python';
import 'prismjs/components/prism-csharp';
import 'prismjs/components/prism-java';
import 'prismjs/components/prism-go';
import 'prismjs/components/prism-sql';
import 'prismjs/components/prism-c';
import 'prismjs/components/prism-cpp';
import 'prismjs/components/prism-rust';
import 'prismjs/components/prism-bash';
import 'prismjs/components/prism-powershell';
import 'prismjs/components/prism-yaml';
import { DocumentPreview } from '../components/DocumentPreview';
import { ZoomableImage } from '../components/ImagePreviewOverlay';
import { sanitizeFilename, triggerDownload } from '../markdown/download';
import { useMarkdownStyles } from '../styles/markdown.styles';
import type { PreviewTarget } from './DeliverableProvider';
import { documentNameFromPath } from './documentSource';
import { splitFrontMatter } from './frontMatter';
import {
  loadFile,
  type Preview,
  previewBlob,
  previewMeta,
} from './previewFile';
import { usePreviewStyles } from './preview.styles';
import { SelectableLines, type LineRange } from './SelectableLines';
import {
  LINE_LIMIT,
  readLines,
  FileApiError,
  type FileLines,
} from '../references/fileTreeApi';
import type { SideOpenRequest } from './SideOpener';
import type { ResourceAnchor } from '../references/resourceRef';

/** 共用动作栏的上下文：选区为空表示针对整份文件。 */
export interface PreviewActionContext {
  path: string;
  preview: Preview;
  range?: LineRange;
  page?: FileLines;
}

export interface PreviewSelection {
  /** false 时隐藏行号选择与源码切换（纯文档工作区不出现代码控件）。 */
  lines: boolean;
  actions: (context: PreviewActionContext) => React.ReactNode;
}

// 工作区接口没有 PDF 字节流。本地副本只用于本次阅读，不上传或附加到消息。
function PdfPreview({ name }: { name: string }) {
  const [file, setFile] = useState<File>();
  const [url, setUrl] = useState('');
  const [error, setError] = useState('');
  const input = useRef<HTMLInputElement>(null);
  useEffect(() => {
    if (!file) return;
    const src = URL.createObjectURL(
      file.slice(0, file.size, 'application/pdf'),
    );
    setUrl(src);
    return () => URL.revokeObjectURL(src);
  }, [file]);
  if (url)
    return (
      <iframe
        title="PDF 预览"
        src={url}
        style={{ border: 0, width: '100%', height: '100%' }}
      />
    );
  return (
    <Alert
      style={{ margin: 16 }}
      type={error ? 'error' : 'info'}
      showIcon
      message={
        error ||
        '工作区暂不支持直接读取 PDF。可选择同名本机副本预览，文件不会上传。'
      }
      action={
        <>
          <input
            ref={input}
            hidden
            type="file"
            accept=".pdf,application/pdf"
            aria-label="选择本机 PDF"
            onChange={async (e) => {
              const selected = e.target.files?.[0];
              e.target.value = '';
              if (!selected) return;
              try {
                if (
                  selected.name !== name ||
                  (await selected.slice(0, 5).text()) !== '%PDF-'
                ) {
                  setError(`请选择有效的同名 PDF 文件「${name}」`);
                  return;
                }
                setFile(selected);
              } catch {
                setError('无法读取该文件，请重新选择');
              }
            }}
          />
          <Button onClick={() => input.current?.click()}>选择本机文件</Button>
        </>
      }
    />
  );
}

type Reading = Preview & { page?: FileLines };

async function readPage(
  resource: SideOpenRequest,
  start: number,
  signal: AbortSignal,
): Promise<Reading> {
  const ref = resource.ref!;
  const page = await readLines(ref, start, start + LINE_LIMIT - 1, signal);
  const extension = resource.path.split('.').pop()!.toLowerCase();
  const languages: Record<string, string> = {
    cs: 'csharp',
    js: 'javascript',
    ts: 'typescript',
    py: 'python',
    ps1: 'powershell',
    sh: 'bash',
    rs: 'rust',
    yml: 'yaml',
    html: 'markup',
    xml: 'markup',
  };
  const kind = /^md$|^markdown$/.test(extension)
    ? 'markdown'
    : /^(txt|log)$/.test(extension)
      ? 'text'
      : 'code';
  return {
    kind,
    language: kind === 'code' ? (languages[extension] ?? extension) : undefined,
    content: page.content,
    page,
  };
}

function CodePreview({
  content,
  language = 'text',
}: Pick<Preview, 'content' | 'language'>) {
  const { styles: markdown } = useMarkdownStyles();
  const { styles, cx } = usePreviewStyles();
  const ref = useRef<HTMLElement>(null);
  const grammar =
    Object.hasOwn(Prism.languages, language) && Prism.languages[language];
  const large = content.length > 100_000;
  const highlight = !large && grammar && typeof grammar === 'object';
  useEffect(() => {
    if (ref.current && highlight) Prism.highlightElement(ref.current);
  }, [content, language, highlight]);

  return (
    <div className={cx(markdown.codeBlockWrap, styles.code)}>
      <div className={markdown.codeBlockBanner}>
        <span className={markdown.codeLanguageLabel}>
          源代码
          {large ? ' · 内容较长，已关闭高亮' : ''}
        </span>
        <Typography.Text
          style={{ color: '#e6edf3' }}
          copyable={{ text: content }}
        >
          复制代码
        </Typography.Text>
      </div>
      <pre>
        <code
          ref={ref}
          className={highlight ? `language-${language}` : undefined}
        >
          {content}
        </code>
      </pre>
    </div>
  );
}

const PreviewBody = memo(function PreviewBody({
  name,
  preview,
  anchor,
  selectable,
  source,
  range,
  onRange,
  scrollToken,
  startLine,
}: {
  name: string;
  preview: Preview;
  anchor?: ResourceAnchor;
  selectable?: boolean;
  source?: boolean;
  range?: LineRange | null;
  onRange?: (range: LineRange | null) => void;
  scrollToken?: number;
  startLine?: number;
}) {
  const { styles } = usePreviewStyles();
  const lined =
    preview.kind === 'code' ||
    preview.kind === 'text' ||
    (preview.kind === 'markdown' && source);
  if (lined && (selectable || anchor?.startLine)) {
    return (
      <SelectableLines
        content={preview.content}
        language={preview.kind === 'code' ? preview.language : undefined}
        anchor={anchor}
        selectable={!!selectable}
        range={range}
        onRange={onRange}
        startLine={startLine}
        scrollToken={scrollToken}
      />
    );
  }
  switch (preview.kind) {
    case 'markdown':
      return (
        <DocumentPreview
          embedded
          name={name}
          markdown={splitFrontMatter(preview.content).body}
        />
      );
    case 'image':
      return (
        <div className={styles.image}>
          <ZoomableImage src={preview.content} alt={name} />
        </div>
      );
    case 'code':
      return (
        <CodePreview content={preview.content} language={preview.language} />
      );
    case 'text':
      return (
        <pre className={styles.text}>{preview.content || '（空文件）'}</pre>
      );
  }
});

const icons = {
  markdown: <FileTextOutlined />,
  image: <FileImageOutlined />,
  code: <CodeOutlined />,
  text: <FileOutlined />,
};

export default function PreviewContent({
  workspaceId,
  target,
  titleId,
  controls,
  resource,
  selection,
  onTitleDoubleClick,
  anchorToken,
}: {
  workspaceId: string;
  target: PreviewTarget;
  titleId?: string;
  controls?: React.ReactNode;
  resource?: SideOpenRequest;
  selection?: PreviewSelection;
  onTitleDoubleClick?: () => void;
  anchorToken?: number;
}) {
  const { styles } = usePreviewStyles();
  const path = 'path' in target ? target.path : undefined;
  const name = path
    ? documentNameFromPath(path.replace(/\\/g, '/'))
    : '代码片段';
  const [attempt, setAttempt] = useState(0);
  const anchor = resource?.ref?.anchor ?? undefined;
  const initialStart = anchor?.startLine ?? 1;
  const [start, setStart] = useState(initialStart);
  const [result, setResult] = useState<Reading | string>();
  const [range, setRange] = useState<LineRange | null>(null);
  const [view, setView] = useState<'render' | 'source'>(
    anchor?.startLine ? 'source' : 'render',
  );
  const pdf = !!path && /\.pdf$/i.test(path);
  const paged = !!resource?.ref && !/\.(png|jpe?g|gif|webp)$/i.test(path ?? '');
  useEffect(() => {
    if (!path || pdf) return;
    const controller = new AbortController();
    const { signal } = controller;
    setResult(undefined);
    setRange(null);
    const request =
      resource?.canPreview === false
        ? Promise.reject(new FileApiError(415))
        : paged && resource
          ? readPage(resource, start, signal)
          : loadFile(workspaceId, path, signal);
    request.then(
      (data) => {
        if (!signal.aborted) setResult(data);
      },
      (error: unknown) => {
        if (!signal.aborted)
          setResult(
            error instanceof Error && !(error instanceof TypeError)
              ? error.message
              : '无法连接工作区，请检查网络',
          );
      },
    );
    return () => controller.abort();
  }, [workspaceId, path, attempt, pdf, paged, resource, start]);

  const preview = useMemo<Reading | undefined>(() => {
    if ('code' in target) {
      return { kind: 'code', content: target.code, language: target.language };
    }
    return typeof result === 'object' ? result : undefined;
  }, [target, result]);
  const page = preview?.page;
  const partial =
    !!page && (page.startLine !== 1 || page.endLine !== page.totalLines);
  const meta = useMemo(() => preview && previewMeta(preview), [preview]);

  return (
    <div className={styles.surface}>
      <header className={styles.header}>
        <div className={styles.identity}>
          <span className={styles.icon}>{icons[preview?.kind ?? 'text']}</span>
          <div style={{ minWidth: 0 }}>
            <div
              id={titleId}
              className={styles.name}
              title={onTitleDoubleClick ? `${path}（双击在标签页打开）` : path}
              onDoubleClick={onTitleDoubleClick}
            >
              {name}
            </div>
            {meta && (
              <div className={styles.meta} title={meta}>
                {meta}
              </div>
            )}
          </div>
        </div>
        <div className={styles.actions}>
          {path && (
            <Typography.Text
              copyable={{ text: path, tooltips: ['复制路径', '已复制'] }}
            />
          )}
          {preview && !partial && (
            <Button
              type="text"
              aria-label="下载"
              title="下载"
              icon={<DownloadOutlined />}
              onClick={() =>
                triggerDownload({
                  filename: path ? sanitizeFilename(name) : 'snippet.txt',
                  blob: previewBlob(preview),
                })
              }
            />
          )}
          {controls && path && preview && !resource?.ref && (
            <Button
              type="text"
              aria-label="在新窗口打开"
              title="在新窗口打开"
              icon={<ExportOutlined />}
              href={`/admin/deliverable-preview#${new URLSearchParams({ ws: workspaceId, path })}`}
              target="_blank"
              rel="noopener noreferrer"
            />
          )}
          {controls}
        </div>
      </header>
      {selection && path && preview && (
        <div className={styles.toolbar} data-testid="preview-actions">
          {partial && page && (
            <>
              <Button
                size="small"
                disabled={page.startLine === 1}
                onClick={() =>
                  setStart(Math.max(1, page.startLine - LINE_LIMIT))
                }
              >
                上一段
              </Button>
              <span>
                第 {page.startLine}–{page.endLine} 行，共 {page.totalLines} 行
              </span>
              <Button
                size="small"
                disabled={page.endLine >= page.totalLines}
                onClick={() => setStart(page.endLine + 1)}
              >
                下一段
              </Button>
            </>
          )}
          {selection.lines && preview?.kind === 'markdown' && (
            <Segmented
              size="small"
              value={view}
              options={[
                { label: '渲染', value: 'render' },
                { label: '源码', value: 'source' },
              ]}
              onChange={(v) => {
                setRange(null);
                setView(v as 'render' | 'source');
              }}
            />
          )}
          {selection.actions({
            path,
            preview,
            page,
            range: selection.lines && range ? range : undefined,
          })}
        </div>
      )}
      <div className={styles.body}>
        {pdf && path ? (
          <PdfPreview name={name} />
        ) : preview ? (
          <PreviewBody
            name={name}
            preview={preview}
            key={start}
            startLine={start}
            anchor={start === initialStart ? anchor : undefined}
            selectable={!!selection?.lines}
            source={view === 'source'}
            range={range}
            onRange={setRange}
            scrollToken={anchorToken}
          />
        ) : typeof result === 'string' ? (
          <Alert
            style={{ margin: 24 }}
            type="error"
            showIcon
            message={result}
            action={
              <Button size="small" onClick={() => setAttempt((n) => n + 1)}>
                重试
              </Button>
            }
          />
        ) : (
          <Spin className={styles.loading} aria-label="正在读取文件" />
        )}
      </div>
    </div>
  );
}
