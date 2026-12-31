import React, { useState } from 'react';
import { Alert, Button, Card, Select, Space, Typography } from 'antd';
import {
  DatabaseOutlined,
  FileProtectOutlined,
  HistoryOutlined,
} from '@ant-design/icons';
import { formatBytes, getCompactionPlan } from './api';
import { ResponsiveModal as Modal } from '@/components/ResponsiveOverlay';
import { inGroup } from './recovery';
import type { CompactionPlan } from './types';

function OfflineCompaction() {
  const [open, setOpen] = useState(false);
  const [busy, setBusy] = useState(false);
  const [plan, setPlan] = useState<CompactionPlan | null>(null);
  const inspect = async () => {
    setOpen(true);
    setBusy(true);
    setPlan(null);
    try {
      setPlan(await getCompactionPlan());
    } catch {
      setPlan(null);
    } finally {
      setBusy(false);
    }
  };
  return (
    <>
      <Button size="small" loading={busy} onClick={inspect}>
        检查压缩条件
      </Button>
      <Modal
        open={open}
        title="离线压缩平台数据库"
        width={610}
        onCancel={() => setOpen(false)}
        footer={
          <Space>
            <Button loading={busy} onClick={inspect}>
              重新检查
            </Button>
            <Button type="primary" onClick={() => setOpen(false)}>
              关闭
            </Button>
          </Space>
        }
      >
        {busy ? (
          '正在检查可用空间…'
        ) : !plan ? (
          <Alert
            type="warning"
            message="暂时无法读取平台库，请稍后重新检查。"
            showIcon
          />
        ) : (
          <Space direction="vertical" size={14} style={{ width: '100%' }}>
            <Typography.Text>
              当前大小 {formatBytes(plan.databaseBytes)} · 库内空闲{' '}
              {formatBytes(plan.freePageBytes)} · 磁盘可用{' '}
              {formatBytes(plan.availableBytes)}
            </Typography.Text>
            {!plan.freePageBytes ? (
              <Alert
                type="success"
                showIcon
                message="没有可回收的空闲页，目前无需压缩。"
              />
            ) : plan.availableBytes < plan.requiredBytes ? (
              <Alert
                type="warning"
                showIcon
                message={`临时空间至少需要 ${formatBytes(plan.requiredBytes)}。请先清理文件，再重新检查。`}
              />
            ) : !plan.command ? (
              <Alert
                type="warning"
                showIcon
                message="当前运行方式没有可用的离线工具，请从桌面版启动后重新检查。"
              />
            ) : (
              <>
                <Alert
                  type="info"
                  showIcon
                  message="检查已通过，服务仍在运行。"
                  description={`仅回收平台库空闲页，保留全部记录。压缩需要暂停服务数分钟，预留 ${formatBytes(plan.requiredBytes)} 临时空间，另需约 ${formatBytes(plan.databaseBytes)} 存放备份。实际缩小量以校验结果为准。`}
                />
                <div>
                  <p>
                    1.
                    复制下方命令。等对话和任务结束，在桌面版「运行中心」停止服务。
                  </p>
                  <p>
                    2. 在本机 PowerShell
                    运行命令，按提示指定私有备份目录并确认。建议选其他磁盘，以免备份占用刚释放的空间。
                  </p>
                  <Typography.Paragraph
                    code
                    copyable={{
                      text: plan.command,
                      tooltips: ['复制命令', '已复制'],
                    }}
                    style={{ overflowWrap: 'anywhere', whiteSpace: 'pre-wrap' }}
                  >
                    {plan.command}
                  </Typography.Paragraph>
                  <p style={{ marginBottom: 0 }}>
                    3.
                    备份会先经过完整性检查。等压缩及数据校验通过后，在运行中心启动服务，回来刷新统计。
                  </p>
                </div>
              </>
            )}
          </Space>
        )}
      </Modal>
    </>
  );
}

export function SpaceRecovery({
  targetIds,
  freeBytes,
  days,
  setDays,
  preview,
  busy,
  choose,
}: {
  targetIds: string[];
  freeBytes?: number;
  days: number;
  setDays: (days: number) => void;
  preview: (ids: string[]) => void;
  busy: boolean;
  choose: () => void;
}) {
  const files = targetIds.filter((id) => inGroup(id, 'files'));
  const temporary = targetIds.filter((id) => inGroup(id, 'temporary'));
  const history = targetIds.filter((id) => inGroup(id, 'history'));
  const indexes = targetIds.filter((id) => inGroup(id, 'indexes'));
  const vacuum = targetIds.filter((id) => inGroup(id, 'vacuum'));
  return (
    <Card
      size="small"
      title="释放空间"
      extra={
        <Select
          size="small"
          aria-label="清理时间范围"
          value={days}
          onChange={setDays}
          options={[7, 14, 30, 90].map((value) => ({
            value,
            label: `保留最近 ${value} 天`,
          }))}
        />
      }
    >
      <div
        style={{
          display: 'grid',
          gridTemplateColumns:
            'repeat(auto-fit, minmax(min(100%, 280px), 1fr))',
          gap: 20,
        }}
      >
        <section data-testid="reclaim-item" data-segment-key="files">
          <Typography.Text strong>
            <FileProtectOutlined /> 清理旧文件
          </Typography.Text>
          <Typography.Paragraph
            type="secondary"
            style={{ margin: '5px 0 10px', fontSize: 13 }}
          >
            检查 {days}{' '}
            天前的日志和浏览器缓存。保留错误日志、登录状态和工作区文件。
          </Typography.Paragraph>
          <Space wrap>
            {files.length ? (
              <Button
                size="small"
                type="primary"
                loading={busy}
                onClick={() => preview(files)}
              >
                预览文件和大小
              </Button>
            ) : (
              <Button size="small" onClick={choose}>
                查看可清理类型
              </Button>
            )}
            {temporary.length ? (
              <Button
                size="small"
                loading={busy}
                onClick={() => preview(temporary)}
              >
                预览临时目录
              </Button>
            ) : (
              <Typography.Text type="secondary">
                当前服务未开放临时目录回收
              </Typography.Text>
            )}
          </Space>
        </section>
        <section data-testid="reclaim-item" data-segment-key="vacuum">
          <Typography.Text strong>
            <DatabaseOutlined /> 回收数据库空页
          </Typography.Text>
          <Typography.Paragraph
            type="secondary"
            style={{ margin: '5px 0 10px', fontSize: 13 }}
          >
            {freeBytes == null
              ? '空闲空间待测量。'
              : `库内空闲约 ${formatBytes(freeBytes)}。`}
            {vacuum.length
              ? '增量归还空闲页，保留库内记录。'
              : '当前服务未开放在线回收，可检查离线压缩条件。'}
          </Typography.Paragraph>
          <Space wrap>
            {!!vacuum.length && (
              <Button
                size="small"
                loading={busy}
                onClick={() => preview(vacuum)}
              >
                预览增量回收
              </Button>
            )}
            <OfflineCompaction />
          </Space>
        </section>
        <section data-testid="reclaim-item" data-segment-key="retention">
          <Typography.Text strong>
            <HistoryOutlined /> 清理历史记录与索引
          </Typography.Text>
          <Typography.Paragraph
            type="secondary"
            style={{ margin: '5px 0 10px', fontSize: 13 }}
          >
            仅检查过期遥测、运行事件和失效索引。清理后空间可在库内复用，文件不会立即缩小。
          </Typography.Paragraph>
          <Space size={8} wrap>
            {history.length > 0 && (
              <Button
                size="small"
                loading={busy}
                onClick={() => preview(history)}
              >
                预览旧记录
              </Button>
            )}
            {indexes.length > 0 && (
              <Button
                size="small"
                loading={busy}
                onClick={() => preview(indexes)}
              >
                预览失效索引
              </Button>
            )}
            <Button size="small" type="link" onClick={choose}>
              自选范围
            </Button>
          </Space>
        </section>
      </div>
    </Card>
  );
}
