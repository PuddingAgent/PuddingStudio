import { buildAuthHeaders, formatBytes } from './documentSource';

export type Preview = {
  kind: 'markdown' | 'text' | 'image' | 'code';
  content: string;
  language?: string;
  lastModifiedUtc?: string;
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

export async function loadFile(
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
      (!/^data:image\/(?:png|jpeg|webp|gif);base64,[A-Za-z0-9+/]+={0,2}$/.test(
        data.content,
      ) ||
        (data.content.length - data.content.indexOf(',') - 1) % 4 !== 0))
  ) {
    throw new Error('无法识别文件内容');
  }
  return {
    kind: data.kind,
    content: data.content,
    language: typeof data.language === 'string' ? data.language : undefined,
    lastModifiedUtc:
      data.lastModifiedUtc ?? response.headers?.get('Last-Modified'),
  };
}

// 下载使用原始预览内容，Markdown 的 front matter 只在阅读时隐藏。
// 图片按 base64 有效位计算字节数，仅在下载时解码。
export function previewMeta({
  kind,
  content,
  language,
  lastModifiedUtc,
}: Preview) {
  let type: string;
  let bytes: number;
  if (kind === 'image') {
    type = content
      .slice('data:image/'.length, content.indexOf(';'))
      .toUpperCase();
    const length = content.length - content.indexOf(',') - 1;
    const padding = content.endsWith('==') ? 2 : content.endsWith('=') ? 1 : 0;
    bytes = (length / 4) * 3 - padding;
  } else {
    type = { markdown: 'Markdown', text: '纯文本', code: language || '代码' }[
      kind
    ];
    bytes = new Blob([content]).size;
  }
  const parts = [type, formatBytes(bytes)];
  if (
    typeof lastModifiedUtc === 'string' &&
    Number.isFinite(Date.parse(lastModifiedUtc))
  ) {
    parts.push(`修改于 ${new Date(lastModifiedUtc).toLocaleString('zh-CN')}`);
  }
  return parts.join(' · ');
}

export function previewBlob({ kind, content }: Preview) {
  if (kind === 'image') {
    const binary = atob(content.slice(content.indexOf(',') + 1));
    const bytes = new Uint8Array(binary.length);
    for (let i = 0; i < bytes.length; i++) bytes[i] = binary.charCodeAt(i);
    return new Blob([bytes], { type: content.slice(5, content.indexOf(';')) });
  }
  return new Blob([content], {
    type:
      kind === 'markdown'
        ? 'text/markdown;charset=utf-8'
        : 'text/plain;charset=utf-8',
  });
}
