export type ResourceType =
  | 'file'
  | 'directory'
  | 'diff'
  | 'issue'
  | 'pull_request'
  | 'knowledge'
  | 'log';

export interface ResourceAnchor {
  startLine?: number;
  endLine?: number;
  /** Markdown 标题锚点 */
  heading?: string | null;
  /** 网页元素选择器（后续阶段使用） */
  selector?: string;
}

export interface ResourceRef {
  workspaceId: string;
  repoId?: string | null;
  rootId: string;
  resourceType: ResourceType;
  /** 稳定标识。文件为相对工作区根目录、使用 / 分隔的路径。 */
  stableId: string;
  /** commit / 交付轮次 / 文档修订；缺省表示“当前工作树”。 */
  versionRef?: string;
  anchor?: ResourceAnchor | null;
}

/** 草稿中的引用可跟随当前版本，也可锁定快照；进入验收证据的引用强制锁定。 */
export type VersionPolicy = 'follow' | 'snapshot';
/** 发给智能体的范围：整份内容、仅选中行，或头尾摘要。 */
export type ReferenceScope = 'full' | 'selection' | 'summary';

export function normalizePath(path: string): string {
  return path
    .replace(/\\/g, '/')
    .replace(/\/{2,}/g, '/')
    .replace(/^\.\//, '');
}

export function baseName(path: string): string {
  const parts = normalizePath(path).split('/').filter(Boolean);
  return parts[parts.length - 1] ?? path;
}

export function anchorText(anchor?: ResourceAnchor | null): string {
  if (!anchor) return '';
  if (anchor.startLine && anchor.endLine && anchor.endLine !== anchor.startLine)
    return `L${anchor.startLine}–${anchor.endLine}`;
  if (anchor.startLine) return `L${anchor.startLine}`;
  return anchor.heading ?? anchor.selector ?? '';
}

/** 同一资源、同一版本、同一锚点视为同一条引用。 */
export function refKey(ref: ResourceRef): string {
  return [
    ref.workspaceId,
    ref.rootId,
    ref.repoId,
    ref.resourceType,
    ref.stableId,
    ref.versionRef ?? '',
    ref.anchor?.startLine ?? '',
    ref.anchor?.endLine ?? '',
    ref.anchor?.heading ?? '',
    ref.anchor?.selector ?? '',
  ].join('|');
}

export function refLabel(ref: ResourceRef): string {
  const anchor = anchorText(ref.anchor);
  const name =
    ref.resourceType === 'directory'
      ? baseName(ref.stableId) + '/'
      : baseName(ref.stableId);
  return [name, anchor, ref.versionRef ? `(${ref.versionRef})` : '']
    .filter(Boolean)
    .join(' ');
}
