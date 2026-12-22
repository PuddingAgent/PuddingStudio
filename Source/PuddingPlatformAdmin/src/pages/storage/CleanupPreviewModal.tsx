import { errorContent } from '@/components/RecoveryMessage';
import React, { useState } from 'react';
import { Alert, Button, Modal, Popconfirm, Space, Table, Typography, message } from 'antd';
import type { ColumnsType } from 'antd/es/table';
import { isFileTarget } from './SpaceRecovery';
import type { StorageCleanupPreview, StorageCleanupTargetPreview } from './types';
import { createCleanupJob, formatBytes, formatCount, formatUtc } from './api';

// ── 清理预览确认 Modal（ADR-076 §6.2/§7.4：估算约数、固定 cutoff、保护声明、不可逆提示）──

export const CleanupPreviewModal: React.FC<{
  open: boolean;
  preview: StorageCleanupPreview | null;
  submitting: boolean;
  onClose: () => void;
  onConfirmed: (jobId: string) => void;
}> = ({ open, preview, submitting, onClose, onConfirmed }) => {
  const [confirming, setConfirming] = useState(false);
  const fileTargets = preview?.targets.filter(target => isFileTarget(target.targetId)) ?? [];
  const fileBytes = fileTargets.reduce((sum, target) => sum + (target.estimatedBytes ?? 0), 0);
  const hasDatabase = preview?.targets.some(target => !isFileTarget(target.targetId));

  const confirm = async () => {
    if (!preview) return;
    setConfirming(true);
    try {
      const job = await createCleanupJob(preview.previewId);
      message.success(`清理作业已创建（${job.jobId.slice(0, 8)}…），可关闭页面稍后查看进度`);
      onConfirmed(job.jobId);
      onClose();
    } catch (error) {
      const detail = (error as { data?: { errorCode?: string; detail?: string }; message?: string }) ?? {};
      if (detail.data?.errorCode === 'storage_preview_expired') {
        message.error('预览已过期，请重新生成预览');
      } else {
        message.error(errorContent(detail.data?.detail ?? detail.message ?? '创建清理作业失败'));
      }
    } finally {
      setConfirming(false);
    }
  };

  const columns: ColumnsType<StorageCleanupTargetPreview> = [
    {
      title: '数据类型',
      dataIndex: 'displayName',
      width: 140,
    },
    {
      title: '动作',
      dataIndex: 'actionSummary',
    },
    {
      title: '约候选量',
      dataIndex: 'estimatedCandidateRows',
      width: 150,
      align: 'right',
      render: (rows: number, target) => (
        <Space size={4}>
          <span>{target.candidatesTruncated ? '至少 ' : ''}{formatCount(rows)} {isFileTarget(target.targetId) ? '个文件' : '项'}</span>
        </Space>
      ),
    },
    {
      title: '候选文件大小',
      dataIndex: 'estimatedBytes',
      width: 110,
      align: 'right',
      render: (bytes: number | null) => (bytes == null ? '—' : `≈${formatBytes(bytes)}`),
    },
  ];

  return (
    <Modal
      title="清理预览"
      open={open}
      onCancel={onClose}
      closable={!confirming}
      maskClosable={!confirming}
      keyboard={!confirming}
      width={760}
      footer={
        <Space>
          <Button disabled={confirming} onClick={onClose}>{preview?.hasCandidates ? "取消" : "返回调整范围"}</Button>
          {preview?.hasCandidates && <Popconfirm
            title="删除后无法撤销，确定开始清理？"
            description="可以随时停止后续批次。已删除的内容无法恢复。"
            onConfirm={confirm}
            disabled={!preview?.hasCandidates || confirming}
          >
            <Button
              type="primary"
              danger
              loading={confirming || submitting}
              disabled={!preview?.hasCandidates}
            >
              开始清理
            </Button>
          </Popconfirm>}
        </Space>
      }
    >
      {preview ? (
        <>
          <Typography.Paragraph type="secondary" style={{ marginBottom: 8 }}>
            保留此时间及之后的记录和文件 {formatUtc(preview.cutoffUtc)} ｜ 预览有效期至{' '}
            {formatUtc(preview.expiresAtUtc)}
          </Typography.Paragraph>
          <Table<StorageCleanupTargetPreview>
            rowKey="targetId"
            scroll={{ x: 630 }}
            size="small"
            pagination={false}
            dataSource={preview.targets}
            columns={columns}
          />
          <Alert
            style={{ marginTop: 12 }}
            type="info"
            showIcon
            message={fileTargets.length ? '预计移除文件约 ' + formatBytes(fileBytes) : '清理后空间可在数据库内复用'}
            description={<>
              {!!fileTargets.length && <div>仅处理预览中的文件，跳过被占用或已变化的文件。脚本缓存会在需要时重新生成。</div>}
              {hasDatabase && <div>清理记录或索引不会立即缩小数据库文件。保留对话正文、账单、记忆、任务和配置。</div>}
            </>}
          />
          {preview.warnings.length ? (
            <Alert
              style={{ marginTop: 8 }}
              type="warning"
              showIcon
              message="提示"
              description={
                <ul style={{ margin: 0, paddingLeft: 18 }}>
                  {preview.warnings.map((warning) => (
                    <li key={warning}>{warning}</li>
                  ))}
                </ul>
              }
            />
          ) : null}
          {!preview.hasCandidates && !preview.warnings.length ? (
            <Alert
              style={{ marginTop: 8 }}
              type="success"
              showIcon
              message="所选类型在截止时间之前没有可清理数据"
            />
          ) : null}
        </>
      ) : null}
    </Modal>
  );
};
