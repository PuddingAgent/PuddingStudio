import { Alert, Button, Spin, Typography } from 'antd';
import Prism from 'prismjs';
import React, { useEffect, useRef, useState } from 'react';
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
import { useChatMessageStyles } from '../styles/messageStyleContext';
import type { PreviewTarget } from './DeliverableProvider';
import { buildAuthHeaders, documentNameFromPath } from './documentSource';
import { splitFrontMatter } from './frontMatter';

type Preview = {
  kind: 'markdown' | 'text' | 'image' | 'code';
  content: string;
  language?: string;
};

const errors: Record<number, string> = {
  400: '路径无效或超出当前工作区',
  401: '请登录后再预览文件',
  403: '没有读取该文件的权限',
  404: '文件不存在或没有访问权限',
  413: '文件超过预览大小上限',
  415: '暂不支持预览该文件格式',
  503: '工作区目录不可用',
};

async function loadFile(
  workspaceId: string,
  path: string,
  signal: AbortSignal,
): Promise<Preview> {
  const query = new URLSearchParams({ path });
  const response = await fetch(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/files/preview?${query}`,
    {
      headers: buildAuthHeaders(),
      cache: 'no-store',
      signal,
    },
  );
  if (!response.ok) {
    const detail = await response.json().catch(() => null);
    throw new Error(
      detail?.message || errors[response.status] || '文件读取失败',
    );
  }
  const data = await response.json();
  if (
    typeof data?.content !== 'string' ||
    !['markdown', 'text', 'image', 'code'].includes(data.kind) ||
    (data.kind === 'image' &&
      !/^data:image\/(?:png|jpeg|webp|gif);base64,/.test(data.content))
  ) {
    throw new Error('无法识别文件内容');
  }
  return data;
}

function CodePreview({
  content,
  language = 'text',
}: Pick<Preview, 'content' | 'language'>) {
  const { styles } = useChatMessageStyles();
  const ref = useRef<HTMLElement>(null);
  const grammar =
    Object.hasOwn(Prism.languages, language) && Prism.languages[language];
  const large = content.length > 100_000;
  const highlight = !large && grammar && typeof grammar === 'object';
  useEffect(() => {
    if (ref.current && highlight) Prism.highlightElement(ref.current);
  }, [content, language, highlight]);

  return (
    <div className={styles.codeBlockWrap}>
      <div className={styles.codeBlockBanner}>
        <span className={styles.codeLanguageLabel}>
          {language}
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

function FilePreview({
  workspaceId,
  path,
}: {
  workspaceId: string;
  path: string;
}) {
  const { styles } = useChatMessageStyles();
  const [attempt, setAttempt] = useState(0);
  const [result, setResult] = useState<Preview | string>();
  useEffect(() => {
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

  if (result === undefined) return <Spin aria-label="正在读取文件" />;
  if (typeof result === 'string')
    return (
      <Alert
        type="error"
        showIcon
        message={result}
        action={
          <Button size="small" onClick={() => setAttempt((n) => n + 1)}>
            重试
          </Button>
        }
      />
    );
  const name = documentNameFromPath(path.replace(/\\/g, '/'));
  switch (result.kind) {
    case 'markdown':
      return (
        <DocumentPreview
          name={name}
          markdown={splitFrontMatter(result.content).body}
        />
      );
    case 'image':
      return (
        <ZoomableImage
          src={result.content}
          alt={name}
          imgClassName={styles.artifactImage}
        />
      );
    case 'code':
      return (
        <CodePreview content={result.content} language={result.language} />
      );
    case 'text':
      return (
        <pre style={{ whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' }}>
          {result.content || '（空文件）'}
        </pre>
      );
  }
}

export default function PreviewContent({
  workspaceId,
  target,
}: {
  workspaceId: string;
  target: PreviewTarget;
}) {
  return 'path' in target ? (
    <FilePreview workspaceId={workspaceId} path={target.path} />
  ) : (
    <CodePreview content={target.code} language={target.language} />
  );
}
