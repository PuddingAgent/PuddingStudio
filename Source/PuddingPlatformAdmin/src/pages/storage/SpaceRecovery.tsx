import React, { useState } from 'react';
import { Alert, Button, Card, Modal, Select, Space, Typography } from 'antd';
import { DatabaseOutlined, FileProtectOutlined, HistoryOutlined } from '@ant-design/icons';
import { formatBytes, formatCount, getCompactionPlan } from './api';
import type { CompactionPlan, StorageDiskUsage } from './types';

const colors: Record<string, string> = {
  databases: '#365fc5', workspaces: '#14847d', browser: '#9670cc', 'fulltext-index': '#d99026',
  logs: '#bc5a3b', 'retention-archive': '#59849b', agents: '#8c9440', backups: '#85506f', other: '#8592a6',
};

export function DirectoryBreakdown({ disk, refresh }: { disk?: StorageDiskUsage | null; refresh: () => void }) {
  const total = disk?.directories.reduce((sum, item) => sum + item.bytes, 0) ?? 0;
  if (!disk || !total) return (
    <Alert type="info" showIcon message="还没有完整的目录统计，刷新后可查看工作区、浏览器和日志等占用。"
      action={<Button size="small" onClick={refresh}>统计目录</Button>} />
  );
  return (
    <div data-testid="directory-breakdown">
      <div aria-hidden style={{ display: 'flex', overflow: 'hidden', borderRadius: 6, height: 12, gap: 2 }}>
        {disk.directories.map(item => (
          <span key={item.key} style={{ flex: item.bytes, background: colors[item.key] }} />
        ))}
      </div>
      <div style={{ marginTop: 10, display: 'flex', flexWrap: 'wrap', gap: '6px 22px' }}>
        {disk.directories.map(item => (
          <span key={item.key} title={`${formatCount(item.files)} 个文件 · ${(item.bytes / total * 100).toFixed(1)}%`}
            style={{ display: 'inline-flex', alignItems: 'center', gap: 6, fontSize: 13 }}>
            <i style={{ height: 9, width: 9, borderRadius: 3, background: colors[item.key] }} />
            {item.displayName} <b style={{ fontWeight: 500 }}>{formatBytes(item.bytes)}</b>
          </span>
        ))}
      </div>
      {disk.isPartial && (
        <Alert style={{ marginTop: 8 }} type="warning" message="部分目录未能读完，合计只包含已统计的文件。"
          action={<Button size="small" onClick={refresh}>重新统计</Button>} />
      )}
    </div>
  );
}

function OfflineCompaction() {
  const [open, setOpen] = useState(false);
  const [busy, setBusy] = useState(false);
  const [plan, setPlan] = useState<CompactionPlan | null>(null);
  const inspect = async () => {
    setOpen(true);
    setBusy(true);
    setPlan(null);
    try { setPlan(await getCompactionPlan()); }
    catch { setPlan(null); }
    finally { setBusy(false); }
  };
  return (
    <>
      <Button size="small" loading={busy} onClick={inspect}>检查压缩条件</Button>
      <Modal open={open} title="离线压缩平台数据库" width={610} onCancel={() => setOpen(false)}
        footer={<Space><Button loading={busy} onClick={inspect}>重新检查</Button>
          <Button type="primary" onClick={() => setOpen(false)}>关闭</Button></Space>}>
        {busy ? '正在检查可用空间…' : !plan ? (
          <Alert type="warning" message="暂时无法读取平台库，请稍后重新检查。" showIcon />
        ) : (
          <Space direction="vertical" size={14} style={{ width: '100%' }}>
            <Typography.Text>当前大小 {formatBytes(plan.databaseBytes)} · 库内空闲 {formatBytes(plan.freePageBytes)} · 磁盘可用 {formatBytes(plan.availableBytes)}</Typography.Text>
            {!plan.freePageBytes ? <Alert type="success" showIcon message="没有可回收的空闲页，目前无需压缩。" />
              : plan.availableBytes < plan.requiredBytes ? (
                <Alert type="warning" showIcon message={`临时空间至少需要 ${formatBytes(plan.requiredBytes)}。请先清理文件，再重新检查。`} />
              ) : !plan.command ? (
                <Alert type="warning" showIcon message="当前运行方式没有可用的离线工具，请从桌面版启动后重新检查。" />
              ) : (
                <>
                  <Alert type="info" showIcon message="检查已通过，服务仍在运行。"
                    description={`仅回收平台库空闲页，保留全部记录。压缩需要暂停服务数分钟，预留 ${formatBytes(plan.requiredBytes)} 临时空间，另需约 ${formatBytes(plan.databaseBytes)} 存放备份。实际缩小量以校验结果为准。`} />
                  <div>
                    <p>1. 复制下方命令。等对话和任务结束，在桌面版「运行中心」停止服务。</p>
                    <p>2. 在本机 PowerShell 运行命令，按提示指定私有备份目录并确认。建议选其他磁盘，以免备份占用刚释放的空间。</p>
                    <Typography.Paragraph code copyable={{ text: plan.command, tooltips: ['复制命令', '已复制'] }}
                      style={{ overflowWrap: 'anywhere', whiteSpace: 'pre-wrap' }}>{plan.command}</Typography.Paragraph>
                    <p style={{ marginBottom: 0 }}>3. 备份会先经过完整性检查。等压缩及数据校验通过后，在运行中心启动服务，回来刷新统计。</p>
                  </div>
                </>
              )}
          </Space>
        )}
      </Modal>
    </>
  );
}

export const isFileTarget = (id: string) => id === 'browser.code-cache' || id.startsWith('diagnostics.logs.');

export function SpaceRecovery({ targetIds, freeBytes, days, setDays, preview, busy, choose }: {
  targetIds: string[];
  freeBytes?: number;
  days: number;
  setDays: (days: number) => void;
  preview: (ids: string[]) => void;
  busy: boolean;
  choose: () => void;
}) {
  const files = targetIds.filter(id => isFileTarget(id) && id !== 'diagnostics.logs.error');
  const history = targetIds.filter(id => !isFileTarget(id) && id.startsWith('diagnostics.') && id !== 'diagnostics.rollups');
  const indexes = targetIds.filter(id => id === 'storage.redundant-indexes' || id === 'code-index.obsolete-scopes');
  return (
    <Card size="small" title="释放空间" extra={
      <Select size="small" aria-label="清理时间范围" value={days} onChange={setDays}
        options={[7, 14, 30, 90].map(value => ({ value, label: `保留最近 ${value} 天` }))} />
    }>
      <div style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(min(100%, 280px), 1fr))', gap: 20 }}>
        <section data-testid="reclaim-item" data-segment-key="files">
          <Typography.Text strong><FileProtectOutlined /> 清理旧文件</Typography.Text>
          <Typography.Paragraph type="secondary" style={{ margin: '5px 0 10px', fontSize: 13 }}>
            检查 {days} 天前的普通日志和网页脚本缓存。保留错误日志、登录状态和工作区文件。
          </Typography.Paragraph>
          {files.length ? <Button size="small" type="primary" loading={busy} onClick={() => preview(files)}>预览文件和大小</Button>
            : <Button size="small" onClick={choose}>查看可清理类型</Button>}
        </section>
        <section data-testid="reclaim-item" data-segment-key="vacuum">
          <Typography.Text strong><DatabaseOutlined /> 压缩平台库</Typography.Text>
          <Typography.Paragraph type="secondary" style={{ margin: '5px 0 10px', fontSize: 13 }}>
            {freeBytes == null ? '空闲空间待测量。' : `库内空闲约 ${formatBytes(freeBytes)}。`}暂停服务后可缩小文件，无需删除对话或记忆。
          </Typography.Paragraph>
          <OfflineCompaction />
        </section>
        <section data-testid="reclaim-item" data-segment-key="retention">
          <Typography.Text strong><HistoryOutlined /> 清理历史记录与索引</Typography.Text>
          <Typography.Paragraph type="secondary" style={{ margin: '5px 0 10px', fontSize: 13 }}>
            仅检查旧调试记录、性能数据或失效索引。清理后空间可在库内复用，文件不会立即缩小。
          </Typography.Paragraph>
          <Space size={8} wrap>
            {history.length > 0 && <Button size="small" loading={busy} onClick={() => preview(history)}>预览旧记录</Button>}
            {indexes.length > 0 && <Button size="small" loading={busy} onClick={() => preview(indexes)}>预览失效索引</Button>}
            <Button size="small" type="link" onClick={choose}>自选范围</Button>
          </Space>
        </section>
      </div>
    </Card>
  );
}
