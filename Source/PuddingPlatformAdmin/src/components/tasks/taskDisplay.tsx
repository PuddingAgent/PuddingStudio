import React from 'react';
import { Tag } from 'antd';
import type {
  TaskDefectSeverityWire,
  TaskDto,
  TaskWorkItemKindWire,
} from '@/pages/workspace-tasks/types';

export interface TaskKeyLike {
  taskId: string;
  displayKey?: string | null;
  taskNumber?: number | null;
  subtaskNumber?: number | null;
}

const WORK_ITEM_KIND_LABELS: Record<TaskWorkItemKindWire, string> = {
  requirement: '需求',
  defect: '缺陷',
  issue: '问题',
  task: '任务',
};

/**
 * 统一解析人类可读任务编号：
 * 1) 优先使用后端冻结字段 displayKey（如 #256 / #256_01）；
 * 2) 否则用 taskNumber (+ subtaskNumber) 组装；
 * 3) 后端尚未返回时优雅降级为 #taskId.slice(0, 8)。
 */
export function formatTaskDisplayKey(task: TaskKeyLike): string {
  const raw = task.displayKey?.trim();
  if (raw) return raw.startsWith('#') ? raw : `#${raw}`;
  if (typeof task.taskNumber === 'number' && Number.isFinite(task.taskNumber) && task.taskNumber > 0) {
    if (typeof task.subtaskNumber === 'number' && Number.isFinite(task.subtaskNumber) && task.subtaskNumber > 0) {
      return `#${task.taskNumber}_${String(task.subtaskNumber).padStart(2, '0')}`;
    }
    return `#${task.taskNumber}`;
  }
  return `#${task.taskId.slice(0, 8)}`;
}

export interface DefectSeverityMeta {
  wire: TaskDefectSeverityWire;
  shortLabel: 'S0' | 'S1' | 'S2' | 'S3';
  label: string;
  tagColor: string;
  bgColor: string;
  textColor: string;
  borderColor: string;
  order: number;
  defaultPriority: TaskDto['priority'];
}

export const DEFECT_SEVERITY_META: Record<TaskDefectSeverityWire, DefectSeverityMeta> = {
  blocker: {
    wire: 'blocker',
    shortLabel: 'S0',
    label: '致命 S0',
    tagColor: '#a8071a',
    bgColor: '#a8071a',
    textColor: '#ffffff',
    borderColor: '#a8071a',
    order: 0,
    defaultPriority: 'p0',
  },
  critical: {
    wire: 'critical',
    shortLabel: 'S1',
    label: '严重 S1',
    tagColor: '#cf1322',
    bgColor: '#fff1f0',
    textColor: '#cf1322',
    borderColor: '#ffa39e',
    order: 1,
    defaultPriority: 'p1',
  },
  major: {
    wire: 'major',
    shortLabel: 'S2',
    label: '一般 S2',
    tagColor: '#d46b08',
    bgColor: '#fff7e6',
    textColor: '#d46b08',
    borderColor: '#ffd591',
    order: 2,
    defaultPriority: 'p2',
  },
  minor: {
    wire: 'minor',
    shortLabel: 'S3',
    label: '轻微 S3',
    tagColor: '#ad8b00',
    bgColor: '#feffe6',
    textColor: '#876800',
    borderColor: '#fffb8f',
    order: 3,
    defaultPriority: 'p3',
  },
};

export const DEFECT_SEVERITY_OPTIONS: Array<{ value: TaskDefectSeverityWire; label: string }> = [
  { value: 'blocker', label: DEFECT_SEVERITY_META.blocker.label },
  { value: 'critical', label: DEFECT_SEVERITY_META.critical.label },
  { value: 'major', label: DEFECT_SEVERITY_META.major.label },
  { value: 'minor', label: DEFECT_SEVERITY_META.minor.label },
];

export function DefectSeverityBadge({
  severity,
  compact = false,
}: {
  severity?: TaskDefectSeverityWire;
  compact?: boolean;
}) {
  if (!severity || !DEFECT_SEVERITY_META[severity]) return null;
  const meta = DEFECT_SEVERITY_META[severity];
  return (
    <span
      data-defect-severity={severity}
      style={{
        display: 'inline-flex',
        alignItems: 'center',
        padding: compact ? '0 5px' : '0 6px',
        height: compact ? 18 : 20,
        lineHeight: compact ? '16px' : '18px',
        fontSize: 11,
        fontWeight: 600,
        borderRadius: 4,
        background: meta.bgColor,
        color: meta.textColor,
        border: `1px solid ${meta.borderColor}`,
        whiteSpace: 'nowrap',
      }}
    >
      {meta.label}
    </span>
  );
}

export function DefectBadges({
  workItemKind,
  defectSeverity,
  showKindForNonDefect = false,
  compact = false,
}: {
  workItemKind?: TaskWorkItemKindWire;
  defectSeverity?: TaskDefectSeverityWire;
  showKindForNonDefect?: boolean;
  compact?: boolean;
}) {
  if (workItemKind === 'defect') {
    return (
      <span
        data-defect-badge="true"
        style={{ display: 'inline-flex', alignItems: 'center', gap: 4, flexShrink: 0 }}
      >
        <span
          style={{
            display: 'inline-flex',
            alignItems: 'center',
            padding: compact ? '0 5px' : '0 6px',
            height: compact ? 18 : 20,
            lineHeight: compact ? '18px' : '20px',
            fontSize: 11,
            fontWeight: 700,
            letterSpacing: '0.02em',
            borderRadius: 4,
            background: '#cf1322',
            color: '#ffffff',
            whiteSpace: 'nowrap',
          }}
        >
          BUG
        </span>
        <DefectSeverityBadge severity={defectSeverity} compact={compact} />
      </span>
    );
  }
  if (!showKindForNonDefect || !workItemKind) return null;
  return <Tag style={{ margin: 0 }}>{WORK_ITEM_KIND_LABELS[workItemKind]}</Tag>;
}
