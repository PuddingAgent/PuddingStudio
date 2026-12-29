import {
  ClockCircleOutlined,
  DeleteOutlined,
  EditOutlined,
  EyeOutlined,
  HistoryOutlined,
  PlayCircleOutlined,
  PlusOutlined,
  ReloadOutlined,
} from '@ant-design/icons';
import {
  App,
  Button,
  Empty,
  Popconfirm,
  Space,
  Switch,
  Table,
  Tag,
  Tooltip,
  Typography,
} from 'antd';
import type { ColumnsType } from 'antd/es/table';
import React, { useCallback, useEffect, useMemo, useState } from 'react';
import type { WorkspaceAgentDto } from '@/services/platform/api';
import { listPipelineDefinitions } from '@/services/platform/pipelineApi';
import type { TaskPipelineDefinitionRecord } from '@/services/platform/pipelineTypes';
import {
  deleteWorkspaceSchedule,
  formatScheduleError,
  isTaskSchedulePayload,
  isWorkflowSchedulePayload,
  listWorkspaceSchedules,
  SCHEDULE_HANDLER_COLORS,
  SCHEDULE_HANDLER_LABELS,
  SCHEDULE_RUN_STATUS_META,
  toggleWorkspaceSchedule,
  triggerWorkspaceScheduleNow,
  type WorkspaceScheduleDto,
} from '@/services/platform/schedulesApi';
import { plainText } from '@/taskPresentation';
import {
  DEFAULT_SCHEDULE_TIMEZONE,
  describeCronSchedule,
  formatTimeInTimeZone,
} from './scheduleCron';
import { ScheduleEditorDrawer } from './ScheduleEditorDrawer';
import { ScheduleRunsDrawer } from './ScheduleRunsDrawer';

const { Text } = Typography;

export interface WorkspaceSchedulesViewProps {
  workspaceId: string;
  agents: WorkspaceAgentDto[];
  readOnly?: boolean;
  onJumpToTask?: (taskId: string) => void;
  onJumpToWorkflowRun?: (runId: string) => void;
}

function describeScheduleFailure(schedule: WorkspaceScheduleDto): string | undefined {
  if (!schedule.lastError) return undefined;
  return plainText(schedule.lastError, '最近一次执行失败，请查看运行记录');
}

/** 工作区定时计划列表视图（挂在 /workspace/:id/workflows 顶栏「定时计划」Tab）。 */
export const WorkspaceSchedulesView: React.FC<WorkspaceSchedulesViewProps> = ({
  workspaceId,
  agents,
  readOnly = false,
  onJumpToTask,
  onJumpToWorkflowRun,
}) => {
  const { message } = App.useApp();

  const [loading, setLoading] = useState(true);
  const [schedules, setSchedules] = useState<WorkspaceScheduleDto[]>([]);
  const [definitions, setDefinitions] = useState<TaskPipelineDefinitionRecord[]>([]);
  const [togglingId, setTogglingId] = useState<string | null>(null);
  const [triggeringId, setTriggeringId] = useState<string | null>(null);
  const [deletingId, setDeletingId] = useState<string | null>(null);

  const [editorOpen, setEditorOpen] = useState(false);
  const [editingSchedule, setEditingSchedule] =
    useState<WorkspaceScheduleDto | null>(null);
  const [runsTarget, setRunsTarget] = useState<WorkspaceScheduleDto | null>(null);

  const loadAll = useCallback(async () => {
    setLoading(true);
    try {
      const [scheduleRes, defs] = await Promise.all([
        listWorkspaceSchedules(workspaceId),
        listPipelineDefinitions(workspaceId).catch(() => []),
      ]);
      setSchedules(scheduleRes.items ?? []);
      setDefinitions(defs ?? []);
    } catch (err) {
      message.error(formatScheduleError(err, '加载定时计划失败'));
    } finally {
      setLoading(false);
    }
  }, [workspaceId, message]);

  useEffect(() => {
    void loadAll();
  }, [loadAll]);

  const agentNameMap = useMemo(() => {
    const map = new Map<string, string>();
    for (const agent of agents) {
      map.set(agent.agentId, agent.displayName || agent.name || agent.agentId);
    }
    return map;
  }, [agents]);

  const workflowNameMap = useMemo(() => {
    const map = new Map<string, string>();
    for (const def of definitions) {
      map.set(def.graphId, def.title || def.graphId);
    }
    return map;
  }, [definitions]);

  const enabledCount = useMemo(
    () => schedules.filter((item) => item.isEnabled).length,
    [schedules],
  );

  const handleToggle = async (
    schedule: WorkspaceScheduleDto,
    nextEnabled: boolean,
  ) => {
    setTogglingId(schedule.scheduleId);
    try {
      const updated = await toggleWorkspaceSchedule(
        workspaceId,
        schedule.scheduleId,
        {
          isEnabled: nextEnabled,
          expectedRevision: schedule.revision,
        },
      );
      setSchedules((prev) =>
        prev.map((item) =>
          item.scheduleId === updated.scheduleId ? updated : item,
        ),
      );
      message.success(updated.isEnabled ? '定时计划已启用' : '定时计划已停用');
    } catch (err) {
      message.error(formatScheduleError(err, '切换启停状态失败'));
      void loadAll();
    } finally {
      setTogglingId(null);
    }
  };

  const handleTriggerNow = async (schedule: WorkspaceScheduleDto) => {
    setTriggeringId(schedule.scheduleId);
    try {
      const run = await triggerWorkspaceScheduleNow(
        workspaceId,
        schedule.scheduleId,
      );
      if (run.status === 'dispatched') {
        message.success('已触发试跑，任务或工作流已派发');
      } else if (run.status === 'skipped_concurrent') {
        message.warning('上一轮尚未完成，本次试跑已按防堆积策略跳过');
      } else if (run.status === 'skipped_workspace_unavailable') {
        message.warning('当前工作区暂不可用，本次试跑已跳过');
      } else {
        message.error(
          plainText(run.error, '试跑触发失败，请打开运行记录查看详情'),
        );
      }
      await loadAll();
    } catch (err) {
      message.error(formatScheduleError(err, '立即试跑失败'));
    } finally {
      setTriggeringId(null);
    }
  };

  const handleDelete = async (schedule: WorkspaceScheduleDto) => {
    setDeletingId(schedule.scheduleId);
    try {
      await deleteWorkspaceSchedule(workspaceId, schedule.scheduleId);
      setSchedules((prev) =>
        prev.filter((item) => item.scheduleId !== schedule.scheduleId),
      );
      message.success('定时计划已删除（历史已生成的记录将保留）');
    } catch (err) {
      message.error(formatScheduleError(err, '删除定时计划失败'));
    } finally {
      setDeletingId(null);
    }
  };

  const renderTargetCell = (record: WorkspaceScheduleDto) => {
    const label = SCHEDULE_HANDLER_LABELS[record.handler] ?? '定时任务';
    const color = SCHEDULE_HANDLER_COLORS[record.handler] ?? 'default';

    let targetTitle = '';
    let subText = '';

    if (isTaskSchedulePayload(record.handler, record.payload)) {
      targetTitle = record.payload.title || '未命名任务';
      const preferred = record.payload.preferredAgentId;
      subText = preferred
        ? `智能体：${agentNameMap.get(preferred) ?? preferred}`
        : '智能体：自动分配';
    } else if (isWorkflowSchedulePayload(record.handler, record.payload)) {
      const gid = record.payload.graphId;
      targetTitle = workflowNameMap.get(gid) ?? gid ?? '未指定工作流';
      subText = '自动拉起工作流运行';
    } else {
      targetTitle = '系统内置巡检';
      subText = '由平台统一维护';
    }

    return (
      <Space direction="vertical" size={2}>
        <Space size={6} wrap>
          <Tag color={color} style={{ marginInlineEnd: 0 }}>
            {label}
          </Tag>
          <Text strong style={{ fontSize: 13 }}>
            {targetTitle}
          </Text>
        </Space>
        <Text type="secondary" style={{ fontSize: 12 }}>
          {subText}
        </Text>
      </Space>
    );
  };

  const columns: ColumnsType<WorkspaceScheduleDto> = [
    {
      title: '计划名称',
      dataIndex: 'name',
      key: 'name',
      width: 220,
      render: (_: unknown, record: WorkspaceScheduleDto) => (
        <Space direction="vertical" size={2}>
          <Space size={6} wrap>
            <Text strong>{record.name}</Text>
            {record.handler === 'inspect_house' && (
              <Tag color="default" style={{ marginInlineEnd: 0, fontSize: 11 }}>
                系统保留
              </Tag>
            )}
          </Space>
          {record.description && (
            <Text type="secondary" style={{ fontSize: 12 }}>
              {record.description}
            </Text>
          )}
        </Space>
      ),
    },
    {
      title: '目标类型与对象',
      key: 'target',
      width: 240,
      render: (_: unknown, record: WorkspaceScheduleDto) =>
        renderTargetCell(record),
    },
    {
      title: '周期与时区',
      key: 'cron',
      width: 220,
      render: (_: unknown, record: WorkspaceScheduleDto) => (
        <Space direction="vertical" size={2}>
          <Text style={{ fontSize: 13 }}>
            {describeCronSchedule(record.cronExpression)}
          </Text>
          <Space size={6} wrap>
            <Text type="secondary" style={{ fontSize: 11.5 }}>
              {record.timeZoneId || DEFAULT_SCHEDULE_TIMEZONE}
            </Text>
            <Tag
              style={{
                marginInlineEnd: 0,
                fontSize: 11,
                fontFamily: "'Cascadia Code', 'Fira Code', monospace",
              }}
            >
              {record.cronExpression}
            </Tag>
          </Space>
        </Space>
      ),
    },
    {
      title: '下次执行',
      dataIndex: 'nextRunAtUtc',
      key: 'nextRunAtUtc',
      width: 170,
      render: (_: unknown, record: WorkspaceScheduleDto) =>
        record.isEnabled ? (
          <Text style={{ fontSize: 12.5, fontVariantNumeric: 'tabular-nums' }}>
            {formatTimeInTimeZone(
              record.nextRunAtUtc,
              record.timeZoneId || DEFAULT_SCHEDULE_TIMEZONE,
            )}
          </Text>
        ) : (
          <Text type="secondary">已停用</Text>
        ),
    },
    {
      title: '最近一次结果',
      key: 'lastResult',
      width: 200,
      render: (_: unknown, record: WorkspaceScheduleDto) => {
        if (!record.lastRunStatus) {
          return <Text type="secondary">尚未执行</Text>;
        }
        const meta = SCHEDULE_RUN_STATUS_META[record.lastRunStatus] ?? {
          text: '已记录',
          color: 'default',
        };
        const issueHint = describeScheduleFailure(record);
        const canJumpTask = Boolean(record.lastTaskId && onJumpToTask);
        const canJumpRun = Boolean(
          record.lastWorkflowRunId && onJumpToWorkflowRun,
        );
        const clickable = canJumpTask || canJumpRun;

        const handleJump = () => {
          if (canJumpTask && record.lastTaskId) {
            onJumpToTask?.(record.lastTaskId);
          } else if (canJumpRun && record.lastWorkflowRunId) {
            onJumpToWorkflowRun?.(record.lastWorkflowRunId);
          }
        };

        const statusBadge = clickable ? (
          <Button
            type="link"
            size="small"
            style={{ padding: 0, height: 'auto' }}
            onClick={handleJump}
            data-testid={`schedule-last-result-jump-${record.scheduleId}`}
          >
            <Tag color={meta.color} style={{ cursor: 'pointer', marginInlineEnd: 0 }}>
              {meta.text} · 查看
            </Tag>
          </Button>
        ) : (
          <Tag color={meta.color} style={{ marginInlineEnd: 0 }}>
            {meta.text}
          </Tag>
        );

        return (
          <Space direction="vertical" size={2}>
            {issueHint ? (
              <Tooltip title={issueHint}>{statusBadge}</Tooltip>
            ) : (
              statusBadge
            )}
            {record.lastRunAtUtc && (
              <Text
                type="secondary"
                style={{ fontSize: 11.5, fontVariantNumeric: 'tabular-nums' }}
              >
                {formatTimeInTimeZone(
                  record.lastRunAtUtc,
                  record.timeZoneId || DEFAULT_SCHEDULE_TIMEZONE,
                )}
              </Text>
            )}
          </Space>
        );
      },
    },
    {
      title: '启用',
      key: 'enabled',
      width: 84,
      render: (_: unknown, record: WorkspaceScheduleDto) => {
        const isSystem = record.handler === 'inspect_house';
        if (readOnly || isSystem) {
          return (
            <Tag color={record.isEnabled ? 'green' : 'default'}>
              {record.isEnabled ? '已启用' : '已停用'}
            </Tag>
          );
        }
        return (
          <Switch
            size="small"
            checked={record.isEnabled}
            loading={togglingId === record.scheduleId}
            aria-label={`切换 ${record.name} 启用状态`}
            data-testid={`schedule-toggle-${record.scheduleId}`}
            onChange={(checked) => void handleToggle(record, checked)}
          />
        );
      },
    },
    {
      title: '操作',
      key: 'actions',
      width: 240,
      render: (_: unknown, record: WorkspaceScheduleDto) => {
        const isSystem = record.handler === 'inspect_house';
        const canWrite = !readOnly && !isSystem;
        return (
          <Space size={4} wrap>
            {canWrite && (
              <Button
                size="small"
                type="text"
                icon={<PlayCircleOutlined />}
                loading={triggeringId === record.scheduleId}
                data-testid={`schedule-trigger-${record.scheduleId}`}
                onClick={() => void handleTriggerNow(record)}
              >
                立即试跑
              </Button>
            )}
            <Button
              size="small"
              type="text"
              icon={<HistoryOutlined />}
              data-testid={`schedule-runs-${record.scheduleId}`}
              onClick={() => setRunsTarget(record)}
            >
              运行记录
            </Button>
            {!canWrite && (
              <Button
                size="small"
                type="text"
                icon={<EyeOutlined />}
                data-testid={`schedule-view-${record.scheduleId}`}
                onClick={() => {
                  setEditingSchedule(record);
                  setEditorOpen(true);
                }}
              >
                查看
              </Button>
            )}
            {canWrite && (
              <Button
                size="small"
                type="text"
                icon={<EditOutlined />}
                data-testid={`schedule-edit-${record.scheduleId}`}
                onClick={() => {
                  setEditingSchedule(record);
                  setEditorOpen(true);
                }}
              >
                编辑
              </Button>
            )}
            {canWrite && (
              <Popconfirm
                title="确认删除该定时计划？"
                description="删除后不再定时触发，历史已生成的任务卡和工作流记录会保留。"
                okText="删除"
                cancelText="取消"
                okButtonProps={{ danger: true }}
                onConfirm={() => handleDelete(record)}
              >
                <Button
                  size="small"
                  type="text"
                  danger
                  icon={<DeleteOutlined />}
                  loading={deletingId === record.scheduleId}
                  data-testid={`schedule-delete-${record.scheduleId}`}
                >
                  删除
                </Button>
              </Popconfirm>
            )}
          </Space>
        );
      },
    },
  ];

  return (
    <div
      data-testid="workspace-schedules-view"
      style={{
        height: '100%',
        minHeight: 0,
        display: 'flex',
        flexDirection: 'column',
        gap: 10,
        overflow: 'auto',
      }}
    >
      <div
        style={{
          display: 'flex',
          alignItems: 'center',
          justifyContent: 'space-between',
          gap: 10,
          flexWrap: 'wrap',
          padding: '8px 12px',
          borderRadius: 10,
          background: 'var(--pudding-chat-bg)',
          border: '1px solid var(--pudding-chat-border)',
        }}
      >
        <Space size={8} wrap>
          <ClockCircleOutlined style={{ color: 'var(--pudding-chat-accent)' }} />
          <Text strong>工作区定时计划</Text>
          <Tag style={{ marginInlineEnd: 0 }}>共 {schedules.length} 条</Tag>
          <Tag color="green" style={{ marginInlineEnd: 0 }}>
            已启用 {enabledCount} 条
          </Tag>
          {readOnly && (
            <Text type="secondary" style={{ fontSize: 12 }}>
              当前为只读权限，仅可查看计划与运行记录
            </Text>
          )}
        </Space>

        <Space size={8}>
          <Button
            size="small"
            icon={<ReloadOutlined />}
            loading={loading}
            onClick={() => void loadAll()}
          >
            刷新
          </Button>
          {!readOnly && (
            <Button
              size="small"
              type="primary"
              icon={<PlusOutlined />}
              data-testid="schedules-create-btn"
              onClick={() => {
                setEditingSchedule(null);
                setEditorOpen(true);
              }}
            >
              新建定时计划
            </Button>
          )}
        </Space>
      </div>

      <Table<WorkspaceScheduleDto>
        rowKey="scheduleId"
        size="middle"
        loading={loading}
        dataSource={schedules}
        columns={columns}
        pagination={false}
        scroll={{ x: 1120 }}
        locale={{
          emptyText: (
            <Empty
              image={Empty.PRESENTED_IMAGE_SIMPLE}
              description={
                readOnly
                  ? '当前工作区暂无定时计划'
                  : '暂无定时计划，可点击「新建定时计划」配置周期性任务卡或工作流'
              }
            />
          ),
        }}
        data-testid="workspace-schedules-table"
      />

      <ScheduleEditorDrawer
        open={editorOpen}
        workspaceId={workspaceId}
        schedule={editingSchedule}
        agents={agents}
        definitions={definitions}
        readOnly={readOnly}
        onClose={() => setEditorOpen(false)}
        onSaved={() => {
          void loadAll();
        }}
        onConflictRefresh={() => {
          void loadAll();
        }}
      />

      <ScheduleRunsDrawer
        open={runsTarget !== null}
        workspaceId={workspaceId}
        schedule={runsTarget}
        onClose={() => setRunsTarget(null)}
        onJumpToTask={onJumpToTask}
        onJumpToWorkflowRun={onJumpToWorkflowRun}
      />
    </div>
  );
};

export default WorkspaceSchedulesView;
