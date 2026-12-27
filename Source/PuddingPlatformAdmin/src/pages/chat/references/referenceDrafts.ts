import {
  anchorText,
  refKey,
  refLabel,
  type ReferenceScope,
  type ResourceRef,
  type VersionPolicy,
} from './resourceRef';
import { redactSecrets } from './redaction';

/** 单条引用保留在内存中的内容上限；超过部分被截断并提示。 */
export const MAX_REFERENCE_CHARS = 400_000;
/** 超过该体量的文件在加入前需要用户确认。 */
export const LARGE_FILE_BYTES = 100 * 1024;
export const DEFAULT_CONTEXT_TOKENS = 128_000;
export const WARN_RATIO = 0.8;
const SUMMARY_HEAD = 40;
const SUMMARY_TAIL = 10;

export interface DraftReference {
  id: string;
  ref: ResourceRef;
  label: string;
  policy: VersionPolicy;
  scope: ReferenceScope;
  language?: string;
  /** 已脱敏的完整内容；目录引用没有内容。 */
  content?: string;
  sizeBytes: number;
  /** 目录引用的文件数。 */
  fileCount?: number;
  redactions: number;
  truncated?: boolean;
}

export const NO_REFERENCES: DraftReference[] = [];

export function byteLength(text: string): number {
  if (typeof TextEncoder !== 'undefined')
    return new TextEncoder().encode(text).length;
  return text.length;
}

/** 粗略估算：CJK 约 1 字符 1 token，其余约 4 字符 1 token。 */
export function estimateTokens(text: string): number {
  let cjk = 0;
  for (const ch of text) {
    const code = ch.codePointAt(0)!;
    if (
      (code >= 0x3040 && code <= 0x30ff) ||
      (code >= 0x3400 && code <= 0x9fff) ||
      (code >= 0xac00 && code <= 0xd7af) ||
      (code >= 0xff00 && code <= 0xffef)
    )
      cjk++;
  }
  return cjk + Math.ceil((text.length - cjk) / 4);
}

export function formatSize(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024)
    return `${(bytes / 1024).toFixed(bytes < 10240 ? 1 : 0)} KB`;
  return `${(bytes / 1024 / 1024).toFixed(1)} MB`;
}

export function formatTokens(tokens: number): string {
  return tokens >= 1000
    ? `${(tokens / 1000).toFixed(tokens >= 10000 ? 0 : 1)}K`
    : String(tokens);
}

/** 实际会发给智能体的文本，受 scope 与锚点控制。 */
export function effectiveText(item: DraftReference): string {
  const content = item.content;
  if (content === undefined) return '';
  // 行段内容已经由服务端按锚点截取，绝不能用文件中的绝对行号再切片。
  if (item.scope === 'summary') {
    const lines = content.split('\n');
    if (lines.length <= SUMMARY_HEAD + SUMMARY_TAIL) return content;
    const omitted = lines.length - SUMMARY_HEAD - SUMMARY_TAIL;
    return [
      ...lines.slice(0, SUMMARY_HEAD),
      `… （已省略 ${omitted} 行）…`,
      ...lines.slice(-SUMMARY_TAIL),
    ].join('\n');
  }
  return content;
}

export function itemTokens(item: DraftReference): number {
  if (item.content === undefined) {
    return estimateTokens(item.ref.stableId);
  }
  return estimateTokens(effectiveText(item));
}

export function itemBytes(item: DraftReference): number {
  return item.content === undefined
    ? byteLength(item.ref.stableId)
    : byteLength(effectiveText(item));
}

export interface ContextUsage {
  refTokens: number;
  refBytes: number;
  baseTokens: number;
  limit: number;
  /** 引用加既有对话占上限的比例（0~1+）。 */
  ratio: number;
  warn: boolean;
  largestId?: string;
  largestShare: number;
}

export function computeUsage(
  items: DraftReference[],
  baseTokens = 0,
  limit = DEFAULT_CONTEXT_TOKENS,
): ContextUsage {
  const safeLimit = limit > 0 ? limit : DEFAULT_CONTEXT_TOKENS;
  let refTokens = 0;
  let refBytes = 0;
  let largest: { id: string; tokens: number } | undefined;
  for (const item of items) {
    const tokens = itemTokens(item);
    refTokens += tokens;
    refBytes += itemBytes(item);
    if (!largest || tokens > largest.tokens) largest = { id: item.id, tokens };
  }
  const ratio = (baseTokens + refTokens) / safeLimit;
  return {
    refTokens,
    refBytes,
    baseTokens,
    limit: safeLimit,
    ratio,
    warn: ratio >= WARN_RATIO,
    largestId: largest?.id,
    largestShare: largest && refTokens > 0 ? largest.tokens / refTokens : 0,
  };
}

export type TrimAction = 'summary' | 'selection' | 'remove';

export function availableTrims(item: DraftReference): TrimAction[] {
  const actions: TrimAction[] = [];
  const lines = item.content?.split('\n').length ?? 0;
  if (item.scope === 'full' && item.ref.anchor?.startLine)
    actions.push('selection');
  if (item.scope !== 'summary' && lines > SUMMARY_HEAD + SUMMARY_TAIL)
    actions.push('summary');
  actions.push('remove');
  return actions;
}

export function applyTrim(
  items: DraftReference[],
  id: string,
  action: TrimAction,
): DraftReference[] {
  if (action === 'remove') return items.filter((i) => i.id !== id);
  return items.map((i) =>
    i.id === id
      ? { ...i, scope: action === 'selection' ? 'selection' : 'summary' }
      : i,
  );
}

export interface NewReferenceInput {
  ref: ResourceRef;
  content?: string;
  language?: string;
  sizeBytes?: number;
  fileCount?: number;
  truncated?: boolean;
}

export function createReference(input: NewReferenceInput): DraftReference {
  let content = input.content;
  let truncated = !!input.truncated;
  let redactions = 0;
  if (content !== undefined) {
    const result = redactSecrets(content);
    content = result.text;
    redactions = result.count;
    if (content.length > MAX_REFERENCE_CHARS) {
      content = content.slice(0, MAX_REFERENCE_CHARS);
      truncated = true;
    }
  }
  const anchored = !!input.ref.anchor?.startLine;
  return {
    id: refKey(input.ref),
    ref: input.ref,
    label: refLabel(input.ref),
    policy: input.ref.versionRef ? 'snapshot' : 'follow',
    scope: anchored ? 'selection' : 'full',
    language: input.language,
    content,
    sizeBytes:
      input.sizeBytes ?? (content === undefined ? 0 : byteLength(content)),
    fileCount: input.fileCount,
    redactions,
    truncated,
  };
}

/** 相同引用不重复加入；返回新数组与是否新增。 */
export function addReference(
  list: DraftReference[],
  item: DraftReference,
): { list: DraftReference[]; added: boolean } {
  if (list.some((i) => i.id === item.id)) return { list, added: false };
  return { list: [...list, item], added: true };
}

/** 集合内是否混有不同版本来源（跨工作树 / 分支 / 交付轮次）。 */
export function versionSources(items: DraftReference[]): string[] {
  return [...new Set(items.map((i) => i.ref.versionRef ?? '当前工作树'))];
}

export function hasMixedVersions(items: DraftReference[]): boolean {
  // 文件修改时间各不相同，只有同一路径的多个修订或不同来源才需提示。
  const roots = new Set(items.map((i) => i.ref.repoId ?? i.ref.rootId));
  if (roots.size > 1) return true;
  const versions = new Map<string, string>();
  for (const { ref } of items) {
    if (!ref.versionRef) continue;
    if (
      versions.has(ref.stableId) &&
      versions.get(ref.stableId) !== ref.versionRef
    )
      return true;
    versions.set(ref.stableId, ref.versionRef);
  }
  return false;
}

function fence(text: string): string {
  let longest = 0;
  for (const mark of text.matchAll(/`+/g))
    longest = Math.max(longest, mark[0].length);
  return '`'.repeat(Math.max(3, longest + 1));
}

export interface ComposedMessage {
  content: string;
  metadata: Record<string, string>;
}

/**
 * 把草稿引用并入待发消息。引用只授予本轮读取上下文：
 * 这里不产生任何建单、写文件或授权元数据。
 */
export function composeMessage(
  text: string,
  items: DraftReference[],
): ComposedMessage {
  if (!items.length) return { content: text, metadata: {} };
  const blocks = items.map((item, index) => {
    const version = item.ref.versionRef ?? '当前工作树';
    const policy = item.policy === 'snapshot' ? '固定版本' : '按路径引用';
    const scope =
      item.ref.resourceType === 'directory'
        ? '目录路径'
        : item.scope === 'selection'
          ? '仅选中行'
          : item.scope === 'summary'
            ? '头尾摘要'
            : '完整内容';
    const header = `[引用 ${index + 1}] ${item.ref.stableId}${
      anchorText(item.ref.anchor) ? ' ' + anchorText(item.ref.anchor) : ''
    } · 版本：${version}（${policy}）· ${scope}${
      item.redactions ? ` · 已脱敏 ${item.redactions} 处` : ''
    }`;
    if (item.content === undefined) {
      return `${header}\n（目录引用，${item.truncated ? '至少' : '共'} ${item.fileCount ?? '若干'} 个文件，请按需读取，不要整体展开）`;
    }
    const body = effectiveText(item);
    const mark = fence(body);
    return `${header}${item.truncated ? ' · 内容过长已截断' : ''}\n${mark}${item.language ?? ''}\n${body}\n${mark}`;
  });
  const content = `${text.trimEnd()}\n\n---\n引用材料（${items.length} 项，只读上下文）\n\n${blocks.join('\n\n')}`;
  return {
    content,
    metadata: {
      resourceRefCount: String(items.length),
      resourceRefs: JSON.stringify(
        items.map((i) => ({ ...i.ref, policy: i.policy, scope: i.scope })),
      ),
    },
  };
}
