import { ResponsiveModal } from '@/components/ResponsiveOverlay';
import { Alert, Button, Checkbox, Flex, Space, Typography } from 'antd';
import React, { useEffect, useRef, useState } from 'react';
import { createCleanupJob, formatBytes, formatCount, formatUtc } from './api';
import { inGroup, isFileTarget } from './recovery';
import type { StorageCleanupPreview } from './types';

export function CleanupPreviewModal({
  preview,
  validScope,
  onClose,
  onConfirmed,
  onReviewJobs,
}: {
  preview: StorageCleanupPreview;
  validScope: boolean;
  onClose: () => void;
  onConfirmed: (jobId: string) => void;
  onReviewJobs: () => void;
}) {
  const [checked, setChecked] = useState(false);
  const [review, setReview] = useState(false);
  const [busy, setBusy] = useState(false);
  const [failed, setFailed] = useState(false);
  const submitted = useRef(false);
  const expires = Date.parse(preview.expiresAtUtc);
  const [expired, setExpired] = useState(!(expires > Date.now()));
  useEffect(() => {
    if (expired) return;
    const timer = window.setTimeout(
      () => setExpired(true),
      expires - Date.now(),
    );
    return () => window.clearTimeout(timer);
  }, [expires, expired]);

  const files = preview.targets.filter((t) => isFileTarget(t.targetId));
  const hasRecords = preview.targets.some(
    (t) => !isFileTarget(t.targetId) && !inGroup(t.targetId, 'vacuum'),
  );
  const fileBytes = files.every((t) => t.estimatedBytes != null)
    ? files.reduce((sum, t) => sum + (t.estimatedBytes ?? 0), 0)
    : null;
  const allowed = validScope && !expired && !failed && preview.hasCandidates;
  const confirm = async () => {
    if (!review || !checked || !allowed || submitted.current) return;
    if (!(expires > Date.now())) {
      setExpired(true);
      return;
    }
    submitted.current = true;
    setBusy(true);
    try {
      const job = await createCleanupJob(preview.previewId);
      if (!job.jobId) throw new Error();
      onConfirmed(job.jobId);
    } catch {
      setFailed(true);
      setBusy(false);
    }
  };
  return (
    <ResponsiveModal
      open
      title={review ? '最后确认回收范围' : '清理预览'}
      onCancel={onClose}
      closable={!busy}
      maskClosable={!busy}
      keyboard={!busy}
      width={660}
      footer={
        <Space wrap>
          <Button disabled={busy} onClick={onClose}>
            {allowed ? '取消清理' : '返回调整范围'}
          </Button>
          {failed && <Button onClick={onReviewJobs}>查看作业记录</Button>}
          {allowed &&
            (review ? (
              <Button type="primary" danger loading={busy} onClick={confirm}>
                确认执行
              </Button>
            ) : (
              <Button
                type="primary"
                disabled={!checked}
                onClick={() => setReview(true)}
              >
                核对并继续
              </Button>
            ))}
        </Space>
      }
    >
      <Space direction="vertical" size={12} style={{ width: '100%' }}>
        <Typography.Text type="secondary">
          {preview.targets.some((t) => !inGroup(t.targetId, 'vacuum')) && (
            <>保留 {formatUtc(preview.cutoffUtc)} 起的记录和文件。 </>
          )}
          预览有效期至 {formatUtc(preview.expiresAtUtc)}
        </Typography.Text>
        {preview.targets.map((target) => (
          <div key={target.targetId}>
            <Flex wrap justify="space-between" gap={8}>
              <strong>{target.displayName}</strong>
              <span>
                {target.candidatesTruncated ? '至少 ' : ''}
                {formatCount(target.estimatedCandidateRows)}
                {isFileTarget(target.targetId) &&
                !inGroup(target.targetId, 'temporary')
                  ? ' 个文件'
                  : ' 项'}
                {' · '}
                {target.estimatedBytes == null
                  ? '大小待实测'
                  : '约 ' + formatBytes(target.estimatedBytes)}
              </span>
            </Flex>
            <Typography.Text type="secondary">
              {target.actionSummary}
            </Typography.Text>
          </div>
        ))}
        <Alert
          type={review ? 'warning' : 'info'}
          showIcon
          message={
            review
              ? '确认后立即提交，已移除的内容无法恢复。'
              : '仅预演，尚未执行'
          }
          description={
            <>
              {!!files.length && (
                <div>
                  {fileBytes == null
                    ? '文件大小待实测'
                    : '预计移除文件约 ' + formatBytes(fileBytes)}
                  ，执行时跳过仍在使用或已变化的项目。
                </div>
              )}
              {hasRecords && (
                <div>
                  删除记录和索引后空间可在库内复用，文件可能不会立即缩小。
                </div>
              )}
              <div>
                保留对话正文、作品、面板、交付物和记忆。执行结果会记入作业记录。
              </div>
            </>
          }
        />
        {!!preview.warnings.length && (
          <Alert
            type="warning"
            showIcon
            message="部分项目需留意"
            description={preview.warnings.join(' ')}
          />
        )}
        {failed ? (
          <Alert
            type="error"
            message="未能确认提交结果。请先查看作业记录，避免重复清理。"
          />
        ) : !preview.hasCandidates ? (
          <Alert
            type="info"
            message="当前范围没有可回收的数据，可返回调整保留时间。"
          />
        ) : !validScope || expired ? (
          <Alert
            type="warning"
            message={
              expired
                ? '预览已过期，请返回重新预览。'
                : '预览与所选范围不一致，请返回重新加载。'
            }
          />
        ) : (
          !review && (
            <Checkbox
              checked={checked}
              onChange={(event) => setChecked(event.target.checked)}
            >
              我已核对以上全部项目，了解清理后无法撤销
            </Checkbox>
          )
        )}
      </Space>
    </ResponsiveModal>
  );
}
