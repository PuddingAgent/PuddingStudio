import { DeleteOutlined } from '@ant-design/icons';
import { App, Button, Select, Space, Tag, Tooltip, Typography } from 'antd';
import type { ColumnsType } from 'antd/es/table';
import React, { useMemo, useRef, useState } from 'react';
import dayjs from 'dayjs';
import { PuddingDataTable, PuddingStatusBadge } from '@/components';
import type { PuddingStatusTone } from '@/components';
import {
  TASK_PRIORITY_LABELS,
  TASK_STATUS_LABELS,
  type TaskDto,
  type TaskStatusWire,
} from './types';

import type { TaskPipelineRunRecord } from '@/services/platform/pipelineTypes';
import { progress } from '@/components/tasks/taskProgress';
import { executor } from '@/services/platform/taskExecution';
import { compareTaskDates, useTaskTableView } from './TaskTableViewSettings';

const { Text } = Typography;

const PRIORITY_COLORS: Record<TaskDto['priority'], string> = {
  p0: 'red',
  p1: 'orange',
  p2: 'blue',
  p3: 'default',
};

function statusTone(status: TaskStatusWire): PuddingStatusTone {
  switch (status) {
    case 'Completed':
      return 'success';
    case 'Failed':
    case 'Blocked':
      return 'danger';
    case 'InProgress':
    case 'Reserved':
    case 'Assigned':
      return 'accent';
    case 'Deferred':
    case 'NeedsReview':
      return 'warning';
    default:
      return 'neutral';
  }
}

function formatUtc(value?: string): string {
  if (!value) return '—';
  const parsed = dayjs(value);
  return parsed.isValid() ? parsed.format('YYYY-MM-DD HH:mm') : '—';
}

export interface TaskTableProps {
  items: TaskDto[];
  loading?: boolean;
  detailsOpen?: boolean;
  latest?: Map<string, TaskPipelineRunRecord>;
  emptyText?: React.ReactNode;
  agentNameMap?: Record<string, string>;
  onOpen: (task: TaskDto) => void;
  /** 批量移除（智能删除：无历史 Backlog 硬删，其余归档软删）。 */
  onBatchRemove: (tasks: TaskDto[]) => void;
  /** 批量设置状态（逐任务 PATCH status，失败者单独提示）。 */
  onBatchStatus: (tasks: TaskDto[], status: TaskStatusWire) => void;
}

/** 紧凑列表视图（antd Table）+ 勾选批量操作（移除/设置状态）。 */
export const TaskTable: React.FC<TaskTableProps> = ({
  items,
  loading,
  detailsOpen,
  latest,
  emptyText = '暂无任务',
  agentNameMap,
  onOpen,
  onBatchRemove,
  onBatchStatus,
}) => {
  const { modal } = App.useApp();
  const [selectedRowKeys, setSelectedRowKeys] = useState<React.Key[]>([]);
  const [batchStatus, setBatchStatus] = useState<TaskStatusWire | undefined>(
    undefined,
  );
  // 表格自身的滚动宿主：表头 sticky 以它为滚动容器（而非模态 body）。
  // 祖先高度全部未解析时，本容器仍有 minHeight 240 与 overflow:auto ⇒ 内容不会消失。
  const scrollHostRef = useRef<HTMLDivElement>(null);
  // The parent keeps this table mounted and keys it by the full catalog query.
  // Restore only that query's position if a background refresh moved the scroll host.
  React.useLayoutEffect(() => {
    const host = scrollHostRef.current;
    if (!detailsOpen || !host) return;
    const top = host.scrollTop;
    return () => { host.scrollTop = top; };
  }, [detailsOpen]);

  // 选中行可能因刷新/翻页而消失，始终基于当前 items 解析。
  const selectedTasks = useMemo(() => {
    const keySet = new Set(selectedRowKeys.map(String));
    return items.filter((task) => keySet.has(task.taskId));
  }, [items, selectedRowKeys]);

  const confirmRemove = () => {
    if (selectedTasks.length === 0) return;
    modal.confirm({
      title: `移除所选 ${selectedTasks.length} 个任务？`,
      content:
        '无历史 Backlog 任务将永久删除；其余任务将归档（软删除，保留审计历史）。',
      okText: '移除',
      okType: 'danger',
      cancelText: '取消',
      onOk: () => {
        onBatchRemove(selectedTasks);
        setSelectedRowKeys([]);
      },
    });
  };

  const applyBatchStatus = () => {
    if (!batchStatus || selectedTasks.length === 0) return;
    onBatchStatus(selectedTasks, batchStatus);
    setSelectedRowKeys([]);
    setBatchStatus(undefined);
  };

  const columns: ColumnsType<TaskDto> = [
    {
      title: '任务',
      dataIndex: 'title',
      key: 'title',
      sorter: (a, b) => a.title.localeCompare(b.title),
      ellipsis: true,
      render: (title: string, record) => (
        <Space size={6} style={{ maxWidth: '100%' }}>
          <Button
            type="link"
            size="small"
            style={{ padding: 0, height: 'auto' }}
            onClick={() => onOpen(record)}
          >
            {title}
          </Button>
          {record.autoDispatchEnabled && (
            <Tag color="purple" style={{ marginInlineEnd: 0, fontSize: 11 }}>
              自动
            </Tag>
          )}
        </Space>
      ),
    },
    {
      title: '优先级',
      dataIndex: 'priority',
      key: 'priority',
      sorter: (a, b) => a.priority.localeCompare(b.priority),
      width: 80,
      render: (priority: TaskDto['priority']) => (
        <Tag color={PRIORITY_COLORS[priority]}>
          {TASK_PRIORITY_LABELS[priority]}
        </Tag>
      ),
    },
    {
      title: '原始状态',
      dataIndex: 'status',
      key: 'status',
      width: 115,
      render: (status: TaskStatusWire) => (
        <PuddingStatusBadge tone={statusTone(status)}>
          {TASK_STATUS_LABELS[status]}
        </PuddingStatusBadge>
      ),
    },
    {
      title: '进展 / 结果',
      key: 'boardColumn',
      width: 170,
      render: (_, task) => {
        const info = progress(task, latest?.get(task.taskId));
        return <span>{info.node && <>{info.node} · </>}{info.label}</span>;
      },
    },
    {
      title: '执行者',
      key: 'agent',
      width: 180,
      ellipsis: true,
      render: (_, task) => {
        const owner = executor(task, (id) => agentNameMap?.[id] || id);
        return (
          <Tooltip title={owner.label}>
            <span>{owner.label}</span>
          </Tooltip>
        );
      },
    },
    {
      title: '截止',
      dataIndex: 'dueAtUtc',
      key: 'due',
      sorter: (a, b) => compareTaskDates(a.dueAtUtc, b.dueAtUtc),
      width: 145,
      render: (due?: string) => formatUtc(due),
    },
    {
      title: '更新时间',
      dataIndex: 'updatedAtUtc',
      key: 'updatedAt',
      sorter: (a, b) => compareTaskDates(a.updatedAtUtc, b.updatedAtUtc),
      width: 145,
      render: (updatedAt: string) => formatUtc(updatedAt),
    },
  ];
  const { visibleColumns, settings } = useTaskTableView(columns);

  return (
    <div
      style={{
        display: 'flex',
        flexDirection: 'column',
        height: '100%',
        minHeight: 0,
      }}
    >
      <div style={{ alignSelf: 'flex-end', marginBottom: 6 }}>{settings}</div>
      {selectedTasks.length > 0 && (
        <Space
          style={{
            marginBottom: 12,
            width: '100%',
            justifyContent: 'flex-end',
            flex: '0 0 auto',
          }}
          wrap
        >
          <Text type="secondary">已选 {selectedTasks.length} 项</Text>
          <Select<TaskStatusWire>
            allowClear
            placeholder="批量设置状态"
            style={{ width: 160 }}
            value={batchStatus}
            onChange={(value?: TaskStatusWire) => setBatchStatus(value)}
            options={Object.entries(TASK_STATUS_LABELS).map(([value, label]) => ({
              value: value as TaskStatusWire,
              label,
            }))}
          />
          <Button
            type="primary"
            disabled={!batchStatus}
            onClick={applyBatchStatus}
            data-testid="batch-status-apply"
          >
            应用状态
          </Button>
          <Button
            danger
            icon={<DeleteOutlined />}
            onClick={confirmRemove}
            data-testid="batch-remove"
          >
            移除所选
          </Button>
        </Space>
      )}
      <div
        ref={scrollHostRef}
        data-testid="tasks-table-scroll-host"
        style={{ flex: '1 1 auto', minHeight: 240, overflow: 'auto' }}
      >
        <PuddingDataTable<TaskDto>
          rowKey="taskId"
          columns={visibleColumns}
          dataSource={items}
          loading={loading}
          emptyText={emptyText}
          pagination={false}
          rowSelection={{
            selectedRowKeys,
            onChange: (keys) => setSelectedRowKeys(keys),
          }}
          sticky={{
            getContainer: () => scrollHostRef.current ?? window,
          }}
        />
      </div>
    </div>
  );
};

export default TaskTable;
