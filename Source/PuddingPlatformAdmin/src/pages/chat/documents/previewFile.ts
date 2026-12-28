import { buildAuthHeaders, formatBytes } from './documentSource';

const previewKinds = ['markdown', 'text', 'image', 'code', 'office'] as const;

// 文件树和交付清单的预览标记仅覆盖基础格式。扩展格式仍由预览接口确认。
export function supportsExtendedPreview(path: string) {
  return /\.(zip|mp3|wav|ogg|m4a|aac|flac|mp4|webm)$/i.test(path);
}

export type Preview = {
  kind: (typeof previewKinds)[number];
  content: string;
  language?: string;
  lastModifiedUtc?: string;
  truncated?: boolean;
};

export type ArchivePreview = {
  kind: 'archive';
  entries: { name: string; size: number; compressedSize?: number }[];
  totalEntries: number;
};

export type MediaPreview = {
  kind: 'media';
  mediaType: 'audio' | 'video';
  size: number;
};

type PreviewStatus = number | 'invalid' | 'offline' | 'playback';

export class PreviewError extends Error {
  constructor(
    readonly status: PreviewStatus,
    message = previewFailureText(status),
    readonly meta?: {
      fileName?: string;
      size?: number;
      lastModifiedUtc?: string;
      downloadable?: boolean;
    },
  ) {
    super(message);
  }
}

const errors: Record<PreviewStatus, string> = {
  playback: '暂时无法播放，请重试或下载后在本地播放',
  invalid: '无法识别文件内容',
  offline: '无法连接工作区，请检查网络后重试',
  400: '路径无效或超出当前工作区',
  401: '请登录后再预览文件',
  403: '没有读取该文件的权限',
  404: '文件不存在或没有访问权限',
  409: '工作区目录或文件已变更，请刷新文件列表后重试',
  413: '文件超过预览大小上限',
  415: '暂不支持预览该文件格式',
  416: '文件为空或行号已超出范围，请重新选择',
  503: '工作区目录不可用',
};

/** 服务端的错误说明可能带诊断字段，预览区只使用本地文案。 */
export function previewFailureText(status: PreviewStatus) {
  return errors[status] ?? '无法预览文件，请稍后重试';
}

function validSize(value: unknown): value is number {
  return typeof value === 'number' && Number.isSafeInteger(value) && value >= 0;
}

// 搜索结果中的简略预览只读取原有的字符串内容。完整预览可另外请求媒体和压缩包元信息。
type ExtendedOptions = { extended: true; rootId?: string };
type ExtendedPreview = Preview | ArchivePreview | MediaPreview;

export function loadFile(
  workspaceId: string,
  path: string,
  signal: AbortSignal,
): Promise<Preview>;
export function loadFile(
  workspaceId: string,
  path: string,
  signal: AbortSignal,
  options: ExtendedOptions,
): Promise<ExtendedPreview>;
export async function loadFile(
  workspaceId: string,
  path: string,
  signal: AbortSignal,
  options?: ExtendedOptions,
): Promise<ExtendedPreview> {
  const query = new URLSearchParams({ path });
  if (options?.extended) query.set('extended', 'true');
  if (options?.rootId) query.set('rootId', options.rootId);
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
    throw new PreviewError(
      response.status,
      typeof detail?.message === 'string' && detail.message.trim()
        ? detail.message
        : errors[response.status] || '文件读取失败',
      response.status === 415 || response.status === 413
        ? {
            fileName:
              typeof detail?.fileName === 'string'
                ? detail.fileName
                : undefined,
            size:
              Number.isSafeInteger(detail?.size) && detail.size >= 0
                ? detail.size
                : undefined,
            lastModifiedUtc:
              typeof detail?.lastModifiedUtc === 'string'
                ? detail.lastModifiedUtc
                : undefined,
            downloadable:
              typeof detail?.downloadable === 'boolean'
                ? detail.downloadable
                : undefined,
          }
        : undefined,
    );
  }
  const data = await response.json();
  if (options?.extended && data?.kind === 'media') {
    const { mediaType, size } = data.meta ?? {};
    if ((mediaType !== 'audio' && mediaType !== 'video') || !validSize(size))
      throw new PreviewError('invalid');
    return { kind: 'media', mediaType, size };
  }
  if (options?.extended && data?.kind === 'archive') {
    const { content, totalEntries } = data;
    if (
      !Array.isArray(content) ||
      !validSize(totalEntries) ||
      totalEntries < content.length ||
      content.some(
        (entry) =>
          typeof entry?.name !== 'string' ||
          !validSize(entry.size) ||
          (entry.compressedSize !== undefined &&
            !validSize(entry.compressedSize)),
      )
    )
      throw new PreviewError('invalid');
    return { kind: 'archive', entries: content, totalEntries };
  }
  if (
    typeof data?.content !== 'string' ||
    !previewKinds.includes(data.kind) ||
    (data.kind === 'image' &&
      (!/^data:image\/(?:png|jpeg|webp|gif);base64,[A-Za-z0-9+/]+={0,2}$/.test(
        data.content,
      ) ||
        (data.content.length - data.content.indexOf(',') - 1) % 4 !== 0))
  ) {
    throw new PreviewError('invalid');
  }
  return {
    kind: data.kind,
    truncated: data.truncated === true,
    content: data.content,
    language: typeof data.language === 'string' ? data.language : undefined,
    lastModifiedUtc:
      data.lastModifiedUtc ?? response.headers?.get('Last-Modified'),
  };
}

// 图片按 base64 有效位计算字节数。Office 提取文本的大小无法反映原件大小。
export function previewMeta({
  kind,
  content,
  language,
  lastModifiedUtc,
}: Preview) {
  let type: string;
  let bytes: number | undefined;
  if (kind === 'office') {
    type = 'Office 文档';
  } else if (kind === 'image') {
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
  const parts = [type];
  if (bytes !== undefined) parts.push(formatBytes(bytes));
  if (
    typeof lastModifiedUtc === 'string' &&
    Number.isFinite(Date.parse(lastModifiedUtc))
  ) {
    parts.push(`修改于 ${new Date(lastModifiedUtc).toLocaleString('zh-CN')}`);
  }
  return parts.join(' · ');
}

/** 只处理预览窗口，引用字段中的双引号、换行和分隔符遵循 RFC 4180。 */
export function parseDelimited(content: string, delimiter: ',' | '\t') {
  const rows: string[][] = [];
  let row: string[] = [];
  let field = '';
  let quoted = false;
  let wide = false;
  let offset = content.startsWith('\uFEFF') ? 1 : 0;
  let rowStart = offset;
  const flush = () => {
    if (row.length < 50) row.push(field);
    else wide = true;
    field = '';
  };
  while (offset < content.length && rows.length < 500) {
    const char = content[offset++];
    if (quoted) {
      if (char !== '"') field += char;
      else if (content[offset] === '"') {
        field += '"';
        offset++;
      } else quoted = false;
    } else if (char === '"' && !field) {
      quoted = true;
    } else if (char === delimiter) {
      flush();
    } else if (char === '\r' || char === '\n') {
      if (char === '\r' && content[offset] === '\n') offset++;
      flush();
      rows.push(row);
      row = [];
      rowStart = offset;
    } else field += char;
  }
  if (offset > rowStart) {
    flush();
    rows.push(row);
  }
  return {
    rows,
    wide,
    more: offset < content.length,
    raw: content.slice(0, offset),
  };
}
