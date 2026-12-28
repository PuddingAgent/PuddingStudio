import type { ExtraProps } from 'react-markdown';

type Element = NonNullable<ExtraProps['node']>;
type Child = Element['children'][number];

// 只把候选路径交给 Drawer。授权、目录边界和格式均由服务端检查。
// 用临时片段穿过 sanitize 和 react-markdown 的协议过滤器，不放开 file: 或任意盘符协议。
const marker = '#pudding-preview=';
const fileSuffix = /\.[a-z][a-z0-9]{0,11}$/i;
const extension =
  /\.(?:md|markdown|txt|log|docx|xlsx|pptx|csv|json|pdf|zip|mp4|webm|mp3|wav|ogg|m4a|aac|flac|exe|msi|png|jpe?g|webp|gif|[cm]?[jt]s|[jt]sx|css|java|go|sql|c|cpp|cc|h|hpp|py|cs|rs|sh|bash|ps1|psm1|xml|html?|csproj|ya?ml)/i;
const knownFile = new RegExp(`${extension.source}$`, 'i');
// 无标记的正文只匹配已支持的后缀。盘符路径可含空格，尽早在第一个文件名处停下。
const start = /(?:^|(?<=[\s，。；：、（【“"'(<]))/;
const drivePath =
  /(?:file:\/\/\/)?[a-z]:[\\/][^:\r\n<>`"'|?*，。！？；：、【】“”]{1,1024}?/;
const token = /[^\s<>`"'|?*,，。！？；：、（）【】“”()[\]]+/;
const end = /(?=$|[\s,.;:!?，。！？；：、）】”"')>])/;
const bareFile = new RegExp(
  `${start.source}(?:${drivePath.source}|${token.source})${extension.source}${end.source}`,
  'gi',
);

function decode(value: string) {
  try {
    return decodeURIComponent(value);
  } catch {
    return value;
  }
}

export function deliverablePath(href: string): string | undefined {
  const raw = href.trim().split(/[?#]/, 1)[0];
  if (!raw || raw.startsWith('//')) return;
  // 不用 new URL，避免浏览器提前折叠 .. 或把盘符当协议。
  if (/^file:\/\//i.test(raw)) {
    const path = decode(raw.slice(7));
    if (!path.startsWith('/')) return `//${path}`; // 网络路径交由服务端明确拒绝
    return path.replace(/^\/(?=[a-z]:[\\/])/i, '');
  }
  const path = decode(raw);
  if (/^[a-z]:[\\/]/i.test(path)) return path;
  if (/^[a-z][\w+.-]*:/i.test(path) || /^\/(?:api|admin)(?:\/|$)/i.test(path))
    return;
  return fileSuffix.test(path) ? path : undefined;
}

export function markedPath(href?: string) {
  return href?.startsWith(marker)
    ? decode(href.slice(marker.length))
    : undefined;
}

function link(path: string, child: Child): Element {
  return {
    type: 'element',
    tagName: 'a',
    properties: { href: marker + encodeURIComponent(path) },
    children: [child],
  };
}

function splitText(value: string): Child[] {
  const children: Child[] = [];
  let start = 0;
  for (const match of value.matchAll(bareFile)) {
    const path = deliverablePath(match[0]);
    if (!path) continue;
    const index = match.index;
    if (index > start)
      children.push({ type: 'text', value: value.slice(start, index) });
    children.push(link(path, { type: 'text', value: match[0] }));
    start = index + match[0].length;
  }
  if (start < value.length)
    children.push({ type: 'text', value: value.slice(start) });
  return children;
}

function transform(node: Child): Child | Child[] {
  if (node.type === 'text') return splitText(node.value);
  if (node.type !== 'element') return node;
  const { tagName, properties, children } = node;
  if (tagName === 'a' || tagName === 'img') {
    const url = tagName === 'a' ? properties.href : properties.src;
    const path = typeof url === 'string' && deliverablePath(url);
    if (path && tagName === 'img' && !String(url).startsWith('/')) {
      return link(path, {
        type: 'text',
        value: String(properties.alt || path),
      });
    }
    if (path && tagName === 'a')
      properties.href = marker + encodeURIComponent(path);
    return node;
  }
  if (tagName === 'pre' || tagName === 'script' || tagName === 'style')
    return node;
  if (tagName === 'code') {
    // 行内代码仅在整段就是路径时可点。公式、围栏与已有链接标签均不再切分。
    const text =
      children.length === 1 && children[0].type === 'text' && children[0].value;
    if (
      text &&
      !properties.className &&
      !text.includes('\n') &&
      (/^(?:file:\/\/\/|[a-z]:[\\/]|\.{0,2}\/)/i.test(text) ||
        (knownFile.test(text) && !/\s/.test(text)))
    ) {
      const path = deliverablePath(text);
      if (path) return link(path, node);
    }
    return node;
  }
  node.children = children.flatMap(transform);
  return node;
}

export function rehypeDeliverableLinks() {
  return (tree: Pick<Element, 'children'>) => {
    tree.children = tree.children.flatMap(transform);
  };
}
