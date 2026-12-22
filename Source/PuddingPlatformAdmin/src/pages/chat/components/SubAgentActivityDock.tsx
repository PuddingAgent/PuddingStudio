import { errorContent } from '@/components/RecoveryMessage';
import { plainText, systemLabel } from '@/taskPresentation';
// ── SubAgentActivityDock：子代理内部过程唯一承载（CU-09 边界契约）──────────
// 边界（split-plan CU-09 §10 场景 9）：
//  - 子代理内部过程（reasoning / tool / 完整结果）只在此浮坞 rail + 检查器
//    Drawer 呈现；主消息区只显示 DelegationRow 委派摘要（CU-09），不复制
//    subagent 内部过程，不渲染进主消息流。
//  - 主消息侧任何 subagent 轨迹渲染均视为越界（由父级验收 grep 把关）。
//  - 本组件不做 Store 突变；仅通过回调上报检查器开关与选中 runId。
import {
  ArrowLeftOutlined,
  CheckCircleOutlined,
  ClockCircleOutlined,
  CloseCircleOutlined,
  CopyOutlined,
  DatabaseOutlined,
  ExclamationCircleOutlined,
  LineChartOutlined,
  LoadingOutlined,
  MinusCircleOutlined,
  RightOutlined,
  RobotOutlined,
  SyncOutlined,
  ToolOutlined,
} from '@ant-design/icons';
import {
  Button,
  Drawer,
  Empty,
  Grid,
  message,
  Popover,
  Space,
  Tag,
  Timeline,
  Tooltip,
  Typography,
} from 'antd';
import { createStyles } from 'antd-style';
import React, {
  useCallback,
  useEffect,
  useMemo,
  useRef,
  useState,
} from 'react';
import {
  getSubAgentRunDetail,
  getSubAgentRunEvents,
  getSubAgentRunOutput,
  type SubAgentArchiveDegradedInfo,
} from '@/services/platform/api';
import {
  projectSubAgentActivity,
  type SubAgentConversationEvent,
} from '../reducer/subAgentReducer';
import type {
  SubAgentActivity,
  SubAgentCard,
  SubAgentCardMap,
  SubAgentCardStatus,
} from '../types';
import { stringToColor } from '../utils/chatStateUtils';

const { Paragraph, Text } = Typography;

interface SubAgentActivityDockProps {
  sessionId?: string | null;
  subAgentCards?: SubAgentCardMap;
  inspectorOpen: boolean;
  onInspectorOpenChange: (open: boolean) => void;
  selectedRunId?: string | null;
  onSelectedRunIdChange: (runId: string | null) => void;
  /**
   * 父会话 canonical 事件通道的重连计数（来自 useSessionEventConnection）。
   * 用于把「运行事实尚未同步」与「通道正在重连」区分开，而不是把未知显示成 0。
   */
  reconnectCount?: number;
}

type InspectorFilter = 'active' | 'recent' | 'errors' | 'all';
type RunOutputLoadStatus = 'idle' | 'loading' | 'loaded' | 'error';

interface RunOutputState {
  runId?: string;
  status: RunOutputLoadStatus;
  output?: string;
  error?: string;
}

interface RunArchiveState {
  runId?: string;
  status: RunOutputLoadStatus;
  activities?: SubAgentActivity[];
  totalRounds?: number;
  totalToolCalls?: number;
  totalDurationMs?: number;
  degraded?: SubAgentArchiveDegradedInfo | null;
  error?: string;
}

const SUCCESS_LINGER_MS = 12_000;
const ERROR_LINGER_MS = 30_000;
const DOCK_VISIBLE_LIMIT = 4;
const RECENT_WINDOW_MS = 7 * 24 * 60 * 60 * 1000;
/**
 * 占位运行（只有会话状态端点物化、事件尚未送达）超过这个时长仍无事件时，
 * 明确提示「同步未就绪」，而不是继续把未知渲染成 0（2026-10-06 诊断）。
 */
const SUBAGENT_SYNC_STALL_MS = 20_000;
/**
 * 超过这个时长仍未结束的运行，提示「仍在运行」。
 * 24h 是平台硬 deadline，不是工作进度，所以用固定时长提醒而不是百分比。
 */
const LONG_RUNNING_NOTICE_MS = 30 * 60 * 1000;
/** 事件未送达时任何计数指标都是**未知**，不得用 0 冒充测量值。 */
const UNKNOWN_METRIC = '—';
/** 该运行视图是否只是「存在性占位」，过程与用量都还没被事件证实。 */
const isEventSyncPending = (run: SubAgentCard): boolean =>
  run.eventSync === 'awaiting';

const activeStatuses = new Set<SubAgentCardStatus>(['spawning', 'running']);
const errorStatuses = new Set<SubAgentCardStatus>([
  'budget_exhausted',
  'failed',
  'cancelled',
  'timed_out',
  'interrupted',
]);
const terminalStatuses = new Set<SubAgentCardStatus>([
  'completed',
  ...errorStatuses,
]);

const statusConfig: Record<
  SubAgentCardStatus,
  { color: string; label: string; icon: React.ReactNode }
> = {
  spawning: {
    color: '#d89614',
    label: '创建中',
    icon: <LoadingOutlined spin />,
  },
  running: {
    color: '#5f8f63',
    label: '运行中',
    icon: <LoadingOutlined spin />,
  },
  completed: {
    color: '#4f7f62',
    label: '已完成',
    icon: <CheckCircleOutlined />,
  },
  budget_exhausted: {
    color: '#c47f31',
    label: '预算已用尽',
    icon: <ClockCircleOutlined />,
  },
  failed: { color: '#c64f52', label: '失败', icon: <CloseCircleOutlined /> },
  cancelled: {
    color: '#7d7d7d',
    label: '已取消',
    icon: <CloseCircleOutlined />,
  },
  timed_out: {
    color: '#c47f31',
    label: '已超时',
    icon: <ClockCircleOutlined />,
  },
  interrupted: {
    color: '#7b61a8',
    label: '已中断',
    icon: <CloseCircleOutlined />,
  },
};

const phaseLabel: Record<string, string> = {
  created: '已登记',
  starting: '启动运行时',
  context: '装配上下文',
  round: '处理轮次',
  llm: '调用模型',
  tool: '执行工具',
  completed: '运行结束',
};

const useStyles = createStyles(() => ({
  host: {
    position: 'absolute' as const,
    top: 12,
    right: 12,
    width: 40,
    minHeight: 0,
    zIndex: 20,
    pointerEvents: 'none' as const,
    '@media (max-width: 1023px)': {
      top: 10,
      right: 8,
      width: 40,
    },
    '@media (max-width: 575px)': {
      right: 10,
    },
  },
  rail: {
    display: 'flex',
    flexDirection: 'column' as const,
    alignItems: 'center',
    gap: 8,
    pointerEvents: 'auto' as const,
  },
  railHidden: {
    display: 'none',
  },
  item: {
    position: 'relative' as const,
    width: 36,
    height: 36,
    padding: 0,
    display: 'inline-flex',
    alignItems: 'center',
    justifyContent: 'center',
    border: '1px solid var(--pudding-chat-border)',
    borderRadius: 11,
    background: 'var(--pudding-chat-surface)',
    color: 'var(--pudding-chat-text)',
    boxShadow: '0 6px 18px rgba(62, 43, 29, 0.14)',
    backdropFilter: 'blur(10px)',
    cursor: 'pointer',
    transition: 'transform 140ms ease, border-color 140ms ease',
    '&:hover': {
      transform: 'translateY(-1px)',
      borderColor: 'var(--pudding-chat-accent)',
    },
    '&:focus-visible': {
      outline: '2px solid var(--pudding-chat-accent)',
      outlineOffset: 2,
    },
  },
  itemRunning: {
    boxShadow: '0 0 0 3px color-mix(in srgb, #5f8f63 14%, transparent)',
  },
  itemLabel: {
    maxWidth: 28,
    overflow: 'hidden',
    whiteSpace: 'nowrap' as const,
    textOverflow: 'ellipsis',
    fontSize: 10,
    fontWeight: 700,
    textTransform: 'uppercase' as const,
  },
  statusDot: {
    position: 'absolute' as const,
    right: -2,
    bottom: -2,
    width: 9,
    height: 9,
    border: '2px solid var(--pudding-chat-surface)',
    borderRadius: '50%',
  },
  // ── 身份区（名字 + 短 ID + 头像）：浮坞弹窗与检查器头部共用一套样式 ──
  // 用户要求「名字与短 ID 必须同屏」，因此它们是同一行的兄弟节点，
  // 不靠折叠/悬停/滚动才出现。
  identity: {
    display: 'flex',
    alignItems: 'center',
    gap: 8,
    minWidth: 0,
  },
  identityCopy: {
    display: 'flex',
    flexDirection: 'column' as const,
    minWidth: 0,
    flex: 1,
    gap: 2,
  },
  identityName: {
    overflow: 'hidden',
    whiteSpace: 'nowrap' as const,
    textOverflow: 'ellipsis',
    fontSize: 13,
    fontWeight: 650,
    lineHeight: '18px',
  },
  avatarChip: {
    display: 'inline-flex',
    alignItems: 'center',
    justifyContent: 'center',
    flex: '0 0 auto',
    width: 28,
    height: 28,
    borderRadius: 9,
    fontSize: 13,
    fontWeight: 700,
    color: '#fff',
    lineHeight: 1,
  },
  shortId: {
    fontSize: 10,
    lineHeight: '14px',
    color: 'var(--pudding-chat-text-subtle)',
  },
  responsibility: {
    marginTop: 8,
    fontSize: 12,
    lineHeight: '18px',
    color: 'var(--pudding-chat-text)',
  },
  previewActivity: {
    padding: '8px 10px',
    borderRadius: 8,
    background: 'var(--pudding-chat-surface-muted)',
    fontSize: 12,
    color: 'var(--pudding-chat-text)',
  },
  preview: {
    boxSizing: 'border-box',
    width: 'min(340px, 100vw - 24px)',
    padding: '16px 17px 10px',
    border: '1px solid var(--pudding-chat-border)',
    borderRadius: 15,
    background: 'var(--pudding-chat-surface)',
    boxShadow: 'var(--pudding-chat-shadow)',
    color: 'var(--pudding-chat-text)',
    fontSize: 12,
    lineHeight: '19px',
    fontVariantNumeric: 'tabular-nums',
    '@media (max-width: 575px)': { padding: '14px 13px 9px' },
    '&:hover, &:focus-within': {
      borderColor:
        'color-mix(in srgb, var(--tone) 40%, var(--pudding-chat-border))',
    },
    '& button': {
      display: 'inline-flex',
      alignItems: 'center',
      gap: 4,
      flex: 'none',
      cursor: 'pointer',
      font: 'inherit',
      color: 'var(--pudding-chat-text-subtle)',
      border: 0,
      borderRadius: 6,
      padding: 0,
      background: 'transparent',
      whiteSpace: 'nowrap',
    },
    '& button:hover': {
      color: 'var(--pudding-chat-accent)',
      background: 'var(--pudding-chat-surface-muted)',
    },
    '& button:focus-visible': {
      outline: '2px solid var(--pudding-chat-accent)',
      outlineOffset: 2,
    },
    '& header': { gap: 10, marginBottom: 14 },
    '& header button': {
      width: 'fit-content',
      fontFamily: 'Consolas, ui-monospace, monospace',
    },
    '& footer': {
      display: 'flex',
      alignItems: 'center',
      gap: 6,
      borderTop: '1px solid var(--pudding-chat-border)',
      paddingTop: 8,
      color: 'var(--pudding-chat-text-subtle)',
    },
    '& footer button': { minHeight: 27, padding: '0 4px' },
    '& footer button:last-child': {
      color: 'var(--pudding-chat-accent)',
      fontWeight: 600,
      gap: 2,
    },
    '& footer button:not(:last-child):hover': {
      color: 'var(--pudding-chat-danger)',
    },
  },
  previewStatus: {
    display: 'inline-flex',
    alignItems: 'center',
    gap: 6,
    color: 'var(--tone)',
    whiteSpace: 'nowrap',
    fontWeight: 600,
    '& .anticon': { fontSize: 15 },
  },
  previewDot: {
    width: 7,
    height: 7,
    borderRadius: '50%',
    background: 'currentColor',
    marginRight: 3,
    '@media (prefers-reduced-motion: no-preference)': {
      animation: 'subAgentPulse 2s ease-out infinite',
    },
  },
  '@keyframes subAgentPulse': {
    from: {
      boxShadow: '0 0 0 1px color-mix(in srgb, currentColor 26%, transparent)',
    },
    to: { boxShadow: '0 0 0 6px transparent' },
  },
  previewTask: {
    display: '-webkit-box',
    WebkitLineClamp: 2,
    WebkitBoxOrient: 'vertical',
    overflowWrap: 'anywhere',
    overflow: 'hidden',
    margin: '0 0 5px',
    fontSize: 14,
    lineHeight: '22px',
  },
  previewLine: {
    display: 'flex',
    gap: 6,
    alignItems: 'center',
    margin: '0 0 14px',
    color: 'var(--pudding-chat-text-subtle)',
    '& .anticon': { fontSize: 14, color: 'var(--tone)' },
    '& time': { whiteSpace: 'nowrap' },
  },
  previewCut: {
    flex: 1,
    minWidth: 0,
    overflow: 'hidden',
    whiteSpace: 'nowrap',
    textOverflow: 'ellipsis',
  },
  previewMeta: {
    display: 'flex',
    flexWrap: 'wrap',
    gap: '4px 12px',
    marginBottom: 12,
    color: 'var(--pudding-chat-text-muted)',
    '& > span': {
      display: 'inline-flex',
      alignItems: 'center',
      gap: 5,
      overflowWrap: 'anywhere',
    },
    '& .anticon': { fontSize: 14, color: 'var(--pudding-chat-text-subtle)' },
  },
  drawerBody: {
    display: 'flex',
    flexDirection: 'column' as const,
    minHeight: 0,
    height: '100%',
    minWidth: 0,
    overflow: 'hidden',
  },
  detailLayout: {
    display: 'grid',
    gridTemplateRows: 'minmax(0, 1fr) clamp(240px, 36vh, 380px)',
    minHeight: 0,
    height: '100%',
    minWidth: 0,
    overflow: 'hidden',
  },
  detailScroll: {
    minHeight: 0,
    minWidth: 0,
    paddingRight: 4,
    overflowY: 'auto' as const,
    overflowX: 'hidden' as const,
  },
  filterBar: {
    display: 'flex',
    gap: 6,
    flexWrap: 'wrap' as const,
    marginBottom: 12,
  },
  runList: {
    display: 'flex',
    flexDirection: 'column' as const,
    gap: 8,
  },
  runRow: {
    width: '100%',
    padding: '10px 12px',
    display: 'flex',
    alignItems: 'flex-start',
    gap: 10,
    border: '1px solid var(--pudding-chat-border)',
    borderRadius: 10,
    background: 'var(--pudding-chat-surface)',
    color: 'var(--pudding-chat-text)',
    textAlign: 'left' as const,
    cursor: 'pointer',
    '&:hover': {
      borderColor: 'var(--pudding-chat-accent)',
      background:
        'color-mix(in srgb, var(--pudding-chat-accent-soft) 34%, var(--pudding-chat-surface))',
    },
  },
  runRowCopy: {
    minWidth: 0,
    flex: 1,
  },
  runRowTitle: {
    display: 'flex',
    alignItems: 'center',
    gap: 6,
    fontSize: 12,
    fontWeight: 650,
  },
  runRowTask: {
    marginTop: 3,
    overflow: 'hidden',
    whiteSpace: 'nowrap' as const,
    textOverflow: 'ellipsis',
    fontSize: 11,
    color: 'var(--pudding-chat-text-subtle)',
  },
  detailHeader: {
    display: 'flex',
    alignItems: 'center',
    gap: 8,
    marginBottom: 12,
  },
  detailHero: {
    padding: 14,
    border: '1px solid var(--pudding-chat-border)',
    borderRadius: 12,
    background:
      'color-mix(in srgb, var(--pudding-chat-surface-muted) 60%, transparent)',
  },
  metricGrid: {
    display: 'grid',
    gridTemplateColumns: 'repeat(2, minmax(0, 1fr))',
    gap: '8px 12px',
    marginTop: 12,
    fontSize: 12,
    color: 'var(--pudding-chat-text-subtle)',
  },
  identifierGrid: {
    display: 'grid',
    gridTemplateColumns: 'minmax(0, 1fr)',
    gap: 6,
    marginTop: 12,
    paddingTop: 10,
    borderTop: '1px solid var(--pudding-chat-border)',
  },
  elapsedLine: {
    marginTop: 10,
    fontSize: 12,
    color: 'var(--pudding-chat-text-subtle)',
  },
  /** 接近或超过运行硬 deadline 时的告警色（原 Progress 的 status='exception'）。 */
  elapsedException: {
    color: 'var(--ant-color-error)',
  },
  identifierRow: {
    display: 'flex',
    alignItems: 'center',
    gap: 8,
    minWidth: 0,
    fontSize: 11,
  },
  identifierValue: {
    minWidth: 0,
    overflow: 'hidden',
    textOverflow: 'ellipsis',
    whiteSpace: 'nowrap' as const,
  },
  sectionTitle: {
    margin: '16px 0 10px',
    fontSize: 12,
    fontWeight: 700,
    color: 'var(--pudding-chat-text)',
  },
  error: {
    marginTop: 10,
    padding: '8px 10px',
    borderRadius: 8,
    background: 'color-mix(in srgb, #c64f52 9%, transparent)',
    color: 'var(--ant-color-error)',
    whiteSpace: 'pre-wrap' as const,
    fontSize: 12,
  },
  output: {
    flex: 1,
    minHeight: 0,
    minWidth: 0,
    overflowY: 'auto' as const,
    overflowX: 'hidden' as const,
    padding: '10px 12px',
    borderRadius: 8,
    background: 'var(--pudding-chat-surface-muted)',
    whiteSpace: 'pre-wrap' as const,
    wordBreak: 'break-word' as const,
    overflowWrap: 'anywhere' as const,
    fontSize: 12,
    lineHeight: 1.6,
  },
  resultPanel: {
    display: 'flex',
    flexDirection: 'column' as const,
    minHeight: 0,
    minWidth: 0,
    marginTop: 12,
    paddingTop: 12,
    borderTop: '1px solid var(--pudding-chat-border)',
    overflow: 'hidden',
  },
  resultHeader: {
    display: 'flex',
    alignItems: 'center',
    justifyContent: 'space-between',
    gap: 8,
    minWidth: 0,
    marginBottom: 10,
  },
  resultTitle: {
    minWidth: 0,
    fontSize: 12,
    fontWeight: 700,
    color: 'var(--pudding-chat-text)',
  },
  resultHint: {
    padding: '12px',
    borderRadius: 8,
    background: 'var(--pudding-chat-surface-muted)',
    color: 'var(--pudding-chat-text-subtle)',
    fontSize: 12,
    lineHeight: 1.6,
  },
  activityMeta: {
    display: 'flex',
    gap: 8,
    flexWrap: 'wrap' as const,
    marginTop: 2,
    fontSize: 10,
    color: 'var(--pudding-chat-text-subtle)',
  },
  activityDetail: {
    marginTop: 7,
    border: '1px solid var(--pudding-chat-border)',
    borderRadius: 8,
    background: 'var(--pudding-chat-surface-muted)',
    overflow: 'hidden',
  },
  activityDetailSummary: {
    padding: '6px 9px',
    cursor: 'pointer',
    fontSize: 11,
    fontWeight: 600,
    color: 'var(--pudding-chat-text)',
  },
  activityDetailContent: {
    maxHeight: 220,
    margin: 0,
    padding: '8px 10px',
    overflow: 'auto',
    borderTop: '1px solid var(--pudding-chat-border)',
    whiteSpace: 'pre-wrap' as const,
    wordBreak: 'break-word' as const,
    fontSize: 11,
    lineHeight: 1.55,
    color: 'var(--pudding-chat-text)',
  },
}));

const formatDuration = (durationMs: number): string => {
  if (durationMs < 1000) return `${Math.max(0, Math.round(durationMs))}ms`;
  const seconds = Math.floor(durationMs / 1000);
  if (seconds < 60) return `${seconds}s`;
  const minutes = Math.floor(seconds / 60);
  const remain = seconds % 60;
  return `${minutes}m ${remain}s`;
};

const formatTokens = (tokens?: number): string => {
  if (!tokens) return '0';
  if (tokens < 1000) return String(tokens);
  if (tokens < 1_000_000) return `${(tokens / 1000).toFixed(1)}K`;
  return `${(tokens / 1_000_000).toFixed(2)}M`;
};

const taskSummary = (run: SubAgentCard): string => {
  const raw = run.taskSummary?.replace(/\r/g, '').trim();
  if (!raw) return `${run.role ?? run.originToolId ?? '子智能体'}任务`;

  const roleHeading = raw.match(
    /^[#\s\p{Extended_Pictographic}]*[A-Z][A-Z0-9_-]*\s+[—-]\s+([^#\n]+)/u,
  );
  const firstLine =
    roleHeading?.[1]?.trim() ??
    raw
      .split('\n')
      .map((line) => line.replace(/^#+\s*/, '').trim())
      .find(Boolean) ??
    raw;
  const compact = firstLine.replace(/\s+/g, ' ');
  return compact.length > 220 ? `${compact.slice(0, 217)}...` : compact;
};

const shortSubAgentId = (subSessionId?: string | null): string => {
  const value = subSessionId?.trim();
  if (!value) return '…——';
  return `…${value.length > 6 ? value.slice(-6) : value}`;
};

/**
 * 子代理身份三要素（名字 / 头像 / 短 ID）——用户 2026-11-21 原话：
 * 「既没有 displayName 也没有 id，我怎么定位这个子代理究竟是谁」。
 *
 * 因此三者必须同屏：名字回答「是谁」，短 ID 回答「是哪一次的哪一个」，
 * 头像只是快速区分。`spawn_sub_agent` 是**来源工具**，不是身份，只能作为 Tag 出现。
 */
const SPAWN_TOOL_ID = 'spawn_sub_agent';

/** 预设图形键 → 图形。未登记的键不猜语义，落到名字首字。 */
const avatarPresets: Record<string, string> = {
  robot: '🤖',
  planner: '🧭',
  coder: '💻',
  researcher: '🔍',
  reviewer: '🧪',
  writer: '✍️',
  ops: '🛠️',
};

/** 中文取首字，英文取前两字母大写；其它（代码点）取首个字符。 */
const avatarInitial = (name: string): string => {
  const trimmed = name.trim();
  if (!trimmed) return '🤖';
  const first = Array.from(trimmed)[0];
  if (/[\u3400-\u4dbf\u4e00-\u9fff]/.test(first)) return first;
  const letters = trimmed.match(/[A-Za-z]{1,2}/)?.[0];
  return (letters ?? first).toUpperCase();
};

/**
 * 无 displayName 时的确定性兜底名：task 首句 → `<template>-<id 后 6 位>`。
 * 永不返回空串，也永不返回来源工具名（那正是本次要修的误导）。
 */
const subAgentName = (run: SubAgentCard): string => {
  const explicit = run.displayName?.trim();
  if (explicit && explicit !== SPAWN_TOOL_ID) return explicit;
  const summary = taskSummary(run);
  if (summary && summary !== SPAWN_TOOL_ID && summary !== run.originToolId)
    return summary;
  const id = (run.subSessionId ?? run.runId ?? '').trim();
  const tail = id.length > 6 ? id.slice(-6) : id || 'unknown';
  const template = run.templateId?.trim();
  return template ? `${template}-${tail}` : `子智能体-${tail}`;
};

const subAgentAvatar = (run: SubAgentCard): { emoji: string; color: string } => {
  const preset = run.avatarKey
    ? avatarPresets[run.avatarKey.trim().toLowerCase()]
    : undefined;
  return {
    emoji: preset ?? avatarInitial(subAgentName(run)),
    // 颜色由名字（无名字则 subSessionId）确定性导出：同一个子代理在浮坞 /
    // 检查器 / 消息区颜色一致，不引入任何随机或外部依赖。
    color: stringToColor(run.displayName?.trim() || run.subSessionId || 'sub'),
  };
};

const currentActivity = (run: SubAgentCard): string => {
  // 占位运行：还没有任何 canonical 事件，phase 是本地默认值而不是服务端事实，
  // 因此不得说成「正在启动子代理运行时」（那会让 0 看起来像测量值）。
  if (isEventSyncPending(run) && !terminalStatuses.has(run.status)) {
    return '正在同步运行事件';
  }
  if (run.activeToolName) return `正在执行 ${systemLabel(run.activeToolName)}`;
  switch (run.phase) {
    case 'created':
      return '等待 Runtime 接管';
    case 'starting':
      return '正在启动子智能体运行时';
    case 'context':
      return '正在装配执行上下文';
    case 'llm':
      return `正在等待 ${run.modelId ?? '模型'} 返回`;
    case 'tool':
      return run.lastToolName
        ? `${systemLabel(run.lastToolName)} 已结束，等待下一步`
        : '正在执行工具';
    case 'round':
      return `正在处理第 ${run.currentRound ?? 0} 轮`;
    default:
      return terminalStatuses.has(run.status)
        ? statusConfig[run.status].label
        : '正在运行';
  }
};

const previewAppearance: Record<
  SubAgentCardStatus | 'syncing',
  { tone: string; icon?: React.ReactNode }
> = {
  spawning: { tone: 'var(--pudding-chat-accent)' },
  running: { tone: 'var(--pudding-chat-accent)' },
  syncing: { tone: 'var(--pudding-chat-text-subtle)', icon: <SyncOutlined /> },
  completed: {
    tone: 'var(--pudding-chat-success)',
    icon: statusConfig.completed.icon,
  },
  failed: {
    tone: 'var(--pudding-chat-danger)',
    icon: statusConfig.failed.icon,
  },
  cancelled: {
    tone: 'var(--pudding-chat-text-subtle)',
    icon: <MinusCircleOutlined />,
  },
  timed_out: {
    tone: 'var(--pudding-status-warning)',
    icon: statusConfig.timed_out.icon,
  },
  budget_exhausted: {
    tone: 'var(--pudding-status-warning)',
    icon: <ExclamationCircleOutlined />,
  },
  interrupted: {
    tone: 'color-mix(in srgb, #9664ed 65%, var(--pudding-chat-text))',
    icon: <MinusCircleOutlined />,
  },
};

const previewElapsed = (ms: number) => {
  const seconds = Math.floor(ms / 1000);
  return [Math.floor(seconds / 60), seconds % 60]
    .map((part) => String(part).padStart(2, '0'))
    .join(':');
};

const previewAge = (ms: number) => {
  if (ms < 1000) return '刚刚';
  if (ms < 60_000) return `${Math.floor(ms / 1000)} 秒前`;
  if (ms < 3_600_000) return `${Math.floor(ms / 60_000)} 分钟前`;
  return `${Math.floor(ms / 3_600_000)} 小时前`;
};

// 终态可能仍带有上一步的工具和阶段。只取可读的首句，技术细节留在检查器。
const previewActivityText = (run: SubAgentCard): string => {
  if (terminalStatuses.has(run.status)) {
    const completed = run.status === 'completed';
    const summary = (completed ? run.output : run.error)
      ?.trim()
      .split(/\r?\n|(?<=[。！？])|(?<=[.!?])\s/, 1)[0]
      .replace(/^#+\s*/, '');
    const technical =
      /^(?:[`{[]|[\w.]*(?:Exception|Error)\b|exit code\b|Traceback\b|[A-Z_]{3,}(?:$|:)|[\w.]+_\w+$)/;
    if (
      summary &&
      summary !== statusConfig[run.status].label &&
      !technical.test(summary)
    ) {
      return plainText(summary, completed ? '暂无结果摘要' : '暂无原因说明');
    }
    return completed ? '暂无结果摘要' : '暂无原因说明';
  }
  if (isEventSyncPending(run)) return '等待首条运行事件';
  if (run.activeToolName) return currentActivity(run);
  switch (run.phase) {
    case 'created':
    case 'starting':
      return '正在准备运行环境';
    case 'context':
      return '正在整理上下文';
    case 'llm':
      return '正在等待模型返回';
    case 'round':
      if (run.currentRound == null) return '正在处理任务';
  }
  return currentActivity(run);
};

const activityColor = (activity: SubAgentActivity): string => {
  if (activity.type.endsWith('.failed')) return 'red';
  if (
    activity.type.endsWith('.timed_out') ||
    activity.type.endsWith('.interrupted')
  )
    return 'orange';
  if (
    activity.type.endsWith('.completed') ||
    activity.type === 'subagent.run.context_assembled'
  )
    return 'green';
  return 'blue';
};

const SubAgentActivityDock: React.FC<SubAgentActivityDockProps> = ({
  sessionId,
  subAgentCards = {},
  inspectorOpen,
  onInspectorOpenChange,
  selectedRunId,
  onSelectedRunIdChange,
  reconnectCount = 0,
}) => {
  const { styles, cx } = useStyles();
  const visibleSinceRef = useRef(Date.now());
  const [now, setNow] = useState(Date.now());
  const [dismissedRunIds, setDismissedRunIds] = useState<Set<string>>(
    () => new Set(),
  );
  const [filter, setFilter] = useState<InspectorFilter>('active');
  const [runOutput, setRunOutput] = useState<RunOutputState>({
    status: 'idle',
  });
  const [runArchive, setRunArchive] = useState<RunArchiveState>({
    status: 'idle',
  });

  useEffect(() => {
    visibleSinceRef.current = Date.now();
    setDismissedRunIds(new Set());
    onSelectedRunIdChange(null);
  }, [sessionId, onSelectedRunIdChange]);

  const runs = useMemo(
    () =>
      Object.values(subAgentCards)
        .filter(
          (run) =>
            !sessionId ||
            !run.parentSessionId ||
            run.parentSessionId === sessionId,
        )
        .sort((a, b) => b.spawnedAt - a.spawnedAt),
    [sessionId, subAgentCards],
  );
  const activeRuns = useMemo(
    () => runs.filter((run) => activeStatuses.has(run.status)),
    [runs],
  );
  /** 只有状态端点占位、事件尚未送达的运行数（标题栏据此不再谎报「实时事件已连接」）。 */
  const awaitingRunCount = useMemo(
    () => runs.filter(isEventSyncPending).length,
    [runs],
  );
  const freshTerminalRuns = useMemo(
    () =>
      runs.filter((run) => {
        if (!terminalStatuses.has(run.status)) return false;
        const runId = run.runId ?? run.subSessionId;
        if (dismissedRunIds.has(runId)) return false;
        const terminalAt = run.completedAt ?? run.lastActivityAt ?? 0;
        if (terminalAt < visibleSinceRef.current - 1000) return false;
        const lingerMs =
          run.status === 'completed' ? SUCCESS_LINGER_MS : ERROR_LINGER_MS;
        return now - terminalAt <= lingerMs;
      }),
    [dismissedRunIds, now, runs],
  );
  const dockRuns = useMemo(
    () => [...activeRuns, ...freshTerminalRuns],
    [activeRuns, freshTerminalRuns],
  );

  useEffect(() => {
    if (!inspectorOpen && dockRuns.length === 0) return undefined;
    const timer = window.setInterval(() => setNow(Date.now()), 1000);
    return () => window.clearInterval(timer);
  }, [dockRuns.length, inspectorOpen]);

  useEffect(() => {
    if (inspectorOpen && filter === 'active' && activeRuns.length === 0)
      setFilter('recent');
  }, [activeRuns.length, filter, inspectorOpen]);

  const selectedRun = runs.find(
    (run) => (run.runId ?? run.subSessionId) === selectedRunId,
  );

  useEffect(() => {
    if (!inspectorOpen || !selectedRun) {
      setRunArchive({ status: 'idle' });
      return undefined;
    }

    const runId = selectedRun.runId ?? selectedRun.subSessionId;

    // ADR-060：活动运行的时间线与指标来自 Conversation SSE 的 subAgentReducer，
    // 归档只在终态按 Run ID 一次性读取。活动期间轮询 /runs/{id} 与 /events
    // 会与归档写入产生 Windows sharing violation，曾直接杀死运行中的子代理。
    if (activeStatuses.has(selectedRun.status)) {
      setRunArchive({ runId, status: 'idle' });
      return undefined;
    }

    let disposed = false;

    const loadArchive = async () => {
      setRunArchive((current) =>
        current.runId === runId
          ? { ...current, status: 'loading', error: undefined }
          : { runId, status: 'loading' },
      );
      try {
        const detail = await getSubAgentRunDetail(runId);
        const events = [] as Awaited<
          ReturnType<typeof getSubAgentRunEvents>
        >['items'];
        let offset = 0;
        do {
          const page = await getSubAgentRunEvents(runId, offset, 500);
          events.push(...page.items);
          offset += page.items.length;
          if (page.items.length === 0 || offset >= page.total) break;
        } while (!disposed);
        if (disposed) return;

        const activities = events
          .map((event) => {
            const occurredAt = Date.parse(event.timestamp);
            const projectedEvent: SubAgentConversationEvent = {
              type: event.eventType,
              eventId: event.eventId,
              occurredAt: Number.isFinite(occurredAt) ? occurredAt : Date.now(),
              payload: event.payload ?? undefined,
            };
            return projectSubAgentActivity(
              projectedEvent,
              {
                modelId: selectedRun.modelId,
                currentRound: selectedRun.currentRound ?? 0,
              },
              projectedEvent.occurredAt as number,
            );
          })
          .sort((left, right) => left.occurredAt - right.occurredAt);
        const archivedRounds = events.filter(
          (event) => event.eventType === 'subagent.round.completed',
        ).length;
        const archivedToolCalls = events.filter(
          (event) => event.eventType === 'subagent.tool.started',
        ).length;
        setRunArchive({
          runId,
          status: 'loaded',
          activities,
          totalRounds: detail.summary.totalRounds || archivedRounds,
          totalToolCalls:
            detail.summary.totalToolCalls ||
            detail.toolCallCount ||
            archivedToolCalls,
          totalDurationMs: detail.summary.totalDurationMs,
          degraded: detail.archiveDegraded ?? null,
        });
      } catch (error) {
        if (disposed) return;
        setRunArchive({
          runId,
          status: 'error',
          error: error instanceof Error ? error.message : '运行归档加载失败',
        });
      }
    };

    void loadArchive();
    return () => {
      disposed = true;
    };
  }, [
    inspectorOpen,
    selectedRun?.modelId,
    selectedRun?.runId,
    selectedRun?.status,
    selectedRun?.subSessionId,
  ]);

  useEffect(() => {
    if (!inspectorOpen || !selectedRun) {
      setRunOutput({ status: 'idle' });
      return undefined;
    }

    const runId = selectedRun.runId ?? selectedRun.subSessionId;
    if (!terminalStatuses.has(selectedRun.status)) {
      setRunOutput({ runId, status: 'idle' });
      return undefined;
    }

    let disposed = false;
    setRunOutput({ runId, status: 'loading' });
    void getSubAgentRunOutput(runId)
      .then((response) => {
        if (disposed) return;
        setRunOutput({
          runId,
          status: 'loaded',
          output: response.output ?? undefined,
        });
      })
      .catch((error: unknown) => {
        if (disposed) return;
        setRunOutput({
          runId,
          status: 'error',
          error: error instanceof Error ? error.message : '完整结果加载失败',
        });
      });

    return () => {
      disposed = true;
    };
  }, [
    inspectorOpen,
    selectedRun?.runId,
    selectedRun?.status,
    selectedRun?.subSessionId,
  ]);
  const filteredRuns = useMemo(() => {
    const cutoff = now - RECENT_WINDOW_MS;
    switch (filter) {
      case 'active':
        return activeRuns;
      case 'errors':
        return runs.filter((run) => errorStatuses.has(run.status));
      case 'recent':
        return runs.filter(
          (run) =>
            activeStatuses.has(run.status) ||
            (run.completedAt ?? run.spawnedAt) >= cutoff,
        );
      default:
        return runs;
    }
  }, [activeRuns, filter, now, runs]);

  const openRun = useCallback(
    (runId?: string) => {
      onSelectedRunIdChange(runId ?? null);
      onInspectorOpenChange(true);
    },
    [onInspectorOpenChange, onSelectedRunIdChange],
  );
  const dismissRun = useCallback((run: SubAgentCard) => {
    const runId = run.runId ?? run.subSessionId;
    setDismissedRunIds((current) => new Set(current).add(runId));
  }, []);

  const { sm } = Grid.useBreakpoint();
  const [previewRunId, setPreviewRunId] = useState<string>();
  const previewRef = useRef<React.ComponentRef<typeof Popover>>(null);

  const renderPreview = (run: SubAgentCard) => {
    const runId = run.runId ?? run.subSessionId;
    const open = !inspectorOpen && previewRunId === runId;
    const active = activeStatuses.has(run.status);
    const awaiting = isEventSyncPending(run);
    const syncing = active && awaiting;
    const cfg = statusConfig[run.status];
    const label = syncing ? '同步中' : cfg.label;
    const { tone, icon } = previewAppearance[syncing ? 'syncing' : run.status];
    const name = subAgentName(run);
    const avatar = subAgentAvatar(run);
    const shortId = shortSubAgentId(run.subSessionId);
    const summary = run.taskSummary?.trim() && taskSummary(run);
    const task =
      summary &&
      summary !== name &&
      summary !== SPAWN_TOOL_ID &&
      summary !== run.originToolId
        ? summary
        : run.responsibility?.trim();
    const activity = previewActivityText(run);
    const elapsed = previewElapsed(
      Math.max(0, (run.completedAt ?? now) - run.spawnedAt),
    );
    const rounds =
      awaiting || run.currentRound == null
        ? UNKNOWN_METRIC
        : `${run.currentRound}${run.maxRounds ? `/${run.maxRounds}` : ''}`;
    const tokens =
      awaiting || run.totalTokens == null
        ? UNKNOWN_METRIC
        : formatTokens(run.totalTokens);
    const model = run.modelId?.trim() || UNKNOWN_METRIC;

    const card = (
      <article
        className={styles.preview}
        aria-label={`${name} · ${label}`}
        style={{ '--tone': tone } as React.CSSProperties}
      >
        <header
          className={styles.identity}
          data-testid="subagent-popover-identity"
        >
          <span
            className={styles.avatarChip}
            style={{
              background: avatar.color,
              width: 36,
              height: 36,
              borderRadius: 11,
              fontSize: 17,
            }}
            aria-hidden
          >
            {avatar.emoji}
          </span>
          <div className={styles.identityCopy}>
            <span
              className={styles.identityName}
              style={{ fontSize: 15, lineHeight: '21px' }}
              data-testid="subagent-popover-name"
              title={name}
            >
              {name}
            </span>
            <button
              type="button"
              data-testid="subagent-popover-short-id"
              title="复制完整 ID"
              aria-label={`复制 ${name} 的完整 ID，尾号 ${shortId}`}
              onClick={async (event) => {
                event.stopPropagation();
                try {
                  await navigator.clipboard.writeText(run.subSessionId);
                  message.success('已复制完整 ID');
                } catch {
                  window.prompt('请手动复制完整 ID', run.subSessionId);
                }
              }}
            >
              {shortId}
              <CopyOutlined aria-hidden />
            </button>
          </div>
          <span className={styles.previewStatus}>
            {icon ?? <span className={styles.previewDot} />}
            {label}
          </span>
        </header>
        {task && task !== name && (
          <p className={styles.previewTask} title={task}>
            {task}
          </p>
        )}
        <p className={styles.previewLine}>
          <LineChartOutlined aria-hidden />
          <span className={styles.previewCut} title={activity}>
            {activity}
          </span>
          {!awaiting && run.lastActivityAt != null && (
            <time title="最后事件">{previewAge(now - run.lastActivityAt)}</time>
          )}
        </p>
        <div className={styles.previewMeta}>
          <span title="已用时间">
            <ClockCircleOutlined aria-hidden />
            {elapsed}
          </span>
          <span>
            <SyncOutlined aria-hidden />
            {rounds} 轮
          </span>
          <span>
            <DatabaseOutlined aria-hidden />
            {tokens} Token
          </span>
        </div>
        <footer>
          <span className={styles.previewCut} title={model}>
            {model}
          </span>
          {errorStatuses.has(run.status) && (
            <button
              type="button"
              title="仅从运行坞移除，保留记录"
              onClick={() => dismissRun(run)}
            >
              移除
            </button>
          )}
          <button
            type="button"
            onClick={() => {
              // 让 Drawer 记住对应的头像按钮，避免关闭后把焦点还给已卸载的弹层。
              previewRef.current?.nativeElement.focus({ preventScroll: true });
              openRun(runId);
            }}
          >
            查看详情
            <RightOutlined aria-hidden />
          </button>
        </footer>
      </article>
    );

    // 把弹层挂在触发器旁，Tab 可自然进入复制和操作区，离开整组才收起。
    return (
      <div
        key={runId}
        style={{ display: 'flex' }}
        onFocus={() => setPreviewRunId(runId)}
        onBlur={(event) => {
          if (!event.currentTarget.contains(event.relatedTarget))
            setPreviewRunId(undefined);
        }}
        onKeyDown={(event) => {
          if (open && event.key === 'Escape') {
            event.stopPropagation();
            previewRef.current?.nativeElement.focus();
            setPreviewRunId(undefined);
          }
        }}
      >
        <Popover
          ref={open ? previewRef : undefined}
          content={card}
          trigger="hover"
          open={open}
          onOpenChange={(visible) => {
            if (visible) setPreviewRunId(runId);
            else if (
              !previewRef.current?.popupElement?.querySelector(':focus-visible')
            ) {
              setPreviewRunId((current) =>
                current === runId ? undefined : current,
              );
            }
          }}
          getPopupContainer={(trigger) =>
            trigger.parentElement ?? document.body
          }
          placement={sm ? 'leftTop' : 'bottomRight'}
          mouseEnterDelay={0.15}
          arrow={false}
          destroyOnHidden
          styles={{
            // 减少动态效果时全局样式会给定位属性也加上过渡，干扰浮层测量。
            root: { transition: 'none' },
            body: { padding: 0, boxShadow: 'none', background: 'transparent' },
          }}
        >
          <button
            type="button"
            className={cx(styles.item, active && styles.itemRunning)}
            onClick={() => openRun(runId)}
            aria-label={`${name} ${label}，${shortId}，${activity}`}
            aria-expanded={open}
            data-testid={`subagent-dock-item-${runId}`}
          >
            <span className={styles.itemLabel}>{avatar.emoji}</span>
            <span className={styles.statusDot} style={{ background: tone }} />
          </button>
        </Popover>
      </div>
    );
  };

  const renderRunDetail = (run: SubAgentCard) => {
    const cfg = statusConfig[run.status];
    const runId = run.runId ?? run.subSessionId;
    const loadedOutput =
      runOutput.runId === runId && runOutput.status === 'loaded'
        ? runOutput.output
        : undefined;
    const endAt = run.completedAt ?? now;
    const elapsedMs = Math.max(0, endAt - run.spawnedAt);
    const archiveMatches = runArchive.runId === runId;
    const archivedActivities = archiveMatches
      ? runArchive.activities
      : undefined;
    const displayActivities = archivedActivities?.length
      ? archivedActivities
      : run.activities;
    const displayRounds = archiveMatches
      ? (runArchive.totalRounds ?? run.currentRound ?? 0)
      : (run.currentRound ?? 0);
    const displayTools = archiveMatches
      ? (runArchive.totalToolCalls ?? run.toolCount ?? 0)
      : (run.toolCount ?? 0);
    const displayDurationMs =
      archiveMatches && (runArchive.totalDurationMs ?? 0) > 0
        ? (runArchive.totalDurationMs as number)
        : elapsedMs;
    const timeoutMs = (run.timeoutSeconds ?? 0) * 1000;
    // 缺陷 B（2026-11-21）：`timeoutSeconds` 是**平台/父级折算的硬 deadline**，
    // 不是这次运行的计划预算。后端 SubAgentManager.NormalizeExecutionBudget 取
    // min(spawn 请求的 timeout_seconds, 父级剩余 deadline)，未显式指定时落到平台上限
    // 24h —— 实测 run.json 与事件里就是 `timeout_seconds: 86383`（≈24h）。
    // 拿它当分母画百分比，只会得到「1m 15s / 1437m 37s」这种 0.08% 的假进度，
    // 让人误判「运行卡住了」。因此这里只报已耗时；「接近/超过时限转红」的能力
    // 保留为 `deadlineException`（原 `status='exception'` 的语义）。
    const deadlineExceeded = timeoutMs > 0 && elapsedMs >= timeoutMs;
    const deadlineException =
      deadlineExceeded || (timeoutMs > 0 && elapsedMs >= timeoutMs * 0.9);
    // 事件未送达的占位：过程与用量都是未知。归档**已加载**时以归档为准（终态才有）。
    // 注意：活动运行也会把 runArchive 置成 { runId, status: 'idle' }，
    // 因此判据必须是 loaded，而不是「runId 相同」。
    const archiveLoaded = archiveMatches && runArchive.status === 'loaded';
    const syncPending = isEventSyncPending(run) && !archiveLoaded;
    const syncStalled =
      syncPending &&
      now - (run.lastActivityAt ?? run.spawnedAt) >= SUBAGENT_SYNC_STALL_MS;
    return (
      <div
        className={styles.detailLayout}
        data-testid="subagent-run-detail-layout"
      >
        <div
          className={styles.detailScroll}
          data-testid="subagent-run-timeline-region"
        >
          <div className={styles.detailHeader}>
            <Button
              type="text"
              size="small"
              icon={<ArrowLeftOutlined />}
              onClick={() => onSelectedRunIdChange(null)}
            >
              返回运行列表
            </Button>
          </div>
          <div className={styles.detailHero}>
            <Space size={6} wrap>
              <Tag color={cfg.color}>{cfg.label}</Tag>
              <Tag>
                {phaseLabel[run.phase ?? ''] ??
                  run.phase ??
                  (terminalStatuses.has(run.status) ? '运行结束' : '运行中')}
              </Tag>
              {run.originToolId && (
                <Tag color="geekblue">{run.originToolId}</Tag>
              )}
              {run.role && <Tag color="cyan">{run.role}</Tag>}
              {run.templateId && <Tag>{run.templateId}</Tag>}
            </Space>
            {/* 职责：有则显示；没有整行不渲染（不用 “—” 占位凑高度）。 */}
            {run.responsibility?.trim() && (
              <div
                className={styles.responsibility}
                data-testid="subagent-responsibility"
              >
                {run.responsibility.trim()}
              </div>
            )}
            <Paragraph style={{ margin: '10px 0 0' }}>
              {taskSummary(run)}
            </Paragraph>
            <div className={styles.previewActivity}>{currentActivity(run)}</div>
            <div className={styles.metricGrid}>
              <span>模型：{run.modelId ?? '-'}</span>
              <span>Provider：{run.providerId ?? '-'}</span>
              <span>
                轮次：{syncPending ? UNKNOWN_METRIC : displayRounds}
                {!syncPending && run.maxRounds ? `/${run.maxRounds}` : ''}
              </span>
              <span>耗时：{formatDuration(displayDurationMs)}</span>
              <span>
                Token：
                {syncPending ? UNKNOWN_METRIC : formatTokens(run.totalTokens)}
              </span>
              <span>
                工具：{syncPending ? UNKNOWN_METRIC : displayTools}
                {!syncPending && run.failedToolCount
                  ? ` / 失败 ${run.failedToolCount}`
                  : ''}
              </span>
            </div>
            <div className={styles.identifierGrid}>
              <div className={styles.identifierRow}>
                <Text type="secondary">Session ID</Text>
                <Text
                  code
                  copyable={{ text: run.subSessionId }}
                  className={styles.identifierValue}
                >
                  {run.subSessionId}
                </Text>
              </div>
              <div className={styles.identifierRow}>
                <Text type="secondary">Run ID</Text>
                <Text
                  code
                  copyable={{ text: runId }}
                  className={styles.identifierValue}
                >
                  {runId}
                </Text>
              </div>
            </div>
            {activeStatuses.has(run.status) && (
              <div
                className={cx(
                  styles.elapsedLine,
                  deadlineException && styles.elapsedException,
                )}
                data-testid="subagent-elapsed-line"
              >
                {deadlineExceeded ? '已超时限 ' : '已运行 '}
                {formatDuration(elapsedMs)}
                {!deadlineExceeded && elapsedMs >= LONG_RUNNING_NOTICE_MS
                  ? ' · 仍在运行'
                  : ''}
              </div>
            )}
            {/* 缺陷 A（2026-11-21）：红色运行级错误横幅只在**终态错误**渲染。
                工具失败是工具级事实（run.tools[i].error，时间线内的工具行展示），
                不得升级为「这次运行失败了」。 */}
            {run.error && errorStatuses.has(run.status) && (
              <div className={styles.error} data-testid="subagent-run-error">
                {errorContent(run.error)}
              </div>
            )}
            {/* 运行中出现工具失败时只用中性提示表达次数，不用 error 样式。 */}
            {!errorStatuses.has(run.status) && !!run.failedToolCount && (
              <div
                className={styles.resultHint}
                data-testid="subagent-tool-failure-hint"
              >
                本次运行已有 {run.failedToolCount} 次工具失败（详情见时间线）
              </div>
            )}
          </div>

          <div className={styles.sectionTitle}>运行时间线</div>
          {runArchive.runId === runId &&
            runArchive.status === 'loaded' &&
            runArchive.degraded && (
              <div className={styles.error} data-testid="subagent-archive-degraded">
                归档降级：曾有 {runArchive.degraded.droppedEventCount} 个事件
                （最后为 {runArchive.degraded.lastEventType ?? '未知类型'}）因存储
                竞争被丢弃，时间线不完整。最后失败：
                {errorContent(runArchive.degraded.lastError)}
              </div>
            )}
          {runArchive.runId === runId &&
            runArchive.status === 'loading' &&
            !displayActivities?.length && (
              <div className={styles.resultHint}>
                <LoadingOutlined spin style={{ marginRight: 8 }} />
                正在从运行归档恢复时间线…
              </div>
            )}
          {runArchive.runId === runId && runArchive.status === 'error' && (
            <div className={styles.error}>
              时间线归档加载失败：{errorContent(runArchive.error)}
            </div>
          )}
          {displayActivities?.length ? (
            <Timeline
              items={displayActivities.map((activity) => ({
                color: activityColor(activity),
                children: (
                  <div>
                    <div style={{ fontSize: 12 }}>{
                      plainText(activity.toolName
                        ? activity.label.replace(activity.toolName, systemLabel(activity.toolName))
                        : activity.label, '执行进度已更新')
                    }</div>
                    <div className={styles.activityMeta}>
                      <span>
                        {new Date(activity.occurredAt).toLocaleTimeString()}
                      </span>
                      {activity.round ? (
                        <span>第 {activity.round} 轮</span>
                      ) : null}
                      {activity.durationMs ? (
                        <span>{formatDuration(activity.durationMs)}</span>
                      ) : null}
                      {activity.totalTokens ? (
                        <span>{formatTokens(activity.totalTokens)} tokens</span>
                      ) : null}
                      {activity.toolCallId ? (
                        <Text
                          copyable={{ text: activity.toolCallId }}
                          type="secondary"
                          style={{ fontSize: 10 }}
                        >
                          Call ID: {activity.toolCallId}
                        </Text>
                      ) : null}
                    </div>
                    {activity.details?.map((detail) => (
                      <details
                        className={styles.activityDetail}
                        key={detail.kind}
                      >
                        <summary className={styles.activityDetailSummary}>
                          {detail.label}
                          {detail.truncated ? '（已截断）' : ''}
                        </summary>
                        <pre className={styles.activityDetailContent}>
                          {detail.content}
                        </pre>
                      </details>
                    ))}
                    {activity.error && (
                      <div className={styles.error}>{errorContent(activity.error)}</div>
                    )}
                  </div>
                ),
              }))}
            />
          ) : isEventSyncPending(run) && !archiveLoaded ? (
            // 占位运行：事件尚未送达 ≠ 「没有事件」。显示同步状态，绝不显示
            // 「暂无运行事件」把未知断言成空（2026-10-06 诊断）。
            <div
              className={styles.resultHint}
              data-testid="subagent-timeline-syncing"
            >
              <LoadingOutlined spin style={{ marginRight: 8 }} />
              正在同步运行事件…
              {syncStalled && (
                <div style={{ marginTop: 6 }} data-testid="subagent-sync-stalled">
                  已等待 {formatDuration(now - (run.lastActivityAt ?? run.spawnedAt))}
                  仍未收到该运行的事件。
                  {reconnectCount > 0
                    ? `父会话事件通道正在重连（第 ${reconnectCount} 次）。`
                    : '若持续如此，刷新页面会重新建立父会话事件通道。'}
                </div>
              )}
            </div>
          ) : (
            <Empty
              image={Empty.PRESENTED_IMAGE_SIMPLE}
              description="暂无运行事件"
            />
          )}
        </div>

        <section
          className={styles.resultPanel}
          aria-label="返回主智能体的完整结果"
          data-testid="subagent-run-output-region"
        >
          <div className={styles.resultHeader}>
            <span className={styles.resultTitle}>返回主智能体的完整结果</span>
            {loadedOutput ? (
              <Text
                type="secondary"
                copyable={{ text: loadedOutput }}
                style={{ fontSize: 11, whiteSpace: 'nowrap' }}
              >
                {loadedOutput.length.toLocaleString()} 字符
              </Text>
            ) : null}
          </div>
          {!terminalStatuses.has(run.status) ? (
            <div className={styles.resultHint}>
              子智能体提交终态后，将从运行归档的 output.md 加载完整结果。
              实时时间线中的模型消息和工具输出仅是脱敏后的有界预览。
            </div>
          ) : runOutput.runId === runId && runOutput.status === 'loading' ? (
            <div className={styles.resultHint}>
              <LoadingOutlined spin style={{ marginRight: 8 }} />
              正在读取运行归档…
            </div>
          ) : runOutput.runId === runId && runOutput.status === 'error' ? (
            <div className={styles.error}>
              完整结果加载失败：{errorContent(runOutput.error)}
              {'\n'}事件投影中的摘要不会被用来冒充完整结果。
            </div>
          ) : loadedOutput ? (
            <div className={styles.output}>{loadedOutput}</div>
          ) : (
            <div className={styles.resultHint}>
              该运行没有写入最终输出。请结合终态错误与运行时间线诊断。
            </div>
          )}
        </section>
      </div>
    );
  };

  // 检查器头部要用的身份三要素（选中具体运行时才算）。抽到 return 之前，
  // 是为了让 Drawer 头部与右侧浮坞用同一份确定性结果（名字/头像/短 ID）。
  const selectedIdentity = selectedRun
    ? {
        name: subAgentName(selectedRun),
        avatar: subAgentAvatar(selectedRun),
        shortId: shortSubAgentId(selectedRun.subSessionId),
      }
    : undefined;

  return (
    <>
      <aside
        className={styles.host}
        aria-label="子智能体运行坞"
        data-testid="subagent-activity-dock"
      >
        <div
          className={cx(
            styles.rail,
            dockRuns.length === 0 && styles.railHidden,
          )}
        >
          {dockRuns.slice(0, DOCK_VISIBLE_LIMIT).map(renderPreview)}
          {dockRuns.length > DOCK_VISIBLE_LIMIT && (
            <Tooltip
              title={`另有 ${dockRuns.length - DOCK_VISIBLE_LIMIT} 个子智能体`}
            >
              <button
                type="button"
                className={styles.item}
                onClick={() => openRun()}
                aria-label="查看全部子智能体"
              >
                <span className={styles.itemLabel}>
                  +{dockRuns.length - DOCK_VISIBLE_LIMIT}
                </span>
              </button>
            </Tooltip>
          )}
        </div>
      </aside>

      <Drawer
        title={
          // 头部（不需滚动就能看到）必须能回答「是哪一个子代理」：
          // 选中具体运行时 = 头像 + 名字 + 短 ID + 状态/来源工具；
          // 未选中 = 检查器聚合概览（保持原位，不抢身份语义）。
          selectedRun && selectedIdentity ? (
            <div
              className={styles.identity}
              data-testid="subagent-drawer-identity"
            >
              <span
                className={styles.avatarChip}
                style={{ background: selectedIdentity.avatar.color }}
                aria-hidden
              >
                {selectedIdentity.avatar.emoji}
              </span>
              <div className={styles.identityCopy}>
                <span
                  className={styles.identityName}
                  data-testid="subagent-drawer-name"
                  title={selectedIdentity.name}
                >
                  {selectedIdentity.name}
                </span>
                <Text
                  code
                  copyable={{ text: selectedRun.subSessionId }}
                  className={styles.shortId}
                  data-testid="subagent-drawer-short-id"
                >
                  {selectedIdentity.shortId}
                </Text>
              </div>
              <Tag
                color={statusConfig[selectedRun.status].color}
                style={{ margin: 0 }}
              >
                {statusConfig[selectedRun.status].label}
              </Tag>
              {selectedRun.originToolId && (
                <Tag color="geekblue" style={{ margin: 0 }}>
                  {selectedRun.originToolId}
                </Tag>
              )}
            </div>
          ) : (
            <Space>
              <RobotOutlined style={{ color: 'var(--pudding-chat-accent)' }} />
              <span>子智能体运行检查器</span>
              <Tag
                color={
                  activeRuns.length
                    ? 'green'
                    : awaitingRunCount
                      ? 'gold'
                      : reconnectCount > 0
                        ? 'orange'
                        : 'default'
                }
              >
                {activeRuns.length
                  ? `${activeRuns.length} 运行中`
                  : awaitingRunCount
                    ? `${awaitingRunCount} 个运行正在同步事件`
                    : reconnectCount > 0
                      ? `事件通道重连中（第 ${reconnectCount} 次）`
                      : '实时事件已连接'}
              </Tag>
            </Space>
          )
        }
        open={inspectorOpen}
        onClose={() => onInspectorOpenChange(false)}
        placement="right"
        width="min(520px, 100vw)"
        mask={false}
        styles={{ body: { padding: 16, overflow: 'hidden' } }}
      >
        <div className={styles.drawerBody}>
          {selectedRun ? (
            renderRunDetail(selectedRun)
          ) : (
            <>
              <div className={styles.filterBar}>
                {(
                  [
                    ['active', `运行中 ${activeRuns.length}`],
                    ['recent', '最近 7 天'],
                    ['errors', '异常'],
                    ['all', '全部'],
                  ] as Array<[InspectorFilter, string]>
                ).map(([value, label]) => (
                  <Tag
                    key={value}
                    color={filter === value ? 'blue' : undefined}
                    style={{ cursor: 'pointer', margin: 0 }}
                    onClick={() => setFilter(value)}
                  >
                    {label}
                  </Tag>
                ))}
              </div>
              {filteredRuns.length ? (
                <div className={styles.runList}>
                  {filteredRuns.map((run) => {
                    const runId = run.runId ?? run.subSessionId;
                    const cfg = statusConfig[run.status];
                    return (
                      <button
                        type="button"
                        key={runId}
                        className={styles.runRow}
                        onClick={() => onSelectedRunIdChange(runId)}
                        data-testid={`subagent-inspector-run-${runId}`}
                      >
                        <span style={{ color: cfg.color }}>{cfg.icon}</span>
                        <span className={styles.runRowCopy}>
                          <span className={styles.runRowTitle}>
                            {/* 列表行的标题是**身份**，不是来源工具 */}
                            <span>{subAgentName(run)}</span>
                            <Text
                              code
                              type="secondary"
                              style={{ fontSize: 10 }}
                            >
                              {shortSubAgentId(run.subSessionId)}
                            </Text>
                            <Tag color={cfg.color} style={{ margin: 0 }}>
                              {cfg.label}
                            </Tag>
                          </span>
                          <span className={styles.runRowTask}>
                            {currentActivity(run)} · {taskSummary(run)}
                          </span>
                        </span>
                        {run.activeToolName && <ToolOutlined />}
                      </button>
                    );
                  })}
                </div>
              ) : (
                <Empty
                  image={Empty.PRESENTED_IMAGE_SIMPLE}
                  description="当前筛选范围没有子智能体运行"
                />
              )}
            </>
          )}
        </div>
      </Drawer>
    </>
  );
};

export default SubAgentActivityDock;
