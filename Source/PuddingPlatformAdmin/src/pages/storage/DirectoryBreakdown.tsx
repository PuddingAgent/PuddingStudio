import { Alert, Button, Card, Flex, Tag, Typography } from 'antd';
import { DownOutlined, UpOutlined } from '@ant-design/icons';
import React, { useState } from 'react';
import { formatBytes, formatCount, formatUtc } from './api';
import { dailyDelta, diskBytes, storageHealth } from './recovery';
import type {
  StorageDatabaseSpace,
  StorageInventorySnapshot,
  StorageInventoryTrendPoint,
} from './types';

const colors: Record<string, string> = {
  databases: '#365fc5',
  runtime: '#d25d7c',
  workspaces: '#14847d',
  browser: '#9670cc',
  'fulltext-index': '#d99026',
  logs: '#bc5a3b',
  'retention-archive': '#59849b',
  agents: '#8c9440',
  backups: '#85506f',
  output: '#4894d9',
  other: '#8592a6',
};

export function DirectoryBreakdown({
  snapshot,
  trend,
  spaces,
  refresh,
  choose,
}: {
  snapshot: StorageInventorySnapshot | null;
  trend: StorageInventoryTrendPoint[];
  spaces: StorageDatabaseSpace[];
  refresh: () => void;
  choose: () => void;
}) {
  const [selected, setSelected] = useState('');
  const disk = snapshot?.diskUsage;
  const total = diskBytes(disk);
  if (!snapshot || !disk || !total)
    return (
      <Alert
        type="info"
        showIcon
        message="还没有完整的目录统计，刷新后可查看工作区、浏览器和日志等占用。"
        action={
          <Button size="small" onClick={refresh}>
            统计目录
          </Button>
        }
      />
    );
  const delta = dailyDelta(disk, trend);
  const { critical, reasons } = storageHealth(disk, snapshot.databases, delta);
  const active = disk.directories.find((item) => item.key === selected);
  const partial = disk.isPartial;
  return (
    <Card size="small" data-testid="directory-breakdown">
      {reasons.length > 0 && (
        <Alert
          style={{ marginBottom: 12, flexWrap: 'wrap', gap: 8 }}
          type={critical ? 'error' : 'warning'}
          showIcon
          message={
            (critical ? '空间紧张 · ' : '容量提醒 · ') + reasons.join('，')
          }
          action={
            <Button size="small" onClick={choose}>
              选择回收范围
            </Button>
          }
        />
      )}
      <Flex wrap gap={8} align="center" justify="space-between">
        <Typography.Text strong>目录占用分布</Typography.Text>
        <Typography.Text type="secondary">
          {delta == null
            ? '近一天变化待统计'
            : delta === 0
              ? '近一天无变化'
              : (delta > 0 ? '近一天增加 ' : '近一天减少 ') +
                formatBytes(Math.abs(delta))}
          {' · '}12 GiB 提醒 / 15 GiB 警戒
        </Typography.Text>
      </Flex>
      <div
        aria-hidden
        style={{
          display: 'flex',
          overflow: 'hidden',
          borderRadius: 6,
          height: 12,
          margin: '10px 0 12px',
        }}
      >
        {disk.directories.map((item) => (
          <span
            key={item.key}
            style={{
              flex: item.bytes,
              background: colors[item.key] ?? colors.other,
            }}
          />
        ))}
      </div>
      <div
        style={{
          display: 'grid',
          gridTemplateColumns: 'repeat(auto-fit,minmax(min(100%,152px),1fr))',
          gap: 6,
        }}
      >
        {disk.directories.map((item) => {
          const expanded = selected === item.key;
          return (
            <Button
              key={item.key}
              type={expanded ? 'default' : 'text'}
              aria-expanded={expanded}
              onClick={() => setSelected(expanded ? '' : item.key)}
              style={{
                display: 'block',
                height: 'auto',
                textAlign: 'left',
                padding: '6px 10px',
                background: 'var(--pudding-chat-surface-muted)',
              }}
            >
              <Flex align="center" gap={6}>
                <span
                  aria-hidden
                  style={{
                    height: 10,
                    width: 10,
                    borderRadius: 3,
                    background: colors[item.key] ?? colors.other,
                  }}
                />
                {item.displayName}
                {expanded ? (
                  <UpOutlined style={{ marginLeft: 'auto' }} />
                ) : (
                  <DownOutlined style={{ marginLeft: 'auto' }} />
                )}
              </Flex>
              <Flex justify="space-between" align="baseline">
                <strong>{formatBytes(item.bytes)}</strong>
                <Typography.Text type="secondary" style={{ fontSize: 12 }}>
                  {((item.bytes * 100) / total).toFixed(1)}%
                </Typography.Text>
              </Flex>
            </Button>
          );
        })}
      </div>
      {partial && (
        <Alert
          style={{ marginTop: 8 }}
          type="warning"
          message="部分目录未能读完，合计只包含已统计的文件。"
          action={
            <Button size="small" onClick={refresh}>
              重新统计
            </Button>
          }
        />
      )}
      {active && (
        <section
          aria-label={active.displayName + '明细'}
          style={{ marginTop: 14, overflowWrap: 'anywhere' }}
        >
          <Flex wrap align="center" gap={8}>
            <Typography.Text strong>
              {active.displayName} · {formatCount(active.files)} 个文件
            </Typography.Text>
            <Typography.Text type="secondary">
              {formatUtc(disk.measuredAtUtc)}
            </Typography.Text>
            {['workspaces', 'output', 'agents'].includes(active.key) && (
              <Tag>仅查看</Tag>
            )}
          </Flex>
          {active.topEntries?.length ? (
            <>
              <Typography.Text type="secondary">
                {active.detailsTruncated || partial
                  ? '仅展示已统计的部分明细'
                  : '按大小排列，最多展示 8 项'}
              </Typography.Text>
              {active.topEntries.map((item) => (
                <Flex
                  key={item.name}
                  gap={12}
                  justify="space-between"
                  style={{ paddingBlock: 3 }}
                >
                  <span>
                    {item.name}
                    {item.isDirectory
                      ? ' / · ' + formatCount(item.files) + ' 个文件'
                      : ''}
                  </span>
                  <strong style={{ whiteSpace: 'nowrap' }}>
                    {formatBytes(item.bytes)}
                  </strong>
                </Flex>
              ))}
            </>
          ) : (
            <Alert
              type="info"
              message="这份统计只含总量，重新统计可获取明细。"
              action={
                <Button size="small" onClick={refresh}>
                  更新明细
                </Button>
              }
            />
          )}
          {active.key === 'databases' &&
            snapshot.databases
              .filter((db) => db.databaseId !== 'fulltext-index')
              .map((db) => {
                const space = spaces.find((s) => s.key === db.databaseId);
                return (
                  <details key={db.databaseId} style={{ paddingTop: 10 }}>
                    <summary style={{ cursor: 'pointer' }}>
                      <b>
                        {db.displayName} · {formatBytes(db.totalBytes)}
                      </b>
                      　写入日志 (WAL) {formatBytes(db.walBytes)}
                      {' · '}可复用空页{' '}
                      {formatBytes(
                        db.pageSizeBytes ? db.reusableFreeBytes : undefined,
                      )}
                    </summary>
                    {space?.topTables?.length ? (
                      <>
                        <Typography.Text type="secondary">
                          占用较大的表 ·{' '}
                          {space.perTableAvailable ? '按页统计' : '按抽样估算'}
                        </Typography.Text>
                        {space.topTables.map((t) => (
                          <Flex key={t.table} gap={8} justify="space-between">
                            <span>{t.table}</span>
                            <span style={{ whiteSpace: 'nowrap' }}>
                              {formatBytes(t.bytes)}
                            </span>
                          </Flex>
                        ))}
                      </>
                    ) : (
                      <Button type="link" onClick={refresh}>
                        还没有大表明细，重新测量
                      </Button>
                    )}
                  </details>
                );
              })}
        </section>
      )}
    </Card>
  );
}
