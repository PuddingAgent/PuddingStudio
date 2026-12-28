import { formatTaskDisplayKey } from '@/components/tasks/taskNumber';
import { plainText, toolDisplayName } from '@/taskPresentation';
// ── ToolCallRow：工具调用行（CU-07，基于 ToolNode，迁移自 P1-1 TimelineItem 版）──
// 单行 32px 摘要（StateDot + 工具名 + 2×2 分隔点 + summary FILL）+ 整行展开 IN/OUT 卡。
// 数据源：ExecutionFlowNode kind='tool' → ToolNode（executionFlowProjector.ts）。
//  - call/result 已在投影器内按 canonical toolCallId 精确配对（乱序也正确）；
//  - state 三态：running / completed / failed（投影器终态单调守卫保障）。
// 复用共享 chrome ExecutionDisclosureRow（CU-05 §5.1 + §6.1）：leading 16px 槽 /
// chevron 占位稳定 / 整行可点（≥32px）/ Enter+Space 键盘展开 / 32px 缩进展开体。
// 保留旧实现算法：summarizeArguments / truncateSingleLine / firstNonEmptyLine /
// tryParseObject / getStringField / buildOutBody（迁移自 components/ToolCallRow.tsx）。
// 摘要映射对齐 G1/G2 服务端契约：ToolNode.presentation.kind（八类 intent 词表）。
// I-10（§7.8）：title 与主参数 command/path/query/task 摘要多行化
// （truncateMultiline 有界 + titleWrap/summaryMulti 可换行样式）；
// 原始 arguments/output/presentation renderer 仍受行自身 expanded 控制（详情仍懒）。
import React, { useState } from 'react';
import type { ToolNode } from '../../projections/executionFlowProjector';
import type { ToolPresentationKind } from '@/services/platform/api';
import { useExecutionFlowStyles } from '../../styles/execution-flow.styles';
import { useToolCallStyles } from '../../styles/toolcall.styles';
import { sanitizeProcessText } from '../processPreview';
import { summarizeError } from '../../utils/summarizeError';
import { formatDurationMs } from '../../utils/formatDuration';
import {
  getPresentationKind,
  resolveRenderer,
} from '../../presentation/PresentationRegistry';
import {
  extractFilePath,
  parseDiffLines,
} from '../../presentation/renderers/diff';
import {
  payloadText,
  readMetaString,
} from '../../presentation/renderers/rendererKit';
import StateDot from '../StateDot';
import { ExecutionDisclosureRow } from './ExecutionDisclosureRow';

export type ToolCallRowStatus = 'running' | 'done' | 'error';

/** ToolNode.state → 行状态（验收 1 四态映射：running→running；completed→done；failed→error）。 */
export const mapToolStateToRowStatus = (
  state: ToolNode['state'],
): ToolCallRowStatus => {
  if (state === 'running') return 'running';
  if (state === 'failed') return 'error';
  return 'done';
};

/** 单行截断摘要（空白压缩 + 超长追加 …） */
const truncateSingleLine = (text: string, max = 140): string => {
  const clean = text.replace(/\s+/g, ' ').trim();
  if (!clean) return '';
  return clean.length > max ? `${clean.slice(0, max)}…` : clean;
};

/**
 * 多行摘要上限（I-10 §7.8）：保留换行的同时保证有界，
 * 不把任意长原文整段挂进折叠行（摘要生成必须有界）。
 */
const MULTILINE_SUMMARY_MAX = 280;

/** 多行截断摘要（I-10）：保留换行与原始缩进，超长有界追加 …；空白压缩只属于单行路径。 */
const truncateMultiline = (
  text: string,
  max = MULTILINE_SUMMARY_MAX,
): string => {
  const clean = text.replace(/\r\n?/g, '\n').replace(/[ \t]+$/gm, '');
  const trimmed = clean.replace(/^\n+/, '').replace(/\s+$/, '');
  if (!trimmed) return '';
  return trimmed.length > max ? `${trimmed.slice(0, max)}…` : trimmed;
};

/** 首个非空行（output/message 摘要用） */
const firstNonEmptyLine = (text?: string): string => {
  const safe = sanitizeProcessText(text, { compact: false });
  if (!safe) return '';
  return (
    safe
      .split(/\r?\n/)
      .map((line) => line.trim())
      .find((line) => line.length > 0) ?? ''
  );
};

const tryParseObject = (text?: string): Record<string, unknown> | null => {
  const safe = sanitizeProcessText(text, { compact: false });
  if (!safe?.startsWith('{')) return null;
  try {
    const parsed = JSON.parse(safe);
    return parsed && typeof parsed === 'object' && !Array.isArray(parsed)
      ? (parsed as Record<string, unknown>)
      : null;
  } catch {
    return null;
  }
};

const getStringField = (
  obj: Record<string, unknown> | null,
  names: string[],
): string => {
  if (!obj) return '';
  for (const name of names) {
    const value = obj[name];
    if (typeof value === 'string' && value.trim()) return value;
  }
  for (const value of Object.values(obj)) {
    if (value && typeof value === 'object' && !Array.isArray(value)) {
      const nested = getStringField(value as Record<string, unknown>, names);
      if (nested) return nested;
    }
  }
  return '';
};

const getNumberField = (
  obj: Record<string, unknown> | null,
  names: string[],
): number | undefined => {
  if (!obj) return undefined;
  for (const name of names) {
    const value = obj[name];
    if (typeof value === 'number' && Number.isFinite(value)) return value;
    if (typeof value === 'string' && value.trim() && Number.isFinite(Number(value))) {
      return Number(value);
    }
  }
  return undefined;
};

const normalizeToolKey = (rawName?: string): string => {
  const raw = (rawName ?? '').trim().toLowerCase();
  if (!raw) return '';
  const mcpDouble = /^mcp__[^_]+(?:-[^_]+)*__(.+)$/.exec(raw);
  if (mcpDouble) return mcpDouble[1];
  const mcpSingle = /^mcp_puddinghub_(.+)$/.exec(raw);
  if (mcpSingle) return mcpSingle[1];
  return raw;
};

// Task tools accept either a board number or an internal ID. Only a business
// number belongs in the collapsed row. The original arguments remain available.
function taskReference(args: Record<string, unknown>, output?: string, allowId = false): string {
  const result = tryParseObject(output);
  const taskId = getStringField(args, allowId ? ['task_id', 'taskId', 'id'] : ['task_id', 'taskId']);
  return formatTaskDisplayKey({
    displayKey: getStringField(result, ['displayKey', 'display_key']),
    taskNumber: getNumberField(result, ['taskNumber', 'task_number']),
    subtaskNumber: getNumberField(result, ['subtaskNumber', 'subtask_number']),
  }, {
    displayKey: getStringField(args, ['displayKey', 'display_key']),
    taskNumber: getNumberField(args, ['taskNumber', 'task_number']),
    subtaskNumber: getNumberField(args, ['subtaskNumber', 'subtask_number']),
  }) || formatTaskDisplayKey({ displayKey: taskId });
}

const TASK_ACTION_LABELS: Record<string, string> = {
  get: '查看',
  list: '列表',
  create: '新建',
  update: '更新',
  delete: '删除',
  comment: '留言',
  comments: '查看讨论',
  assign: '指派',
  run_now: '立即执行',
  submit_verification: '提交验收',
  stop_execution: '停止执行',
  close: '关闭',
  cancel: '取消',
  bulk_cancel: '批量取消',
  reopen: '重新打开',
  archive: '归档',
  mark_failed: '标记失败',
  resume: '恢复',
  requeue: '重新入队',
  claim: '认领',
};

const AGENT_ACTION_LABELS: Record<string, string> = {
  list_templates: '查看模板',
  list: '查看团队',
  get: '查看成员',
  spawn: '组建成员',
  create: '新建成员',
  batch_create: '批量组建',
  reclaim: '回收成员',
  recycle: '回收成员',
  stop: '停止成员',
};

const formatNamedToolArguments = (
  toolKey: string,
  kind: ToolPresentationKind,
  parsed: Record<string, unknown>,
  output?: string,
): { summary: string; summaryFull: string } | null => {
  // 1) 浏览目录：list_dir / list_directory（参数名通常是 directory，而非 path）
  if (toolKey === 'list_dir' || toolKey === 'list_directory') {
    const dir = getStringField(parsed, [
      'directory',
      'path',
      'dir',
      'folder',
      'target',
    ]);
    const text = dir || '当前目录';
    return { summary: truncateMultiline(text), summaryFull: text };
  }

  // 2) 搜索内容 / 文件：组合关键词、搜索目录和文件过滤，避免只剩孤立词或哈希
  if (
    toolKey === 'search_grep' ||
    toolKey === 'grep_search' ||
    toolKey === 'file_search' ||
    toolKey === 'find_files' ||
    toolKey === 'find_by_name' ||
    kind === 'search'
  ) {
    const keyword = getStringField(parsed, [
      'query',
      'keyword',
      'keywords',
      'pattern',
    ]);
    const dir = getStringField(parsed, [
      'directory',
      'path',
      'dir',
      'root',
      'scope',
    ]);
    const includeRaw = getStringField(parsed, [
      'include',
      'glob',
      'file_pattern',
      'pattern',
    ]);
    const include = includeRaw && includeRaw !== keyword ? includeRaw : '';
    const parts: string[] = [];
    if (keyword) parts.push(`"${keyword}"`);
    if (dir) parts.push(`目录 ${dir}`);
    if (include) parts.push(`过滤 ${include}`);
    if (parts.length > 0) {
      const full = parts.join(' · ');
      return { summary: truncateMultiline(full), summaryFull: full };
    }
  }

  // 3) 管理单据：manage_tasks / task_*
  if (
    toolKey === 'manage_tasks' ||
    toolKey === 'task_get' ||
    toolKey === 'task_claim' ||
    toolKey === 'task_comment' ||
    toolKey === 'task_update' ||
    toolKey === 'task_list'
  ) {
    const inferredAction =
      toolKey === 'task_get'
        ? 'get'
        : toolKey === 'task_claim'
          ? 'claim'
          : toolKey === 'task_comment'
            ? 'comment'
            : toolKey === 'task_update'
              ? 'update'
              : toolKey === 'task_list'
                ? 'list'
                : '';
    const rawAction =
      getStringField(parsed, ['action', 'command']) || inferredAction;
    const actionLabel =
      TASK_ACTION_LABELS[rawAction.toLowerCase()] ?? rawAction;
    const reference = taskReference(parsed, output, true);
    const title = getStringField(parsed, ['title']);
    const status = getStringField(parsed, ['status', 'board_column']);
    const parts: string[] = [];
    if (actionLabel) parts.push(actionLabel);
    if (reference) parts.push(reference);
    if (title) parts.push(`「${truncateSingleLine(title, 48)}」`);
    else if (!reference && status) parts.push(`· ${status}`);
    if (parts.length > 0) {
      const full = parts.join(' ').replace(/\s+·\s+/g, ' · ');
      return { summary: truncateMultiline(full), summaryFull: full };
    }
  }

  // 4) 管理协作团队：manage_agents
  if (toolKey === 'manage_agents') {
    const rawAction = getStringField(parsed, ['action', 'command']);
    const actionLabel =
      AGENT_ACTION_LABELS[rawAction.toLowerCase()] ?? rawAction;
    const target = getStringField(parsed, ['name', 'role', 'agent_id', 'template_id']);
    const parts = [
      actionLabel,
      taskReference(parsed, output),
      target ? truncateSingleLine(target, 40) : '',
    ].filter(Boolean);
    if (parts.length > 0) {
      const full = parts.join(' · ');
      return { summary: truncateMultiline(full), summaryFull: full };
    }
  }

  // 5) 终端等待 / 读取 / 写入 / 停止：展示终端标识与等待时长/读取范围
  if (
    toolKey === 'terminal_wait' ||
    toolKey === 'terminal_read' ||
    toolKey === 'terminal_write' ||
    toolKey === 'terminal_stop' ||
    toolKey === 'terminal_kill' ||
    toolKey === 'terminal_close'
  ) {
    const terminalId = getStringField(parsed, [
      'terminal_id',
      'terminalId',
      'session_id',
      'sessionId',
      'id',
    ]);
    const waitSeconds = getNumberField(parsed, [
      'timeout_seconds',
      'timeoutSeconds',
      'wait_seconds',
      'seconds',
    ]);
    const waitMs = getNumberField(parsed, ['timeout_ms', 'timeoutMs', 'wait_ms']);
    const tailLines = getNumberField(parsed, ['tail_lines', 'max_lines', 'lines']);
    const input =
      toolKey === 'terminal_write'
        ? getStringField(parsed, ['input', 'text', 'data', 'command'])
        : '';
    const parts: string[] = [];
    if (terminalId) {
      const shortId =
        terminalId.length > 16 ? terminalId.slice(0, 12) : terminalId;
      parts.push(`终端 ${shortId}`);
    }
    if (typeof waitSeconds === 'number' && waitSeconds > 0) {
      parts.push(`等待 ${waitSeconds}s`);
    } else if (typeof waitMs === 'number' && waitMs > 0) {
      parts.push(
        waitMs >= 1000
          ? `等待 ${Math.round(waitMs / 100) / 10}s`
          : `等待 ${waitMs}ms`,
      );
    }
    if (typeof tailLines === 'number' && tailLines > 0) {
      parts.push(`最近 ${tailLines} 行`);
    }
    if (input) {
      parts.push(truncateSingleLine(input, 80));
    }
    if (parts.length > 0) {
      const full = parts.join(' · ');
      return { summary: truncateMultiline(full), summaryFull: full };
    }
  }

  // 6) 文件读写 / 修改：支持路径 + 可选行号范围
  if (
    toolKey === 'file_read' ||
    toolKey === 'read_file' ||
    toolKey === 'file_write' ||
    toolKey === 'write_file' ||
    toolKey === 'file_patch' ||
    toolKey === 'apply_patch' ||
    toolKey === 'edit_file' ||
    kind === 'read' ||
    kind === 'diff'
  ) {
    const filePath = getStringField(parsed, [
      'path',
      'file',
      'filePath',
      'filename',
      'target_file',
      'Path',
    ]);
    if (filePath) {
      const startLine = getNumberField(parsed, ['start_line', 'startLine', 'StartLine']);
      const endLine = getNumberField(parsed, ['end_line', 'endLine', 'EndLine']);
      const range =
        typeof startLine === 'number' && typeof endLine === 'number'
          ? `:L${startLine}-L${endLine}`
          : typeof startLine === 'number'
            ? `:L${startLine}`
            : '';
      const full = `${filePath}${range}`;
      return { summary: truncateMultiline(full), summaryFull: full };
    }
  }

  // 7) 协作消息：hub_send_message / send_message
  if (toolKey === 'hub_send_message' || toolKey === 'send_message') {
    const to = getStringField(parsed, ['to', 'recipient']);
    const text = getStringField(parsed, ['text', 'content', 'message']);
    const parts = [
      to ? `发给 ${truncateSingleLine(to, 32)}` : '',
      text ? truncateSingleLine(text, 80) : '',
    ].filter(Boolean);
    if (parts.length > 0) {
      const full = parts.join(' · ');
      return { summary: truncateMultiline(full), summaryFull: full };
    }
  }

  return null;
};

/**
 * presentation.kind → 优先提取的参数字段名（G1/G2 服务端表对齐；缺失回落 generic）。
 * kind 词表见 services/platform/api.ts ToolPresentationKind（八类 intent）。
 */
const PRESENTATION_ARGUMENT_FIELDS: Partial<
  Record<ToolPresentationKind, string[]>
> = {
  terminal: ['command', 'cmd', 'script', 'shell'],
  search: ['query', 'pattern', 'keyword', 'keywords', 'directory', 'path'],
  read: ['path', 'file', 'filePath', 'filename', 'directory', 'dir'],
  diff: ['path', 'file', 'filePath'],
  web: ['url', 'uri', 'link', 'target'],
  delegation: ['task', 'prompt', 'instruction', 'message'],
  job: ['task', 'command', 'cmd', 'script'],
  generic: [
    'task',
    'prompt',
    'instruction',
    'message',
    'path',
    'directory',
    'file',
    'filePath',
    'url',
    'query',
    'action',
    'title',
    'name',
  ],
};

/** presentation.kind → 工具名覆盖（无覆盖时用 node.name）。 */
const PRESENTATION_LABELS: Partial<Record<ToolPresentationKind, string>> = {
  delegation: '委派子智能体',
  web: '访问网页',
  search: '搜索',
  terminal: '终端',
  read: '读取文件',
  diff: '代码变更',
  job: '任务',
};

/**
 * presentation.kind → 展开体代码块语言标签（WorkBuddy 规格 S1 / 批注 2）。
 * 由前端 kind 词表静态映射，不依赖后端 meta.language；无匹配回落 text。
 */
export const presentationLanguage = (
  kind: ToolPresentationKind | undefined | null,
): string => {
  switch (kind) {
    case 'terminal':
    case 'job':
      return 'bash';
    case 'diff':
      return 'diff';
    case 'search':
      return 'json';
    default:
      return 'text';
  }
};

/** 展开体底部结果态文案（WorkBuddy 规格 S1 / 批注 2：成功 ✓ / 失败 ✕）。 */
const RESULT_COPY: Record<Exclude<ToolCallRowStatus, 'running'>, string> = {
  done: '✓ 运行成功',
  error: '✕ 运行失败',
};

/**
 * 参数摘要（简化 presenter，对齐 D5 5.3；与 processPreview.formatActivityInput 同规则但省略前缀标签）：
 * 按 presentation.kind 优先取对应字段原文；无法结构化时安全截断原文。
 * 摘要绝不把原始 JSON 字段名带进默认面板。
 * I-10：主参数（task/command/query）走 truncateMultiline —— 保留换行、有界截断；
 * 非结构化原文回退仍走单行压缩（不把任意原始 JSON 整段放进摘要）。
 */
const isLowValueSingleLineOutput = (line: string): boolean => {
  const trimmed = line.trim();
  if (!trimmed) return true;
  if (
    (trimmed.startsWith('{') && trimmed.endsWith('}')) ||
    (trimmed.startsWith('[') && trimmed.endsWith(']'))
  ) {
    return true;
  }
  if (/^\[meter\]/i.test(trimmed)) return true;
  if (/^(?:ok|true|false|done|success|null|undefined)$/i.test(trimmed)) {
    return true;
  }
  return false;
};

const summarizeArguments = (
  node: ToolNode,
  fallback: string,
): { summary: string; summaryFull: string } => {
  const parsed = tryParseObject(node.arguments);
  const lowerName = (node.name ?? '').toLowerCase();
  const toolKey = normalizeToolKey(node.name);
  const kind = node.presentation?.kind ?? 'generic';

  if (parsed) {
    const named = formatNamedToolArguments(toolKey, kind, parsed, node.output);
    if (named) return named;
  }

  const preferredFields = PRESENTATION_ARGUMENT_FIELDS[kind] ?? [];
  const effectiveFields =
    preferredFields.length > 0
      ? preferredFields
      : (PRESENTATION_ARGUMENT_FIELDS.generic ?? []);

  const task = getStringField(parsed, effectiveFields);
  if (task) {
    return { summary: truncateMultiline(task), summaryFull: task };
  }
  const command = getStringField(parsed, [
    'command',
    'cmd',
    'script',
    'shell',
  ]);
  if (
    command ||
    lowerName.includes('shell') ||
    lowerName.includes('terminal')
  ) {
    const raw =
      command ||
      sanitizeProcessText(node.arguments, { compact: false, maxLength: 260 });
    return { summary: truncateMultiline(raw), summaryFull: raw };
  }
  const query = getStringField(parsed, [
    'query',
    'pattern',
    'keyword',
    'keywords',
    'directory',
    'path',
  ]);
  if (query) {
    return { summary: truncateMultiline(query), summaryFull: query };
  }
  const safe = sanitizeProcessText(node.arguments, { compact: false });
  if (parsed) {
    return { summary: '参数已记录', summaryFull: '' };
  }
  return { summary: truncateSingleLine(safe) || fallback, summaryFull: safe };
};

const buildSummary = (
  node: ToolNode,
  status: ToolCallRowStatus,
): { summary: string; summaryFull: string } => {
  if (status === 'running') {
    return summarizeArguments(node, '执行中');
  }
  if (status === 'error') {
    const raw = node.error || node.output;
    const err = summarizeError(firstNonEmptyLine(raw) || raw);
    return {
      summary: err.summary || '执行失败',
      summaryFull: sanitizeProcessText(raw, { compact: false }),
    };
  }
  const output = sanitizeProcessText(node.output, { compact: false });
  const outputLines = output
    ? output.split(/\r?\n/).filter((line) => line.trim().length > 0)
    : [];
  // 单行输出：仅当输出本身具有人类可读语义时采用；
  // 禁止 {"status":"ok"} / [meter] 这类无意义单行返回覆盖原本清晰的入参摘要；
  // 多行输出：首行不进默认面板（对齐既有 tail-preview UX 与 D5 presenter），回退参数摘要。
  if (
    outputLines.length === 1 &&
    !isLowValueSingleLineOutput(outputLines[0])
  ) {
    return { summary: truncateSingleLine(outputLines[0]), summaryFull: output };
  }
  return summarizeArguments(node, '已完成');
};

/** 超长输出 preview 阈值（验收 4：超长默认 DOM 仅 preview，禁全量挂历史消息 DOM）。 */
const OUT_PREVIEW_THRESHOLD = 2000;
const OUT_PREVIEW_HEAD = 400;
const OUT_PREVIEW_TAIL = 400;

/** 截断为「头 + 省略标记 + 尾」预览（保留可读头尾，中间省略）。 */
const buildPreview = (text: string): string => {
  if (text.length <= OUT_PREVIEW_THRESHOLD) return text;
  const head = text.slice(0, OUT_PREVIEW_HEAD);
  const tail = text.slice(
    Math.max(OUT_PREVIEW_HEAD, text.length - OUT_PREVIEW_TAIL),
  );
  return `${head}\n…（输出过长，已折叠）\n${tail}`;
};

interface OutBody {
  full: string;
  firstLine: string;
  rest: string;
  /** 超长时的头尾预览；未超长时 == full。 */
  preview: string;
  /** 是否超过阈值（决定默认渲染 preview 而非 full）。 */
  isLong: boolean;
}

/** OUT 卡内容：output / error / exit code / duration；error 时拆出首行（红） */
const buildOutBody = (node: ToolNode, status: ToolCallRowStatus): OutBody => {
  const rawOutput = sanitizeProcessText(node.output, { compact: false });
  const rawError = sanitizeProcessText(node.error, { compact: false });
  const parts: string[] = [];
  if (rawOutput) parts.push(rawOutput);
  if (rawError && rawError !== rawOutput) parts.push(rawError);
  const exitCode = node.exitCode;
  if (typeof exitCode === 'number') parts.push(`exit code: ${exitCode}`);
  if (typeof node.durationMs === 'number' && node.durationMs >= 0) {
    parts.push(`duration: ${node.durationMs}ms`);
  }
  const full = parts.join('\n\n');
  const isLong = full.length > OUT_PREVIEW_THRESHOLD;
  const preview = isLong ? buildPreview(full) : full;
  if (status !== 'error') return { full, firstLine: '', rest: '', preview, isLong };
  const lines = full.split(/\r?\n/);
  const firstIdx = lines.findIndex((line) => line.trim().length > 0);
  if (firstIdx === -1) return { full, firstLine: '', rest: '', preview, isLong };
  const firstLine = lines[firstIdx];
  const rest = lines
    .slice(firstIdx + 1)
    .join('\n')
    .trim();
  return { full, firstLine, rest, preview, isLong };
};

export interface ToolCallRowProps {
  /** 单个工具节点（投影器已配对 + 建树后的 ToolNode）。 */
  node: ToolNode;
  /** 受控展开（TurnContentStream 注册表）；未传时内部自管。 */
  expanded?: boolean;
  onExpandedChange?: (expanded: boolean) => void;
}

/** 单个工具调用行：单行摘要 + 整行展开（IN/OUT 卡 + presentation renderer 分派）。 */
export const ToolCallRow: React.FC<ToolCallRowProps> = ({
  node,
  expanded,
  onExpandedChange,
}) => {
  const { styles, cx } = useToolCallStyles();
  const { styles: flowStyles, cx: flowCx } = useExecutionFlowStyles();
  const [showFullOut, setShowFullOut] = useState(false);
  const status = mapToolStateToRowStatus(node.state);

  const dotState: 'ongoing' | 'error' | 'done' =
    status === 'running' ? 'ongoing' : status === 'error' ? 'error' : 'done';
  // CU-10：卡片挂载必须走 resolveRenderer 分派路径（按 presentation.kind，
  // 禁止按 toolName 分支；未注册七类暂回落 Generic，分派保持活跃）。
  const presentationKind = getPresentationKind(node.presentation);
  const PresentationCard = resolveRenderer(presentationKind);
  const kind = node.presentation?.kind;
  const name =
    (kind ? PRESENTATION_LABELS[kind] : undefined) ||
    toolDisplayName(sanitizeProcessText(node.name, { maxLength: 60 }), '工具调用');
  const { summary, summaryFull } = buildSummary(node, status);
  // 错误态摘要经由 plainText 翻译为可读提示并拦截内部错误码/堆栈；
  // 正常态的参数/路径/搜索词摘要常含下划线（如 12_features、code_map.md），不得被错误码正则误杀。
  const visibleSummary =
    status === 'error'
      ? plainText(summary, '执行失败，请展开查看详情。')
      : summary || '展开查看详情';
  const summaryTooltip =
    status === 'error' ? plainText(summaryFull, '') : summaryFull;
  // S1b（批注 1）：折叠行尾部 diff 摘要（编辑 <path> +N −N）。数据通路与展开体
  // DiffRenderer 完全同源：meta.patch/diff/content ?? payloadText(output ?? arguments)；
  // 解析复用 parseDiffLines/extractFilePath，折叠/展开共享同一 node 数据，不新增请求。
  const diffSummary = (() => {
    if (kind !== 'diff' || !node.presentation) return null;
    const text =
      readMetaString(node.presentation.meta, ['patch', 'diff', 'content']) ??
      payloadText(node.output ?? node.arguments);
    if (!text.trim()) return null;
    const lines = parseDiffLines(text);
    if (!lines) return null;
    return {
      path: extractFilePath(lines, node.presentation.meta),
      adds: lines.filter((line) => line.kind === 'add').length,
      dels: lines.filter((line) => line.kind === 'del').length,
    };
  })();
  const inText = sanitizeProcessText(node.arguments, { compact: false });
  const outBody = buildOutBody(node, status);
  const showOut = outBody.full.length > 0;
  // 完成态计量（§3.3）：耗时 + 非零 exit code 上折叠行尾部（caption 灰 tabular-nums，
  // error 时 exit code 染红）；running 无 durationMs 自然不渲染，不伪造。
  const durationText = status === 'running' ? null : formatDurationMs(node.durationMs);
  const exitCodeText =
    status === 'error' &&
    typeof node.exitCode === 'number' &&
    node.exitCode !== 0
      ? `exit ${node.exitCode}`
      : null;

  return (
    <ExecutionDisclosureRow
      leading={<StateDot state={dotState} size={10} />}
      testId="toolcall-row"
      // 无障碍（2026-08-24 验收 6）：StateDot 是装饰性 aria-hidden，状态
      // 语义必须进可达名称，不能只靠颜色区分。
      ariaLabel={`${name} 工具调用（${
        status === 'running' ? '执行中' : status === 'error' ? '失败' : '成功'
      }）`}
      className={cx(status === 'running' && styles.rowRunning)}
      expanded={expanded}
      onExpandedChange={onExpandedChange}
      dataAttrs={{
        'data-status': status,
        'data-toolname': name,
      }}
      expandedContent={
        inText || showOut || node.presentation ? (
          <div className={styles.expanded} data-testid="toolcall-expanded">
            {node.presentation && (
              <div
                className={styles.card}
                data-testid="toolcall-presentation-card"
                tabIndex={0}
              >
                {/* S1（批注 2）：代码块顶部语言标签条，sticky 吸附卡顶 */}
                <div className={styles.langBar} data-testid="toolcall-lang">
                  <span className={styles.langTag}>
                    {presentationLanguage(kind)}
                  </span>
                </div>
                <PresentationCard
                  meta={node.presentation.meta}
                  payload={node.output ?? node.arguments}
                />
              </div>
            )}
            {inText && (
              <div
                className={styles.docCard}
                data-testid="toolcall-in"
                tabIndex={0}
              >
                <div
                  className={styles.docLabel}
                  data-testid="toolcall-in-label"
                >
                  IN
                </div>
                <pre className={styles.docPre}>{inText}</pre>
              </div>
            )}
            {showOut && (
              <div
                className={styles.docCard}
                data-testid="toolcall-out"
                tabIndex={0}
              >
                <div
                  className={cx(
                    styles.docLabel,
                    status === 'error' && styles.cardLabelError,
                  )}
                  data-testid="toolcall-out-label"
                >
                  OUT
                </div>
                <pre className={styles.docPre}>
                  {status === 'error' && outBody.firstLine ? (
                    <>
                      <span
                        className={styles.errorText}
                        data-testid="toolcall-out-error-line"
                      >
                        {outBody.firstLine}
                      </span>
                      {(() => {
                        const rest = outBody.isLong && !showFullOut
                          ? buildPreview(outBody.rest)
                          : outBody.rest;
                        return rest ? `\n${rest}` : '';
                      })()}
                    </>
                  ) : outBody.isLong && !showFullOut ? (
                    outBody.preview
                  ) : (
                    outBody.full
                  )}
                </pre>
                {outBody.isLong && !showFullOut && (
                  <button
                    type="button"
                    className={styles.outExpand}
                    onClick={() => setShowFullOut(true)}
                    data-testid="toolcall-out-expand"
                  >
                    查看完整输出
                  </button>
                )}
              </div>
            )}
            {/* S1（批注 2）：展开体底部结果态行；running 尚无结果不渲染 */}
            {status !== 'running' && (
              <div
                className={cx(
                  styles.resultRow,
                  status === 'error' && styles.resultRowError,
                )}
                data-testid="toolcall-result"
              >
                {RESULT_COPY[status]}
              </div>
            )}
          </div>
        ) : undefined
      }
    >
      {/* I-10 §7.8：title 叠加 titleWrap —— 长工具名自然折行，不再 nowrap 挤压摘要 */}
      <span
        className={cx(styles.title, styles.titleWrap)}
        data-testid="toolcall-title"
      >
        {name}
      </span>
      <span className={styles.dotGrid} aria-hidden="true">
        <span className={styles.dot} />
        <span className={styles.dot} />
        <span className={styles.dot} />
        <span className={styles.dot} />
      </span>
      {/* I-10 §7.8：主参数摘要走 summaryMulti（pre-wrap/anywhere/break-word），替代单行 ellipsis */}
      <span
        className={cx(
          styles.summaryMulti,
          status === 'error' && styles.summaryError,
        )}
        data-testid="toolcall-summary"
        title={summaryTooltip || undefined}
      >
        {visibleSummary}
      </span>
      {diffSummary && (
        <span
          className={styles.diffSummary}
          data-testid="toolcall-diff-summary"
          title={diffSummary.path || undefined}
        >
          <span className={styles.diffAction}>编辑</span>
          {diffSummary.path ? (
            <span className={styles.diffPath}>{diffSummary.path}</span>
          ) : null}
          <span className={styles.diffAdds} data-testid="toolcall-diff-adds">
            +{diffSummary.adds}
          </span>
          <span className={styles.diffDels} data-testid="toolcall-diff-dels">
            −{diffSummary.dels}
          </span>
        </span>
      )}
      {(durationText || exitCodeText) && (
        <span
          className={flowCx(
            flowStyles.duration,
            exitCodeText !== null && flowStyles.durationError,
          )}
          data-testid="toolcall-duration"
        >
          {[durationText, exitCodeText].filter(Boolean).join(' · ')}
        </span>
      )}
    </ExecutionDisclosureRow>
  );
};
