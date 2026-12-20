import {
  DownloadOutlined,
  ExportOutlined,
  FileTextOutlined,
  FileImageOutlined,
  FileOutlined,
  CodeOutlined,
} from '@ant-design/icons';
import { Alert, Button, Spin, Typography } from 'antd';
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
}: {
  name: string;
  preview: Preview;
}) {
  const { styles } = usePreviewStyles();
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
}: {
  workspaceId: string;
  target: PreviewTarget;
  titleId?: string;
  controls?: React.ReactNode;
}) {
  const { styles } = usePreviewStyles();
  const path = 'path' in target ? target.path : undefined;
  const name = path
    ? documentNameFromPath(path.replace(/\\/g, '/'))
    : '代码片段';
  const [attempt, setAttempt] = useState(0);
  const [result, setResult] = useState<Preview | string>();
  useEffect(() => {
    if (!path) return;
    const controller = new AbortController();
    const { signal } = controller;
    setResult(undefined);
    loadFile(workspaceId, path, signal).then(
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
  }, [workspaceId, path, attempt]);

  const preview = useMemo<Preview | undefined>(() => {
    if ('code' in target) {
      return { kind: 'code', content: target.code, language: target.language };
    }
    return typeof result === 'object' ? result : undefined;
  }, [target, result]);
  const meta = useMemo(() => preview && previewMeta(preview), [preview]);

  return (
    <div className={styles.surface}>
      <header className={styles.header}>
        <div className={styles.identity}>
          <span className={styles.icon}>{icons[preview?.kind ?? 'text']}</span>
          <div style={{ minWidth: 0 }}>
            <div id={titleId} className={styles.name} title={path}>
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
          {preview && (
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
          {controls && path && preview && (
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
      <div className={styles.body}>
        {preview ? (
          <PreviewBody name={name} preview={preview} />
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
