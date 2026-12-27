import { Modal } from 'antd';
import {
  LARGE_FILE_BYTES,
  createReference,
  estimateTokens,
  formatSize,
  formatTokens,
  type DraftReference,
} from './referenceDrafts';
import { blockedReason } from './redaction';
import { fileError, summarizeDirectory } from './fileTreeApi';
import { baseName, type ResourceRef } from './resourceRef';
import type { ReferenceDrafts } from './useReferenceDrafts';

export interface ConfirmOptions {
  title: string;
  body: string;
  okText: string;
  danger?: boolean;
}
export type Confirm = (options: ConfirmOptions) => Promise<boolean>;

export const modalConfirm: Confirm = (options) =>
  new Promise((resolve) => {
    Modal.confirm({
      title: options.title,
      content: options.body,
      okText: options.okText,
      cancelText: '取消',
      okButtonProps: options.danger ? { danger: true } : undefined,
      onOk: () => resolve(true),
      onCancel: () => resolve(false),
    });
  });

export type AddResult =
  | { status: 'added'; item: DraftReference }
  | { status: 'duplicate' | 'cancelled' | 'failed'; reason?: string };

export interface AddHost {
  workspaceId: string;
  scope: string;
  references: Pick<ReferenceDrafts, 'add'>;
  confirm?: Confirm;
}

export interface AddFileInput {
  ref: ResourceRef;
  content: string;
  language?: string;
  sizeBytes?: number;
}

/**
 * 文件加入对话草稿：先过敏感文件护栏，再对大文件确认，最后脱敏入草稿。
 * 引用只放进草稿，不发送、不建单。
 */
export async function addFileToContext(
  host: AddHost,
  input: AddFileInput,
): Promise<AddResult> {
  const confirm = host.confirm ?? modalConfirm;
  const { ref } = input;
  const path = ref.stableId;
  if (!ref.versionRef || !ref.rootId || ref.workspaceId !== host.workspaceId)
    return { status: 'failed', reason: '文件来源已变化，请重新选择' };
  const blocked = blockedReason(path);
  if (blocked) {
    const proceed = await confirm({
      title: '该文件默认不允许加入对话',
      body: `${baseName(path)}：${blocked.message}。仍要继续吗？继续后内容会先脱敏，但无法保证所有敏感信息都被识别，请确认确有排障需要。`,
      okText: '我了解风险，脱敏后添加',
      danger: true,
    });
    if (!proceed) return { status: 'cancelled', reason: blocked.message };
  }
  const size = input.sizeBytes ?? new Blob([input.content]).size;
  if (size > LARGE_FILE_BYTES) {
    const tokens = estimateTokens(input.content);
    const proceed = await confirm({
      title: '文件较大',
      body: `${baseName(path)} 约 ${formatSize(size)}，预计占用 ${formatTokens(tokens)} tokens。确认加入对话吗？也可以缩小引用范围。`,
      okText: '仍然添加',
    });
    if (!proceed) return { status: 'cancelled', reason: '文件较大，已取消' };
  }
  const item = createReference({
    ref,
    content: input.content,
    language: input.language,
    sizeBytes: size,
  });
  return host.references.add(host.scope, item)
    ? { status: 'added', item }
    : { status: 'duplicate' };
}

export async function addDirectoryToContext(
  host: AddHost,
  ref: ResourceRef,
  signal?: AbortSignal,
): Promise<AddResult> {
  const confirm = host.confirm ?? modalConfirm;
  let summary;
  try {
    summary = await summarizeDirectory(ref, signal);
  } catch (error) {
    if (signal?.aborted) return { status: 'cancelled' };
    return { status: 'failed', reason: fileError(error) };
  }
  const more = summary.truncated ? '扫描达到上限，已发现至少' : '共';
  const proceed = await confirm({
    title: '引用整个目录？',
    body: `${baseName(ref.stableId)}/ ${more} ${summary.fileCount} 个文件，约 ${formatSize(summary.totalBytes)}。仅发送目录路径，不展开文件内容。`,
    okText: '加入目录引用',
  });
  if (!proceed || signal?.aborted) return { status: 'cancelled' };
  const item = createReference({
    ref,
    sizeBytes: summary.totalBytes,
    fileCount: summary.fileCount,
    truncated: summary.truncated,
  });
  return host.references.add(host.scope, item)
    ? { status: 'added', item }
    : { status: 'duplicate' };
}

export interface QuickPrompt {
  key: string;
  label: string;
  text: string;
}

const READ_ONLY_NOTE = '（仅回答问题，不要修改文件，也不要创建任务）';

const CODE_PROMPTS: QuickPrompt[] = [
  {
    key: 'explain',
    label: '解释这段代码',
    text: `请解释所引用代码的作用与关键逻辑。${READ_ONLY_NOTE}`,
  },
  {
    key: 'risk',
    label: '查风险',
    text: `请检查所引用代码是否存在缺陷或风险，并按严重程度列出。${READ_ONLY_NOTE}`,
  },
  {
    key: 'summary',
    label: '总结',
    text: `请用几句话总结所引用内容。${READ_ONLY_NOTE}`,
  },
];
const DOC_PROMPTS: QuickPrompt[] = [
  {
    key: 'summary',
    label: '总结要点',
    text: `请总结所引用内容的要点。${READ_ONLY_NOTE}`,
  },
  {
    key: 'actions',
    label: '提取待办',
    text: `请从所引用内容中提取明确的待办与结论。${READ_ONLY_NOTE}`,
  },
];

export function quickPrompts(codeControls: boolean): QuickPrompt[] {
  return codeControls ? CODE_PROMPTS : DOC_PROMPTS;
}

export interface TaskPrefill {
  title: string;
  description: string;
  acceptanceCriteria?: string;
}

/** 创建任务草稿：预填目标与引用位置，不自动提交。 */
export function taskPrefill(refs: ResourceRef[]): TaskPrefill {
  const names = [...new Set(refs.map((r) => baseName(r.stableId)))];
  const title = names.length
    ? `处理 ${names.slice(0, 2).join('、')}${names.length > 2 ? ' 等' : ''}`
    : '';
  const lines = refs.map((r) => {
    const a = r.anchor;
    const where = a?.startLine
      ? ` 第 ${a.startLine}${a.endLine && a.endLine !== a.startLine ? `–${a.endLine}` : ''} 行`
      : '';
    return `- ${r.stableId}${where}（工作区 ${r.workspaceId}，目录 ${r.rootId}${r.versionRef ? `，版本 ${r.versionRef}` : ''}）`;
  });
  return {
    title,
    acceptanceCriteria: lines.length
      ? '核对引用材料的版本和范围，说明处理结果并附验证记录。'
      : undefined,
    description: lines.length ? `相关资料：\n${lines.join('\n')}\n` : '',
  };
}
