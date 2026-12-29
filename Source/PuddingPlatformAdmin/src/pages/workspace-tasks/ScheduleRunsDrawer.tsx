import { ResponsiveDrawer as Drawer } from '@/components/ResponsiveOverlay';
import { ReloadOutlined } from '@ant-design/icons';
import {
  App,
  Button,
  Empty,
  Space,
  Table,
  Tag,
  Typography,
} from 'antd';
import type { ColumnsType } from 'antd/es/table';
import React, { useCallback, useEffect, useState } from 'react';
import {
  formatScheduleError,
  listWorkspaceScheduleRuns,
  SCHEDULE_RUN_STATUS_META,
  SCHEDULE_TRIGGER_MODE_LABELS,
  type WorkspaceScheduleDto,
  type WorkspaceScheduleRunDto,
} from '@/services/platform/schedulesApi';
import { plainText } from '@/taskPresentation';
import {
  DEFAULT_SCHEDULE_TIMEZONE,
  describeCronSchedule,
  formatTimeInTimeZone,
} from './scheduleCron';

const { Text } = Typography;
const RUNS_PAGE_SIZE = 20;

export interface ScheduleRunsDrawerProps {
  open: boolean;
  workspaceId: string;
  schedule: WorkspaceScheduleDto | null;
  onClose: () => void;
  onJumpToTask?: (taskId: string) => void;
  onJumpToWorkflowRun?: (runId: string) => void;
}

function summarizeRunNote(run: WorkspaceScheduleRunDto): string | null {
  if (run.error) {
    return plainText(run.error, '执行遇到异常，请展开查看详情');
  }
  if (run.status === 'skipped_concurrent') {
    return '上一轮触发的任务或工作流尚未结束，已按并发策略跳过';
  }
  if (run.status === 'skipped_workspace_unavailable') {
    return '当前工作区已冻结或不可用，本轮已跳过';
  }
  return null;
}

/** 定时计划运行记录抽屉：展示定时/手动触发历史、状态标签、原因及任务卡/工作流跳转。 */
export const ScheduleRunsDrawer: React.FC<ScheduleRunsDrawerProps> = ({
  open,
  workspaceId,
  schedule,
  onClose,
  onJumpToTask,
  onJumpToWorkflowRun,
}) => {
  const { message } = App.useApp();
  const [loading, setLoading] = useState(false);
  const [runs, setRuns] = useState<WorkspaceScheduleRunDto[]>([]);
  const [total, setTotal] = useState(0);
  const [pageState, setPageState] = useState<{ scheduleId?: string; page: number }>({
    page: 1,
  });

  const page =
    schedule && pageState.scheduleId === schedule.scheduleId
      ? pageState.page
      : 1;

  const loadRuns = useCallback(
    async (targetPage: number) => {
      if (!schedule) return;
      setLoading(true);
      try {
        const offset = (targetPage - 1) * RUNS_PAGE_SIZE;
        const res = await listWorkspaceScheduleRuns(
          workspaceId,
          schedule.scheduleId,
          RUNS_PAGE_SIZE,
          offset,
        );
        setRuns(res.items ?? []);
        setTotal(res.total ?? (res.items?.length ?? 0));
      } catch (err) {
        message.error(formatScheduleError(err, '加载运行记录失败'));
      } finally {
        setLoading(false);
      }
    },
    [workspaceId, schedule, message],
  );

  useEffect(() => {
    if (open && schedule) {
      void loadRuns(page);
    } else if (!open) {
      setRuns([]);
      setTotal(0);
      setPageState({ page: 1 });
    }
  }, [open, schedule, page, loadRuns]);

  const timeZoneId = schedule?.timeZoneId || DEFAULT_SCHEDULE_TIMEZONE;

  const columns: ColumnsType<WorkspaceScheduleRunDto> = [
    {
      title: '触发方式',
      dataIndex: 'triggerMode',
      key: 'triggerMode',
      width: 96,
      render: (mode: WorkspaceScheduleRunDto['triggerMode']) => (
        <Tag color={mode === 'manual' ? 'purple' : 'blue'}>
          {SCHEDULE_TRIGGER_MODE_LABELS[mode] ?? '定时触发'}
        </Tag>
      ),
    },
    {
      title: '计划时间',
      dataIndex: 'scheduledFireTimeUtc',
      key: 'scheduledFireTimeUtc',
      width: 170,
      render: (value: string) => (
        <Text style={{ fontSize: 12.5, fontVariantNumeric: 'tabular-nums' }}>
          {formatTimeInTimeZone(value, timeZoneId)}
        </Text>
      ),
    },
    {
      title: '实际时间',
      dataIndex: 'startedAtUtc',
      key: 'startedAtUtc',
      width: 170,
      render: (value: string) => (
        <Text style={{ fontSize: 12.5, fontVariantNumeric: 'tabular-nums' }}>
          {formatTimeInTimeZone(value, timeZoneId)}
        </Text>
      ),
    },
    {
      title: '状态',
      dataIndex: 'status',
      key: 'status',
      width: 112,
      render: (status: WorkspaceScheduleRunDto['status']) => {
        const meta = SCHEDULE_RUN_STATUS_META[status] ?? {
          text: '未知状态',
          color: 'default',
        };
        return <Tag color={meta.color}>{meta.text}</Tag>;
      },
    },
    {
      title: '关联与说明',
      key: 'target',
      render: (_: unknown, record: WorkspaceScheduleRunDto) => {
        const note = summarizeRunNote(record);
        const taskId = record.taskId;
        const workflowRunId = record.workflowRunId;
        return (
          <Space direction="vertical" size={2} style={{ width: '100%' }}>
            <Space size={6} wrap>
              {taskId && onJumpToTask && (
                <Button
                  type="link"
                  size="small"
                  style={{ padding: 0, height: 'auto' }}
                  data-testid={`schedule-run-jump-task-${record.runId}`}
                  onClick={() => {
                    onJumpToTask(taskId);
                    onClose();
                  }}
                >
                  查看任务卡
                </Button>
              )}
              {workflowRunId && onJumpToWorkflowRun && (
                <Button
                  type="link"
                  size="small"
                  style={{ padding: 0, height: 'auto' }}
                  data-testid={`schedule-run-jump-workflow-${record.runId}`}
                  onClick={() => {
                    onJumpToWorkflowRun(workflowRunId);
                    onClose();
                  }}
                >
                  查看工作流运行
                </Button>
              )}
              {!taskId && !workflowRunId && !note && (
                <Text type="secondary">—</Text>
              )}
            </Space>
            {note && (
              <Text
                type={record.status === 'failed' ? 'danger' : 'secondary'}
                style={{ fontSize: 12 }}
              >
                {note}
              </Text>
            )}
          </Space>
        );
      },
    },
  ];

  return (
    <Drawer
      title={schedule ? `运行记录 · ${schedule.name}` : '运行记录'}
      open={open}
      onClose={onClose}
      width="min(860px, 94vw)"
      extra={
        <Button
          size="small"
          icon={<ReloadOutlined />}
          loading={loading}
          onClick={() => void loadRuns(page)}
        >
          刷新
        </Button>
      }
    >
      {schedule && (
        <div
          style={{
            marginBottom: 12,
            padding: '8px 12px',
            borderRadius: 8,
            background: 'var(--pudding-chat-bg)',
            border: '1px solid var(--pudding-chat-border)',
            display: 'flex',
            justifyContent: 'space-between',
            alignItems: 'center',
            flexWrap: 'wrap',
            gap: 8,
          }}
        >
          <Space size={8} wrap>
            <Text strong>{describeCronSchedule(schedule.cronExpression)}</Text>
            <Text type="secondary">{timeZoneId}</Text>
          </Space>
          <Text type="secondary" style={{ fontSize: 12 }}>
            {runs.length > 0
              ? `当前第 ${(page - 1) * RUNS_PAGE_SIZE + 1}-${(page - 1) * RUNS_PAGE_SIZE + runs.length} 条 / 共 ${total} 条记录`
              : `共 ${total} 条记录`}
          </Text>
        </div>
      )}

      <Table<WorkspaceScheduleRunDto>
        rowKey="runId"
        size="small"
        loading={loading}
        dataSource={runs}
        columns={columns}
        pagination={
          total > RUNS_PAGE_SIZE
            ? {
                current: page,
                pageSize: RUNS_PAGE_SIZE,
                total,
                size: 'small',
                showSizeChanger: false,
                onChange: (nextPage) =>
                  setPageState({
                    scheduleId: schedule?.scheduleId,
                    page: nextPage,
                  }),
              }
            : false
        }
        locale={{
          emptyText: (
            <Empty
              image={Empty.PRESENTED_IMAGE_SIMPLE}
              description="暂无运行记录"
            />
          ),
        }}
        data-testid="schedule-runs-table"
      />
    </Drawer>
  );
};

export default ScheduleRunsDrawer;
