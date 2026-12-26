import React, { useEffect, useMemo, useState } from 'react';
import { BugOutlined, PlusOutlined, SearchOutlined } from '@ant-design/icons';
import { Button, Input, Segmented, Select, Space, Tag, Tooltip, Typography } from 'antd';
import type { ColumnsType } from 'antd/es/table';
import dayjs from 'dayjs';
import { PuddingDataTable, PuddingStatusBadge } from '@/components';
import type { PuddingStatusTone } from '@/components';
import type { TaskPipelineRunRecord } from '@/services/platform/pipelineTypes';
import { progress } from '@/components/tasks/taskProgress';
import { executor } from '@/services/platform/taskExecution';
import {
  DEFECT_SEVERITY_META,
  DefectSeverityBadge,
  formatTaskDisplayKey,
} from '@/components/tasks/taskDisplay';
import {
  isTerminalStatus,
  TASK_DEFECT_SEVERITY_WIRES,
  TASK_STATUS_LABELS,
  type TaskDefectSeverityWire,
  type TaskDto,
  type TaskModule,
  type TaskStatusWire,
} from './types';
import { compareTopLevelTasks, type TaskSortMode } from './workbench';

const { Text } = Typography;

type DefectScope = 'open' | 'closed' | 'all';
type DefectSortMode = TaskSortMode | 'severity_asc';

const DEFECT_SORT_OPTIONS: Array<{ value: DefectSortMode; label: string }> = [
  { value: 'number_desc', label: '编号倒序（最新）' },
  { value: 'severity_asc', label: '严重度最高' },
  { value: 'number_asc', label: '编号正序' },
  { value: 'created_desc', label: '创建时间倒序' },
  { value: 'updated_desc', label: '更新时间倒序' },
];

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

function formatCreated(value?: string): string {
  if (!value) return '—';
  const parsed = dayjs(value);
  return parsed.isValid() ? parsed.format('YYYY-MM-DD HH:mm') : '—';
}

function severityRank(severity?: TaskDefectSeverityWire): number {
  return severity && DEFECT_SEVERITY_META[severity]
    ? DEFECT_SEVERITY_META[severity].order
    : 99;
}

export interface DefectWorkbenchViewProps {
  items: TaskDto[];
  loading?: boolean;
  hasMore?: boolean;
  loadingMore?: boolean;
  onLoadAll?: () => void;
  readOnly?: boolean;
  agentNameMap?: Record<string, string>;
  modules: TaskModule[];
  latest?: Map<string, TaskPipelineRunRecord>;
  onOpenTask: (task: TaskDto) => void;
  onOpenTaskById?: (taskId: string) => void;
  onQuickBug: (severity?: TaskDefectSeverityWire) => void;
}

/** 「缺陷管理（Bug）」一等专属工作台视图 */
export const DefectWorkbenchView: React.FC<DefectWorkbenchViewProps> = ({
  items,
  loading,
  hasMore,
  loadingMore,
  onLoadAll,
  readOnly,
  agentNameMap,
  modules,
  latest,
  onOpenTask,
  onOpenTaskById,
  onQuickBug,
}) => {
  const [scope, setScope] = useState<DefectScope>('open');
  const [severityFilter, setSeverityFilter] = useState<TaskDefectSeverityWire | 'all'>('all');
  const [query, setQuery] = useState('');
  const [sortMode, setSortMode] = useState<DefectSortMode>('number_desc');

  // 进入缺陷工作台时若目录仍有下一页未加载，自动补齐，避免遗漏缺陷
  useEffect(() => {
    if (hasMore && !loadingMore && onLoadAll) {
      onLoadAll();
    }
  }, [hasMore, loadingMore, onLoadAll]);

  const tasksById = useMemo(
    () => new Map(items.map((t) => [t.taskId, t])),
    [items],
  );
  const modulesById = useMemo(
    () => new Map(modules.map((m) => [m.moduleId, m.name])),
    [modules],
  );

  const allDefects = useMemo(
    () => items.filter((t) => t.workItemKind === 'defect'),
    [items],
  );

  const scopedDefects = useMemo(() => {
    if (scope === 'open') return allDefects.filter((t) => !isTerminalStatus(t.status));
    if (scope === 'closed') return allDefects.filter((t) => isTerminalStatus(t.status));
    return allDefects;
  }, [allDefects, scope]);

  const severityCounts = useMemo(() => {
    const counts: Record<TaskDefectSeverityWire, number> = {
      blocker: 0,
      critical: 0,
      major: 0,
      minor: 0,
    };
    for (const defect of scopedDefects) {
      if (defect.defectSeverity && defect.defectSeverity in counts) {
        counts[defect.defectSeverity] += 1;
      }
    }
    return counts;
  }, [scopedDefects]);

  const openCount = useMemo(
    () => allDefects.filter((t) => !isTerminalStatus(t.status)).length,
    [allDefects],
  );
  const closedCount = allDefects.length - openCount;

  const visibleDefects = useMemo(() => {
    const keyword = query.trim().toLowerCase();
    const filtered = scopedDefects.filter((task) => {
      if (severityFilter !== 'all' && task.defectSeverity !== severityFilter) {
        return false;
      }
      if (!keyword) return true;
      const key = formatTaskDisplayKey(task).toLowerCase();
      const rawKey = key.replace(/^#/, '');
      const owner = executor(task, (id) => agentNameMap?.[id] || id).label.toLowerCase();
      return (
        task.title.toLowerCase().includes(keyword) ||
        key.includes(keyword) ||
        rawKey.includes(keyword) ||
        task.taskId.toLowerCase().includes(keyword) ||
        owner.includes(keyword)
      );
    });

    return filtered.slice().sort((a, b) => {
      if (sortMode === 'severity_asc') {
        const rankDiff = severityRank(a.defectSeverity) - severityRank(b.defectSeverity);
        if (rankDiff !== 0) return rankDiff;
        return compareTopLevelTasks(a, b, 'number_desc');
      }
      return compareTopLevelTasks(a, b, sortMode);
    });
  }, [scopedDefects, severityFilter, query, agentNameMap, sortMode]);

  const hasLocalFilter = severityFilter !== 'all' || !!query.trim();

  const columns: ColumnsType<TaskDto> = [
    {
      title: '编号',
      key: 'displayKey',
      width: 106,
      render: (_, record) => (
        <span
          data-task-display-key
          style={{
            fontFamily: "'Cascadia Code', 'Fira Code', 'JetBrains Mono', monospace",
            fontSize: 12,
            fontWeight: 600,
            color: 'var(--pudding-chat-text)',
            whiteSpace: 'nowrap',
          }}
        >
          {formatTaskDisplayKey(record)}
        </span>
      ),
    },
    {
      title: '严重度',
      key: 'defectSeverity',
      width: 108,
      render: (_, record) =>
        record.defectSeverity ? (
          <DefectSeverityBadge severity={record.defectSeverity} />
        ) : (
          <Tag style={{ margin: 0 }}>未分级</Tag>
        ),
    },
    {
      title: 'Bug 标题与关联任务',
      key: 'title',
      render: (_, record) => {
        const parent = record.parentTaskId ? tasksById.get(record.parentTaskId) : undefined;
        const moduleName = record.moduleId ? modulesById.get(record.moduleId) : undefined;
        return (
          <div style={{ display: 'flex', flexDirection: 'column', gap: 4 }}>
            <div style={{ display: 'flex', alignItems: 'center', gap: 6, flexWrap: 'wrap' }}>
              <span
                style={{
                  display: 'inline-flex',
                  alignItems: 'center',
                  padding: '0 5px',
                  height: 18,
                  lineHeight: '18px',
                  fontSize: 11,
                  fontWeight: 700,
                  borderRadius: 4,
                  background: '#cf1322',
                  color: '#ffffff',
                  flexShrink: 0,
                }}
              >
                BUG
              </span>
              <button
                type="button"
                data-task-open
                onClick={() => onOpenTask(record)}
                style={{
                  border: 0,
                  padding: 0,
                  background: 'none',
                  cursor: 'pointer',
                  textAlign: 'left',
                  fontWeight: 600,
                  color: 'var(--pudding-chat-text)',
                  overflowWrap: 'anywhere',
                }}
              >
                {record.title}
              </button>
            </div>
            {(record.parentTaskId || moduleName) && (
              <div style={{ display: 'flex', alignItems: 'center', gap: 6, flexWrap: 'wrap', fontSize: 12 }}>
                {record.parentTaskId && (
                  <button
                    type="button"
                    onClick={() => {
                      if (parent) onOpenTask(parent);
                      else onOpenTaskById?.(record.parentTaskId!);
                    }}
                    style={{
                      display: 'inline-flex',
                      alignItems: 'center',
                      gap: 4,
                      padding: '1px 7px',
                      borderRadius: 999,
                      border: '1px solid var(--pudding-chat-border)',
                      background: 'var(--pudding-chat-bg)',
                      color: 'var(--pudding-chat-accent)',
                      fontSize: 11.5,
                      cursor: 'pointer',
                    }}
                  >
                    关联 {parent ? `${formatTaskDisplayKey(parent)} ${parent.title}` : `#${record.parentTaskId.slice(0, 8)}`}
                  </button>
                )}
                {moduleName && <Tag style={{ margin: 0, fontSize: 11 }}>{moduleName}</Tag>}
              </div>
            )}
          </div>
        );
      },
    },
    {
      title: '状态',
      key: 'status',
      width: 150,
      render: (_, record) => {
        const info = progress(record, latest?.get(record.taskId));
        return (
          <Space size={6} wrap>
            <PuddingStatusBadge tone={statusTone(record.status)}>
              {TASK_STATUS_LABELS[record.status]}
            </PuddingStatusBadge>
            {info.label && info.label !== TASK_STATUS_LABELS[record.status] && (
              <Text type="secondary" style={{ fontSize: 12 }}>
                {info.label}
              </Text>
            )}
          </Space>
        );
      },
    },
    {
      title: '指派人',
      key: 'assignee',
      width: 165,
      ellipsis: true,
      render: (_, record) => {
        const owner = executor(record, (id) => agentNameMap?.[id] || id);
        return (
          <Tooltip title={owner.label}>
            <span>{owner.label}</span>
          </Tooltip>
        );
      },
    },
    {
      title: '创建时间',
      key: 'createdAt',
      width: 145,
      render: (_, record) => formatCreated(record.createdAtUtc),
    },
  ];

  return (
    <section
      aria-label="缺陷管理工作台"
      data-testid="defect-workbench"
      style={{
        display: 'flex',
        flexDirection: 'column',
        gap: 10,
        height: '100%',
        minHeight: 0,
      }}
    >
      {/* 顶部工具栏：范围切换 + 搜索 + 排序 + 快速提 Bug */}
      <div
        style={{
          display: 'flex',
          alignItems: 'center',
          justifyContent: 'space-between',
          gap: 10,
          flexWrap: 'wrap',
        }}
      >
        <Space size={8} wrap>
          <Segmented
            size="small"
            aria-label="缺陷状态范围"
            value={scope}
            onChange={(value) => setScope(value as DefectScope)}
            options={[
              { value: 'open', label: `未闭环 ${openCount}` },
              { value: 'closed', label: `已闭环 ${closedCount}` },
              { value: 'all', label: `全部缺陷 ${allDefects.length}` },
            ]}
          />
          <Input
            size="small"
            allowClear
            prefix={<SearchOutlined />}
            style={{ width: 250 }}
            value={query}
            onChange={(e) => setQuery(e.target.value)}
            aria-label="搜索缺陷"
            placeholder="按编号（如 #256）或 Bug 标题筛选"
          />
        </Space>

        <Space size={8} wrap>
          <Select<DefectSortMode>
            size="small"
            aria-label="缺陷排序方式"
            style={{ width: 145 }}
            value={sortMode}
            onChange={setSortMode}
            options={DEFECT_SORT_OPTIONS}
          />
          {!readOnly && (
            <Button
              size="small"
              type="primary"
              danger
              icon={<PlusOutlined />}
              data-testid="defect-workbench-quick-bug"
              onClick={() => onQuickBug(severityFilter === 'all' ? undefined : severityFilter)}
            >
              快速提 Bug
            </Button>
          )}
        </Space>
      </div>

      {/* 严重度快速筛选条 */}
      <div
        role="group"
        aria-label="按严重度快速筛选"
        style={{
          display: 'flex',
          alignItems: 'center',
          gap: 8,
          flexWrap: 'wrap',
          padding: '6px 10px',
          borderRadius: 8,
          background: 'var(--pudding-chat-bg)',
          border: '1px solid var(--pudding-chat-border)',
        }}
      >
        <Space size={5}>
          <BugOutlined style={{ color: '#cf1322' }} />
          <Text strong style={{ fontSize: 12.5 }}>
            严重度筛选
          </Text>
        </Space>
        <button
          type="button"
          aria-pressed={severityFilter === 'all'}
          onClick={() => setSeverityFilter('all')}
          style={{
            padding: '2px 10px',
            borderRadius: 999,
            fontSize: 12,
            cursor: 'pointer',
            border: severityFilter === 'all' ? '1px solid #cf1322' : '1px solid var(--pudding-chat-border)',
            background: severityFilter === 'all' ? '#cf1322' : 'var(--pudding-chat-surface)',
            color: severityFilter === 'all' ? '#ffffff' : 'var(--pudding-chat-text)',
            fontWeight: severityFilter === 'all' ? 600 : 400,
          }}
        >
          全部 {scopedDefects.length}
        </button>
        {TASK_DEFECT_SEVERITY_WIRES.map((sev) => {
          const meta = DEFECT_SEVERITY_META[sev];
          const active = severityFilter === sev;
          return (
            <button
              key={sev}
              type="button"
              data-testid={`defect-severity-filter-${sev}`}
              aria-pressed={active}
              onClick={() => setSeverityFilter(active ? 'all' : sev)}
              style={{
                padding: '2px 10px',
                borderRadius: 999,
                fontSize: 12,
                cursor: 'pointer',
                border: `1px solid ${active ? meta.tagColor : meta.borderColor}`,
                background: active ? meta.tagColor : meta.bgColor,
                color: active ? '#ffffff' : meta.textColor,
                fontWeight: active ? 600 : 500,
              }}
            >
              {meta.label} {severityCounts[sev]}
            </button>
          );
        })}
        {hasLocalFilter && (
          <Button
            type="link"
            size="small"
            onClick={() => {
              setSeverityFilter('all');
              setQuery('');
            }}
          >
            重置筛选
          </Button>
        )}
      </div>

      {/* Bug 专属表格 */}
      <div
        data-testid="defect-table-scroll-host"
        style={{ flex: '1 1 auto', minHeight: 240, overflow: 'auto' }}
      >
        <PuddingDataTable<TaskDto>
          rowKey="taskId"
          columns={columns}
          dataSource={visibleDefects}
          loading={loading || loadingMore}
          pagination={false}
          emptyText={
            hasLocalFilter ? (
              <Space direction="vertical" size={6}>
                <Text type="secondary">当前筛选条件下没有匹配的缺陷</Text>
                <Button
                  size="small"
                  onClick={() => {
                    setSeverityFilter('all');
                    setQuery('');
                  }}
                >
                  重置筛选
                </Button>
              </Space>
            ) : (
              <Space direction="vertical" size={6}>
                <Text type="secondary">
                  {scope === 'open'
                    ? '当前没有未闭环的缺陷'
                    : scope === 'closed'
                      ? '暂无已闭环的缺陷'
                      : '当前工作区还没有记录缺陷'}
                </Text>
                {!readOnly && (
                  <Button
                    size="small"
                    type="primary"
                    danger
                    icon={<PlusOutlined />}
                    onClick={() => onQuickBug()}
                  >
                    快速提 Bug
                  </Button>
                )}
              </Space>
            )
          }
        />
      </div>
    </section>
  );
};

export default DefectWorkbenchView;
