import { EmptyState, ErrorAlert, Skeleton } from '@/components/FeedbackStates';
import { ResponsiveModal } from '@/components/ResponsiveOverlay';
import { Alert, Button, Space, Typography } from 'antd';
import React, { useEffect, useState } from 'react';
import {
  formatBytes,
  formatCount,
  formatUtc,
  getCleanupJobEvents,
} from './api';
import { diskBytes } from './recovery';
import type {
  StorageCleanupJob,
  StorageCleanupJobEvent,
  StorageDiskUsage,
} from './types';

const labels: Record<string, string> = {
  scheduled: '已提交',
  started: '开始处理',
  batch_completed: '一批处理完成',
  completed: '已完成',
  cancelled: '已取消',
  failed: '处理失败',
  partial: '部分完成',
  needsconfirmation: '等待确认',
};

export function AuditDialog({
  job,
  onClose,
  names,
}: {
  job: StorageCleanupJob;
  onClose: () => void;
  names: Record<string, string>;
}) {
  const [events, setEvents] = useState<StorageCleanupJobEvent[]>();
  const [error, setError] = useState(false);
  const [attempt, setAttempt] = useState(0);
  const retry = () => setAttempt((n) => n + 1);
  useEffect(() => {
    let active = true;
    setError(false);
    setEvents(undefined);
    getCleanupJobEvents(job.jobId)
      .then((rows) => {
        if (active) setEvents(rows);
      })
      .catch(() => {
        if (active) setError(true);
      });
    return () => {
      active = false;
    };
  }, [job.jobId, attempt]);
  return (
    <ResponsiveModal
      open
      title="清理审计记录"
      onCancel={onClose}
      footer={
        <Space>
          <Button onClick={retry}>刷新记录</Button>
          <Button type="primary" onClick={onClose}>
            关闭
          </Button>
        </Space>
      }
    >
      <div style={{ overflowWrap: 'anywhere' }}>
        <p>作业编号 {job.jobId}</p>
        <p>
          范围　{job.targetIds.map((id) => names[id] ?? '其他类型').join('、')}{' '}
          · 截止 {formatUtc(job.cutoffUtc)}
        </p>
        <p>
          删除 {formatCount(job.progress.deletedRows)} 条 · 清空字段{' '}
          {formatCount(job.progress.clearedRows)} 条 · 移除文件{' '}
          {formatBytes(job.progress.deletedFileBytes)} · 跳过{' '}
          {formatCount(job.progress.skippedRows)} 项 · 失败{' '}
          {formatCount(job.progress.failedRows)} 项
        </p>
        {(job.errorCode || job.errorMessage || job.warnings.length > 0) && (
          <details>
            <summary>查看技术详情</summary>
            {[job.errorCode, job.errorMessage, ...job.warnings].join(' ')}
          </details>
        )}
        {error ? (
          <ErrorAlert retry={retry}>暂时无法读取审计记录。</ErrorAlert>
        ) : !events ? (
          <Skeleton label="正在读取审计记录" />
        ) : !events.length ? (
          <EmptyState action={<Button onClick={retry}>重新读取</Button>}>
            尚未记录处理步骤，请稍后查看。
          </EmptyState>
        ) : (
          events.map((entry, index) => (
            <details key={entry.timestampUtc + index}>
              <summary style={{ cursor: 'pointer', paddingBlock: 4 }}>
                {formatUtc(entry.timestampUtc)} ·{' '}
                {labels[entry.kind.split('.').pop() ?? ''] ?? '处理进度'}
                {entry.targetId &&
                  names[entry.targetId] &&
                  ' · ' + names[entry.targetId]}
              </summary>
              <Typography.Text type="secondary">
                {entry.kind} {entry.message}
                {Object.entries(entry.counters ?? {}).map(
                  ([key, value]) => ' ' + key + '=' + value,
                )}
              </Typography.Text>
            </details>
          ))
        )}
      </div>
    </ResponsiveModal>
  );
}

export interface CleanupRun {
  jobId: string;
  before?: StorageDiskUsage | null;
  after?: StorageDiskUsage;
}

export function CleanupResults({
  run,
  job,
  refresh,
  audit,
  refreshing,
}: {
  run: CleanupRun;
  job: StorageCleanupJob;
  refresh: () => void;
  audit: () => void;
  refreshing: boolean;
}) {
  const before = run.before?.isPartial ? undefined : diskBytes(run.before);
  const after = diskBytes(run.after);
  const difference = before != null && after != null ? before - after : null;
  const done = job.status === 'Completed';
  return (
    <Alert
      type={done ? 'success' : 'warning'}
      showIcon
      message={done ? '本次清理已完成' : '本次清理未全部完成，请查看审计记录'}
      description={
        <Space direction="vertical" size={4}>
          <span>
            清理前 {formatBytes(before)} → 清理后 {formatBytes(after)}
            {difference != null &&
              (difference === 0
                ? ' · 目录占用未变'
                : (difference > 0 ? ' · 净减少 ' : ' · 净增加 ') +
                  formatBytes(Math.abs(difference)))}
          </span>
          <span>
            实际移除文件 {formatBytes(job.progress.deletedFileBytes)} ·
            预计库内可复用 {formatBytes(job.progress.reusableBytesEstimate)}
          </span>
          <Typography.Text type="secondary">
            {before == null
              ? '执行前缺少完整统计，无法计算差值。'
              : '目录净变化包含同时写入的其他数据。'}
            {after == null
              ? '等待清理后的完整统计。'
              : formatUtc(run.before?.measuredAtUtc) +
                ' → ' +
                formatUtc(run.after?.measuredAtUtc)}
          </Typography.Text>
          <Space wrap>
            {after == null && (
              <Button size="small" loading={refreshing} onClick={refresh}>
                重新统计
              </Button>
            )}
            <Button size="small" onClick={audit}>
              查看审计记录
            </Button>
          </Space>
        </Space>
      }
    />
  );
}
