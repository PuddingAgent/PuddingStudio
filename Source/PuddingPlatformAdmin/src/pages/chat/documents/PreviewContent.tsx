import {
  CodeOutlined,
  DownloadOutlined,
  ExportOutlined,
  FileImageOutlined,
  FileOutlined,
  FileTextOutlined,
  FileZipOutlined,
  PlayCircleOutlined,
} from '@ant-design/icons';
import { Alert, Button, Segmented, Space, Spin, Typography, theme } from 'antd';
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
import 'prismjs/components/prism-json';
import { DocumentPreview } from '../components/DocumentPreview';
import { ZoomableImage } from '../components/ImagePreviewOverlay';
import { triggerDownload } from '../markdown/download';
import {
  FileApiError,
  type FileLines,
  LINE_LIMIT,
  readLines,
} from '../references/fileTreeApi';
import type { ResourceAnchor } from '../references/resourceRef';
import { useMarkdownStyles } from '../styles/markdown.styles';
import type { PreviewTarget } from './DeliverableProvider';
import { documentNameFromPath, formatBytes } from './documentSource';
import { downloadWorkspaceFile, useDeliverableDownload } from './downloadFile';
import { splitFrontMatter } from './frontMatter';
import { MediaPlayer } from './MediaPlayer';
import { usePreviewStyles } from './preview.styles';
import {
  type ArchivePreview,
  loadFile,
  type MediaPreview,
  type Preview,
  PreviewError,
  parseDelimited,
  previewFailureText,
  previewMeta,
  supportsExtendedPreview,
} from './previewFile';
import { type LineRange, SelectableLines } from './SelectableLines';
import type { SideOpenRequest } from './SideOpener';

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

function FileNotice({
  failure,
  path,
  name,
  downloading,
  download,
  retry,
}: {
  failure: PreviewError;
  path: string;
  name: string;
  downloading: boolean;
  download: () => void;
  retry: () => void;
}) {
  const { status, meta } = failure;
  const fileName = meta?.fileName || name;
  const suffix = fileName.match(/\.([a-z0-9]{1,12})$/i)?.[1];
  const details = [
    suffix?.toUpperCase(),
    meta?.size !== undefined && formatBytes(meta.size),
    meta?.lastModifiedUtc &&
      Number.isFinite(Date.parse(meta.lastModifiedUtc)) &&
      `修改于 ${new Date(meta.lastModifiedUtc).toLocaleString('zh-CN')}`,
  ]
    .filter(Boolean)
    .join(' · ');
  const explanation = previewFailureText(status);
  const neutral = status === 415 || status === 413 || status === 'playback';
  const actions = (
    <Space wrap>
      {meta?.downloadable !== false && (
        <Button type="primary" loading={downloading} onClick={download}>
          {status === 413 ? '下载原文件' : '下载文件'}
        </Button>
      )}
      {neutral && (
        <Typography.Text
          copyable={{ text: path, tooltips: ['复制路径', '已复制'] }}
        >
          复制路径
        </Typography.Text>
      )}
      {(!neutral || status === 'playback' || meta?.downloadable === false) && (
        <Button onClick={retry}>重试</Button>
      )}
    </Space>
  );
  if (!neutral)
    return (
      <Alert
        style={{ margin: 24 }}
        type="error"
        showIcon
        message={explanation}
        description={actions}
      />
    );
  return (
    <section
      aria-label="文件信息"
      style={{
        display: 'grid',
        justifyItems: 'center',
        gap: 12,
        textAlign: 'center',
        padding: 'clamp(20px, 7cqw, 72px)',
        overflowWrap: 'anywhere',
      }}
    >
      <FileOutlined style={{ fontSize: 42 }} />
      <strong>{fileName}</strong>
      {details && <Typography.Text type="secondary">{details}</Typography.Text>}
      <span>{explanation}</span>
      {status === 415 && meta?.downloadable !== false && (
        <Typography.Text type="secondary">
          可下载后使用本地应用打开
        </Typography.Text>
      )}
      {actions}
    </section>
  );
}

function ArchiveList({ entries, totalEntries }: ArchivePreview) {
  const { styles } = usePreviewStyles();
  if (!totalEntries)
    return (
      <div className={styles.toolbar}>压缩包里没有文件，可下载原件核对。</div>
    );
  return (
    <table className={styles.archive} aria-label="压缩包目录">
      <caption>
        共 {totalEntries} 项
        {totalEntries > entries.length &&
          `，仅显示前 ${entries.length} 项，下载压缩包可查看全部内容。`}
      </caption>
      <thead>
        <tr>
          <th scope="col">名称</th>
          <th scope="col">原始大小</th>
          <th scope="col">压缩后</th>
        </tr>
      </thead>
      <tbody>
        {Object.entries(entries).map(([index, entry]) => (
          <tr key={index}>
            <td>
              <bdi>{entry.name}</bdi>
            </td>
            <td>{formatBytes(entry.size)}</td>
            <td>
              {entry.compressedSize === undefined
                ? '—'
                : formatBytes(entry.compressedSize)}
            </td>
          </tr>
        ))}
      </tbody>
    </table>
  );
}

function DelimitedPreview({
  content,
  delimiter,
  hasMore,
  source,
  children,
}: {
  content: string;
  delimiter: ',' | '\t';
  hasMore: boolean;
  source: boolean;
  children?: React.ReactNode;
}) {
  const [view, setView] = useState(source ? '原文' : '表格');
  const { token } = theme.useToken();
  const { styles } = usePreviewStyles();
  const { rows, wide, more, raw } = useMemo(
    () => parseDelimited(content, delimiter),
    [content, delimiter],
  );
  const cell: React.CSSProperties = {
    borderBottom: `1px solid ${token.colorBorderSecondary}`,
    padding: '6px 12px',
    whiteSpace: 'pre-wrap',
    minWidth: 90,
    maxWidth: 360,
    overflowWrap: 'anywhere',
    textAlign: 'left',
    verticalAlign: 'top',
  };
  return (
    <div style={{ height: '100%', display: 'flex', flexDirection: 'column' }}>
      <div className={styles.toolbar}>
        <Segmented
          size="small"
          value={view}
          options={['表格', '原文']}
          onChange={setView}
        />
        {(more || wide || hasMore) && (
          <Typography.Text type="secondary">
            表格最多显示 500 行、50 列，下载原文件可查看全部内容。
          </Typography.Text>
        )}
      </div>
      <div style={{ flex: 1, minHeight: 0, overflow: 'auto' }}>
        {view === '原文' ? (
          (children ?? <pre className={styles.text}>{raw || '（空文件）'}</pre>)
        ) : rows.length ? (
          <table
            aria-label="文件表格"
            style={{ borderSpacing: 0, minWidth: '100%' }}
          >
            <thead>
              <tr>
                {Object.entries(rows[0]).map(([column, value]) => (
                  <th
                    key={column}
                    scope="col"
                    style={{
                      ...cell,
                      position: 'sticky',
                      top: 0,
                      backgroundColor: token.colorBgElevated,
                    }}
                  >
                    {value}
                  </th>
                ))}
              </tr>
            </thead>
            <tbody>
              {Object.entries(rows.slice(1)).map(([line, row]) => (
                <tr key={line}>
                  {Object.entries(row).map(([column, value]) => (
                    <td key={column} style={cell}>
                      {value}
                    </td>
                  ))}
                </tr>
              ))}
            </tbody>
          </table>
        ) : (
          <pre className={styles.text}>（空文件）</pre>
        )}
      </div>
    </div>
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
    : /^(txt|log|csv|tsv)$/.test(extension)
      ? 'text'
      : 'code';
  return {
    kind,
    language:
      kind === 'code'
        ? (languages[extension] ?? extension)
        : /^(csv|tsv)$/.test(extension)
          ? extension
          : undefined,
    truncated: page.endLine < page.totalLines,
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
  const lines =
    lined && (selectable || anchor?.startLine) ? (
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
    ) : null;
  if (
    preview.kind === 'text' &&
    (preview.language === 'csv' || preview.language === 'tsv')
  ) {
    return (
      <DelimitedPreview
        content={preview.content}
        delimiter={preview.language === 'csv' ? ',' : '\t'}
        hasMore={!!preview.truncated}
        source={!!anchor?.startLine}
      >
        {lines}
      </DelimitedPreview>
    );
  }
  if (lines) return lines;
  switch (preview.kind) {
    case 'office':
      return (
        <div
          style={{ display: 'flex', flexDirection: 'column', height: '100%' }}
        >
          <Alert
            type="info"
            banner
            message={
              preview.truncated
                ? '由 Office 提取的文本，仅显示部分内容。请下载原文件查看完整内容和排版。'
                : '由 Office 提取的文本。请下载原文件查看完整排版、公式和图片。'
            }
          />
          <div style={{ flex: 1, minHeight: 0 }}>
            <DocumentPreview embedded name={name} markdown={preview.content} />
          </div>
        </div>
      );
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
  media: <PlayCircleOutlined />,
  archive: <FileZipOutlined />,
  office: <FileTextOutlined />,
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
  const rootId =
    resource?.ref?.rootId ?? ('path' in target ? target.rootId : undefined);
  const name = path
    ? documentNameFromPath(path.replace(/\\/g, '/'))
    : '代码片段';
  const { downloading, download } = useDeliverableDownload(
    workspaceId,
    path,
    name,
    rootId,
  );
  const [attempt, setAttempt] = useState(0);
  const anchor = resource?.ref?.anchor ?? undefined;
  const initialStart = anchor?.startLine ?? 1;
  const [start, setStart] = useState(initialStart);
  const [result, setResult] = useState<
    Reading | MediaPreview | ArchivePreview | PreviewError | { pdfUrl: string }
  >();
  const [range, setRange] = useState<LineRange | null>(null);
  const [view, setView] = useState<'render' | 'source'>(
    anchor?.startLine ? 'source' : 'render',
  );
  const pdf = !!path && /\.pdf$/i.test(path);
  const paged =
    !!resource?.ref &&
    !supportsExtendedPreview(path ?? '') &&
    !/\.(png|jpe?g|gif|webp|docx|xlsx|pptx)$/i.test(path ?? '');
  useEffect(() => {
    if (!path) return;
    const controller = new AbortController();
    const { signal } = controller;
    let pdfUrl: string | undefined;
    setResult(undefined);
    setRange(null);
    async function read(filePath: string) {
      try {
        if (pdf) {
          const blob = await downloadWorkspaceFile(workspaceId, filePath, {
            disposition: 'inline',
            rootId,
            signal,
          });
          if (signal.aborted) return;
          pdfUrl = URL.createObjectURL(blob);
          setResult({ pdfUrl });
          return;
        }
        // 二进制格式由预览接口识别，无法内嵌时保留原件下载。
        const data =
          paged && resource && resource.canPreview !== false
            ? await readPage(resource, start, signal)
            : await loadFile(workspaceId, filePath, signal, {
                extended: true,
                rootId,
              });
        if (!signal.aborted) setResult(data);
      } catch (error) {
        if (signal.aborted) return;
        setResult(
          error instanceof PreviewError
            ? error
            : new PreviewError(
                error instanceof FileApiError ? error.status : 'offline',
              ),
        );
      }
    }
    void read(path);
    return () => {
      controller.abort();
      if (pdfUrl) URL.revokeObjectURL(pdfUrl);
    };
  }, [workspaceId, path, rootId, attempt, pdf, paged, resource, start]);

  const preview = useMemo<Reading | undefined>(() => {
    if ('code' in target) {
      return { kind: 'code', content: target.code, language: target.language };
    }
    return result && 'content' in result ? result : undefined;
  }, [target, result]);
  const page = preview?.page;
  const partial =
    !!page && (page.startLine !== 1 || page.endLine !== page.totalLines);
  const binary =
    result &&
    'kind' in result &&
    (result.kind === 'media' || result.kind === 'archive')
      ? result
      : undefined;
  const archive = binary?.kind === 'archive';
  const meta = useMemo(() => {
    if (binary?.kind === 'archive') return 'ZIP 压缩包';
    if (binary?.kind === 'media')
      return `${binary.mediaType === 'audio' ? '音频' : '视频'} · ${formatBytes(binary.size)}`;
    return preview && previewMeta(preview);
  }, [preview, binary]);
  const unavailable =
    result instanceof PreviewError && result.meta?.downloadable === false;

  return (
    <div className={styles.surface}>
      <header className={styles.header}>
        <div className={styles.identity}>
          <span className={styles.icon}>
            {icons[binary?.kind ?? preview?.kind ?? 'text']}
          </span>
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
          <Button
            type="text"
            aria-label={archive ? '下载压缩包' : '下载'}
            title={unavailable ? '该文件暂时无法下载，请重试预览' : '下载'}
            disabled={unavailable}
            icon={<DownloadOutlined />}
            loading={downloading}
            onClick={
              'code' in target
                ? () =>
                    triggerDownload({
                      filename: 'snippet.txt',
                      blob: new Blob([target.code], {
                        type: 'text/plain;charset=utf-8',
                      }),
                    })
                : download
            }
          >
            {archive ? '下载压缩包' : null}
          </Button>
          {controls && path && preview && !rootId && (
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
        {result && 'pdfUrl' in result ? (
          <iframe
            title="PDF 预览"
            src={result.pdfUrl}
            style={{ border: 0, width: '100%', height: '100%' }}
          />
        ) : binary?.kind === 'media' && path ? (
          <MediaPlayer
            workspaceId={workspaceId}
            path={path}
            rootId={rootId}
            preview={binary}
            onFailure={setResult}
          />
        ) : archive ? (
          <ArchiveList {...binary} />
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
        ) : result instanceof PreviewError && path ? (
          <FileNotice
            failure={result}
            path={path}
            name={name}
            downloading={downloading}
            download={download}
            retry={() => setAttempt((n) => n + 1)}
          />
        ) : (
          <Spin className={styles.loading} aria-label="正在读取文件" />
        )}
      </div>
    </div>
  );
}
