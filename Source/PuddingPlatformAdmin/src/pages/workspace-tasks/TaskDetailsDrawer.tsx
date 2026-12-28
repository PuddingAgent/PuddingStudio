import { ResponsiveModal as Modal } from '@/components/ResponsiveOverlay';
import { GitButton } from '@/components/git/GitButton';
import { Subtasks } from './Subtasks';
import { DefectBadges, formatTaskDisplayKey } from '@/components/tasks/taskDisplay';
import { TaskStageRoom } from '@/components/tasks/TaskStageRoom';
import type { InboxReview } from '@/components/tasks/useTaskInbox';
import { errorContent } from '@/components/RecoveryMessage';
import { plainText, systemLabel } from '@/taskPresentation';
import {
  ApartmentOutlined,
  CheckOutlined,
  CopyOutlined,
  DeleteOutlined,
  EditOutlined,
  PlayCircleOutlined,
  RedoOutlined,
  ThunderboltOutlined,
} from '@ant-design/icons';
import {
  App,
  Button,
  Collapse,
  Alert,
  Spin,
  Input,
  Progress,
  Segmented,
  Select,
  Space,
  Tabs,
  Tag,
  Tooltip,
  Typography,
} from 'antd';
import React, { useEffect, useState } from 'react';
import dayjs from 'dayjs';
import { PuddingStatusBadge } from '@/components';
import type { PuddingStatusTone } from '@/components';
import {
  deleteTask,
  updateTask,
  type WorkspaceAgentDto,
} from '@/services/platform/api';
import { taskPosts } from '@/components/tasks/taskPosts';
import { TaskAuthor } from '@/components/tasks/TaskAuthor';
import { Attachment, usePosts } from '@/components/tasks/TaskThread';
import { TaskOwnerPanel } from '../chat/studio/TaskOwnerPanel';
import { PinnedReceipt } from '@/components/tasks/DeliveryReceipt';
import { TaskDeliverableManifestPanel } from '@/components/tasks/TaskDeliverableManifestPanel';
import { DeliverableProvider } from '../chat/documents/DeliverableProvider';
import { TaskConclusionActions } from '@/components/TaskConclusionActions';
import { progress } from '@/components/tasks/taskProgress';
import { executor } from '@/services/platform/taskExecution';
import { useTaskBoardStyles } from './styles';
import { TaskChecklist, TaskConversion } from './TaskReviewTools';
import { TaskEventTimeline } from './TaskEventTimeline';
import { TaskConflictDetails } from './TaskConflicts';
import { TaskExecutionLink } from './TaskExecutionLink';
import { TaskMarkdown } from './TaskMarkdown';
import {
  canApplyCommand,
  parseTaskError,
  TASK_EXECUTION_WINDOW_LABELS,
  TASK_PRIORITY_LABELS,
  TASK_STATUS_LABELS,
  type TaskCommandWire,
  type TaskDto,
  type TaskEventWatchEvent,
  type TaskStatusWire,
} from './types';

const { Text } = Typography;
const { TextArea } = Input;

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
  return parsed.isValid() ? parsed.format('YYYY-MM-DD HH:mm:ss') : value;
}

export interface TaskDetailsDrawerProps {
  readOnly?: boolean;
  open: boolean;
  workspaceId: string;
  task: TaskDto | null;
  review?: InboxReview;
  onRefreshReview?: () => void;
  events: TaskEventWatchEvent[];
  onRelated?: (task: TaskDto) => void;
  navigate?: (delta: -1 | 1) => void;
  agentNameMap?: Record<string, string>;
  agents?: WorkspaceAgentDto[];
  onClose: () => void;
  onEdit: (task: TaskDto) => void;
  onOpenPipeline?: (task: TaskDto) => void;
  onRunNow?: (task: TaskDto) => void;
  onCommand: (task: TaskDto, command: TaskCommandWire) => void;
  onDeleted: (taskId: string) => void;
  /** 状态流转成功后回调（携带 updateTask 返回的最新 TaskDto，供父层刷新列与选中态）。 */
  onChanged: (task: TaskDto) => void;
}

/**
 * 任务详情抽屉：
 * 标题与状态摘要 → 阻塞/失败提醒 → Markdown 描述与验收标准 →
 * 执行与调度属性网格 → 状态流转 → 评论/备注 → 事件时间线 & 审计元数据 → 危险区。
 */
export const TaskDetailsDrawer: React.FC<TaskDetailsDrawerProps> = props => (
  <TaskDetails key={JSON.stringify([props.workspaceId, props.task?.taskId])} {...props} />
);

function DetailFrame({ navigate, extra, children, open, onClose }: React.PropsWithChildren<
  Pick<TaskDetailsDrawerProps, 'navigate' | 'open' | 'onClose'> & { extra: React.ReactNode }
>) {
  return (
    <Modal
      open={open}
      onCancel={onClose}
      footer={null}
      centered
      destroyOnHidden
      width="min(1040px, 94vw)"
      aria-label="任务详情"
      styles={{
        body: {
          maxHeight: '78dvh',
          overflowY: 'auto',
          paddingTop: 8,
        },
      }}
      title={
        <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 12, paddingRight: 28, flexWrap: 'wrap' }}>
          <span>任务详情</span>
          <Space size={6} wrap>
            {navigate && (
              <>
                <Button size="small" onClick={() => navigate(-1)}>↑ 上一单</Button>
                <Button size="small" onClick={() => navigate(1)}>↓ 下一单</Button>
              </>
            )}
            {extra}
          </Space>
        </div>
      }
    >
      {children}
    </Modal>
  );
}

const TaskDetails: React.FC<TaskDetailsDrawerProps> = ({
  open,
  readOnly,
  workspaceId,
  task,
  review,
  onRefreshReview,
  events,
  navigate,
  onRelated,
  agentNameMap,
  agents,
  onClose,
  onEdit,
  onOpenPipeline,
  onRunNow,
  onCommand,
  onDeleted,
  onChanged,
}) => {
  const { modal, message } = App.useApp();
  const { styles, cx } = useTaskBoardStyles();

  const [transitionTarget, setTransitionTarget] = useState<
    TaskStatusWire | undefined
  >(undefined);
  const [transitionNote, setTransitionNote] = useState('');
  const [transitioning, setTransitioning] = useState(false);
  const api = React.useMemo(() => taskPosts(workspaceId, task?.taskId ?? ''), [workspaceId, task?.taskId]);
  const thread = usePosts(api, open && !!task);
  const comments = thread.posts;
  const input = React.useRef<React.ComponentRef<typeof Input>>(null);
  const [commentText, setCommentText] = useState('');
  const [commentSubmitting, setCommentSubmitting] = useState(false);
  const [descriptionView, setDescriptionView] = useState<'rendered' | 'raw'>(
    'rendered',
  );
  const [copiedId, setCopiedId] = useState(false);
  const [copiedDesc, setCopiedDesc] = useState(false);

  // 打开/切换任务时重置流转表单。
  useEffect(() => {
    setTransitionTarget(undefined);
    setTransitionNote('');
    setCommentText('');
    setDescriptionView('rendered');
    setCopiedId(false);
    setCopiedDesc(false);
  }, [open, task?.taskId, workspaceId]);

  const handleCopyText = async (
    text: string,
    onFlag: (value: boolean) => void,
    successText: string,
  ) => {
    try {
      await navigator.clipboard.writeText(text);
      onFlag(true);
      message.success(successText);
      window.setTimeout(() => onFlag(false), 1500);
    } catch {
      message.warning('当前环境不支持自动复制');
    }
  };

  const handleDelete = () => {
    if (!task) return;
    modal.confirm({
      title: '删除该任务？',
      content:
        '无历史 Backlog 任务将永久删除，不可恢复；其余任务将归档（软删除，保留审计历史）。',
      okText: '删除',
      okType: 'danger',
      cancelText: '取消',
      onOk: async () => {
        try {
          const result = await deleteTask(workspaceId, task.taskId);
          if (result.action === 'archived') {
            message.success('已归档（软删除）');
          } else {
            message.success('已删除');
          }
          onDeleted(task.taskId);
          onClose();
        } catch (error) {
          message.error(errorContent(error, '删除失败'));
        }
      },
    });
  };

  // 状态流转：只消费 allowedTransitions，不实现任何状态机（ADR-073 §6 不变量）。
  const handleTransition = async () => {
    if (!task || !transitionTarget || transitionTarget === 'Completed' || transitionTarget === 'Closed') return;
    const from = task.status;
    const to = transitionTarget;
    const note = transitionNote.trim();
    setTransitioning(true);
    try {
      const updated = await updateTask(workspaceId, task.taskId, {
        expectedVersion: task.version,
        status: to,
      });
      onChanged(updated);
      setTransitionTarget(undefined);
      setTransitionNote('');
      if (note) {
        try {
          thread.append(await api.publish({ content: `状态 ${from}→${to}：${note}` }));
        } catch {
          setCommentText(old => [old, note].filter(Boolean).join(' '));
          message.warning('状态已更新，备注未发出。请在讨论区重新发送。');
          return;
        }
      }
      message.success('状态已更新');
    } catch (error) {
      const parsed = parseTaskError(error);
      if (parsed.body?.code === 'task.version_conflict') {
        message.error('任务已被他人更新，请刷新后重试');
      } else {
        message.error(errorContent(error, '流转失败'));
      }
    } finally {
      setTransitioning(false);
    }
  };

  const handleAddComment = async () => {
    if (!task) return;
    const content = commentText.trim();
    if (!content || commentSubmitting) return;
    setCommentSubmitting(true);
    try {
      thread.append(await api.publish({ content }));
      setCommentText('');
      message.success('留言已发送');
    } catch (error) {
      message.error(errorContent(error, '留言未发出，请重试'));
    } finally {
      setCommentSubmitting(false);
    }
  };

  const transitionOptions = task
    ? task.allowedTransitions.filter((s) => s !== 'Completed' && s !== 'Closed').map((status) => ({
        value: status,
        label: TASK_STATUS_LABELS[status],
      }))
    : [];

  const preferredAgentLabel = task?.preferredAgentId
    ? agentNameMap?.[task.preferredAgentId] || task.preferredAgentId
    : null;

  return (
    <DetailFrame
      navigate={navigate}
      open={open}
      onClose={onClose}
      extra={
        task ? (
          <Space size={8} wrap>
            {task.status === 'Blocked' && (
              <Button
                type="primary"
                icon={<PlayCircleOutlined />}
                disabled={readOnly} onClick={() => onCommand(task, 'Resume')}
              >
                恢复
              </Button>
            )}
            {task.status === 'Failed' && (
              <Button
                type="primary"
                icon={<RedoOutlined />}
                disabled={readOnly} onClick={() => onCommand(task, 'Reopen')}
              >
                重新打开
              </Button>
            )}
            {onRunNow && canApplyCommand(task.status, 'RunNow') && (
              <Button
                type="primary"
                icon={<ThunderboltOutlined />}
                disabled={readOnly} onClick={() => onRunNow(task)}
              >
                执行
              </Button>
            )}
            {onOpenPipeline && (
              <Button
                icon={<ApartmentOutlined />}
                onClick={() => onOpenPipeline(task)}
              >
                流水线
              </Button>
            )}
            <TaskConclusionActions disabled={readOnly} key={task.taskId} workspaceId={workspaceId} task={task} onChanged={onChanged} />
            {!readOnly && (
              <Button icon={<EditOutlined />} onClick={() => onEdit(task)}>
                编辑
              </Button>
            )}
          </Space>
        ) : null
      }
    >
      {!task ? (
        <Text type="secondary">未选择任务</Text>
      ) : (
        <div className={styles.detailRoot}>
          {open && <TaskStageRoom key={review ? 'inbox' : 'direct'} workspace={workspaceId} task={task} agents={agents ?? []}
            review={review} onRefreshReview={onRefreshReview}
            readOnly={readOnly} revision={events.at(-1)?.sequence} onChanged={onChanged} />}
          {/* ── 头部摘要：完整标题 + 状态/优先级/列/ID 徽标 ────────────── */}
          <div className={styles.detailHero}>
            {!readOnly && onRelated && <TaskConversion workspace={workspaceId} task={task} onOpen={onRelated} onChanged={onChanged} />}
            <h2 className={styles.detailTitle}>{task.title}</h2>
            {task.closeDecision?.startsWith('closed: ') && <p>关闭原因 · {task.closeDecision.slice(8)}</p>}
            <div className={styles.detailBadgeRow}>
              <GitButton workspaceId={workspaceId} task={task} readOnly={readOnly} agentName={id => agentNameMap?.[id] || id} />
              <DefectBadges
                workItemKind={task.workItemKind}
                defectSeverity={task.defectSeverity}
              />
              <Tag
                color={PRIORITY_COLORS[task.priority]}
                style={{ marginInlineEnd: 0, fontWeight: 600 }}
              >
                {TASK_PRIORITY_LABELS[task.priority]}
              </Tag>
              <PuddingStatusBadge tone={statusTone(task.status)}>
                {progress(task).label}
              </PuddingStatusBadge>
              <Tag style={{ marginInlineEnd: 0 }}>
                {executor(task, (id) => agentNameMap?.[id] || id).label}
              </Tag>
              <Tag
                color={task.autoDispatchEnabled ? 'purple' : 'default'}
                style={{ marginInlineEnd: 0 }}
              >
                {task.autoDispatchEnabled ? '自动调度' : '手动调度'}
              </Tag>
              <Tag style={{ marginInlineEnd: 0 }}>
                {systemLabel(task.taskType, '常规任务')}
              </Tag>
              <Tooltip title={`点击复制编号 ${formatTaskDisplayKey(task)}（ID：${task.taskId}）`}>
                <button
                  type="button"
                  data-task-display-key
                  className={styles.detailIdChip}
                  onClick={() =>
                    handleCopyText(
                      formatTaskDisplayKey(task),
                      setCopiedId,
                      '已复制任务编号',
                    )
                  }
                >
                  {copiedId ? <CheckOutlined /> : <CopyOutlined />}
                  <span>{formatTaskDisplayKey(task)}</span>
                </button>
              </Tooltip>
              <Text type="secondary" style={{ fontSize: 12 }}>
                v{task.version}
              </Text>
            </div>
          </div>

          {/* ── 阻塞 / 失败高亮提示条 ──────────────────────────────────── */}
          {task.status === 'Blocked' && (
            <div className={styles.detailAlertBox} role="alert">
              <div className={styles.detailAlertContent}>
                <div className={styles.detailAlertTitle}>
                  任务已阻塞
                </div>
                <div className={styles.detailAlertReason}>
                  {errorContent({ code: task.blockerKind, message: task.blockerReason }, '需要人工检查或恢复后继续。')}
                </div>
              </div>
              <Button
                size="small"
                type="primary"
                disabled={readOnly} onClick={() => onCommand(task, 'Resume')}
              >
                恢复任务
              </Button>
            </div>
          )}

          {task.status === 'Failed' && (
            <div className={styles.detailAlertBox} role="alert">
              <div className={styles.detailAlertContent}>
                <div className={styles.detailAlertTitle}>
                  任务已失败
                </div>
                <div className={styles.detailAlertReason}>
                  {errorContent({ code: task.failureCode, message: task.failureReason }, '执行失败，可重新打开重试。')}
                </div>
              </div>
              <Button
                size="small"
                type="primary"
                disabled={readOnly} onClick={() => onCommand(task, 'Reopen')}
              >
                重新打开
              </Button>
            </div>
          )}

          {open && <TaskConflictDetails workspace={workspaceId} task={task} />}

          <Tabs
            defaultActiveKey="overview"
            size="small"
            items={[
              {
                key: 'overview',
                label: '概述与验收',
                children: (
                  <div style={{ display: 'flex', flexDirection: 'column', gap: 14 }}>

          {open && onRelated && <Subtasks task={task} names={agentNameMap} readOnly={readOnly}
            onOpen={onRelated} onChanged={onChanged} />}

          {/* ── 进度条（有进度时展示） ─────────────────────────────────── */}
          {(typeof task.progressPercent === 'number' || task.progressSummary) && (
            <div className={styles.sectionCard}>
              <div className={styles.sectionHeader} style={{ marginBottom: 6 }}>
                <span className={styles.sectionTitle}>执行进度</span>
                {typeof task.progressPercent === 'number' && (
                  <Text strong style={{ fontSize: 12 }}>
                    {task.progressPercent}%
                  </Text>
                )}
              </div>
              {typeof task.progressPercent === 'number' && (
                <Progress
                  percent={Math.max(0, Math.min(100, task.progressPercent))}
                  size="small"
                  showInfo={false}
                  status={
                    task.status === 'Failed' || task.status === 'Blocked'
                      ? 'exception'
                      : task.status === 'Completed'
                        ? 'success'
                        : 'active'
                  }
                />
              )}
              {task.progressSummary && (
                <Text
                  type="secondary"
                  style={{ display: 'block', fontSize: 12.5, marginTop: 4 }}
                >
                  {plainText(task.progressSummary)}
                </Text>
              )}
            </div>
          )}

          {/* ── 任务描述（Markdown 渲染 + 原文切换） ───────────────────── */}
          <div className={styles.sectionCardSurface}>
            <div className={styles.sectionHeader}>
              <span className={styles.sectionTitle}>任务描述</span>
              {task.description?.trim() && (
                <Space size={6}>
                  <Segmented
                    size="small"
                    value={descriptionView}
                    onChange={(value) =>
                      setDescriptionView(value as 'rendered' | 'raw')
                    }
                    options={[
                      { label: '渲染', value: 'rendered' },
                      { label: '原文', value: 'raw' },
                    ]}
                  />
                  <Tooltip title="复制描述 Markdown">
                    <Button
                      size="small"
                      type="text"
                      icon={copiedDesc ? <CheckOutlined /> : <CopyOutlined />}
                      aria-label="复制描述"
                      onClick={() =>
                        handleCopyText(
                          task.description ?? '',
                          setCopiedDesc,
                          '已复制任务描述',
                        )
                      }
                    />
                  </Tooltip>
                </Space>
              )}
            </div>
            {descriptionView === 'raw' && task.description?.trim() ? (
              <pre className={styles.rawMarkdownPre}>{task.description}</pre>
            ) : (
              <TaskMarkdown content={task.description} emptyText="暂无任务描述" />
            )}
          </div>

          {/* ── 验收标准（Markdown 渲染） ──────────────────────────────── */}
          <div className={styles.sectionCardSurface}>
            <div className={styles.sectionHeader}>
              <span className={styles.sectionTitle}>验收标准</span>
            </div>
            <TaskMarkdown
              content={task.acceptanceCriteria}
              emptyText="暂未填写验收标准"
            />
          </div>

                  </div>
                ),
              },
              ...(open && (task.activeAssignmentId || task.ownerChat) ? [{
                key: 'owner',
                label: '负责人对话',
                children: <TaskOwnerPanel workspaceId={workspaceId} task={task} fullHeight />,
              }] : []),
              {
                key: 'delivery',
                label: '交付与验收',
                children: (
                  <div style={{ display: 'flex', flexDirection: 'column', gap: 14 }}>
                    {open && ['Ready', 'InProgress', 'NeedsReview', 'Completed', 'Archived'].includes(task.status) && (
                      <PinnedReceipt workspace={workspaceId} task={task} name={id => agentNameMap?.[id] || id} />
                    )}
                    {open && (
                      <DeliverableProvider workspaceId={workspaceId} key={task.version}>
                        <TaskDeliverableManifestPanel
                          workspaceId={workspaceId}
                          taskId={task.taskId}
                          api={api}
                          renderConclusion={text => <TaskMarkdown content={text} compact />}
                        />
                      </DeliverableProvider>
                    )}
                    {open && <TaskChecklist readOnly={readOnly} workspace={workspaceId} taskId={task.taskId} />}
                  </div>
                ),
              },
              {
                key: 'meta',
                label: '属性与流转',
                children: (
                  <div style={{ display: 'flex', flexDirection: 'column', gap: 14 }}>
          {/* ── 执行与调度属性网格 ─────────────────────────────────────── */}
          <div className={styles.sectionCard}>
            <div className={styles.sectionHeader}>
              <span className={styles.sectionTitle}>执行与调度属性</span>
            </div>
            <div className={styles.metaGrid}>
              <div className={styles.metaCell}>
                <span className={styles.metaLabel}>偏好智能体</span>
                <span className={styles.metaValue}>
                  {preferredAgentLabel ? (
                    <Tooltip title={task.preferredAgentId}>
                      <span>{preferredAgentLabel}</span>
                    </Tooltip>
                  ) : (
                    '—'
                  )}
                </span>
              </div>
              <div className={styles.metaCell}>
                <span className={styles.metaLabel}>执行窗口</span>
                <span className={styles.metaValue}>
                  {TASK_EXECUTION_WINDOW_LABELS[task.executionWindow]}
                </span>
              </div>
              <div className={styles.metaCell}>
                <span className={styles.metaLabel}>自动调度</span>
                <span className={styles.metaValue}>
                  <Tag
                    color={task.autoDispatchEnabled ? 'green' : 'default'}
                    style={{ marginInlineEnd: 0 }}
                  >
                    {task.autoDispatchEnabled ? '已纳入候选集' : '未纳入候选集'}
                  </Tag>
                </span>
              </div>
              <div className={styles.metaCell}>
                <span className={styles.metaLabel}>兼容智能体回退</span>
                <span className={styles.metaValue}>
                  {task.allowAgentFallback ? '允许' : '禁止'}
                </span>
              </div>
              <div className={styles.metaCell}>
                <span className={styles.metaLabel}>Provider / Model</span>
                <span className={styles.metaValue}>
                  {task.requiredProviderId || task.requiredModelId
                    ? `${task.requiredProviderId ?? '*'} / ${task.requiredModelId ?? '*'}`
                    : '—'}
                </span>
              </div>
              <div className={styles.metaCell}>
                <span className={styles.metaLabel}>排序序号</span>
                <span className={styles.metaValue}>{task.sortOrder}</span>
              </div>
              <div className={styles.metaCell}>
                <span className={styles.metaLabel}>最早可执行</span>
                <span className={styles.metaValue}>
                  {formatUtc(task.notBeforeUtc)}
                </span>
              </div>
              <div className={styles.metaCell}>
                <span className={styles.metaLabel}>截止时间</span>
                <span className={styles.metaValue}>
                  {formatUtc(task.dueAtUtc)}
                </span>
              </div>
              {task.nextEligibleAtUtc && (
                <div className={styles.metaCell}>
                  <span className={styles.metaLabel}>下次可派发</span>
                  <span className={styles.metaValue}>
                    {formatUtc(task.nextEligibleAtUtc)}
                  </span>
                </div>
              )}
              <div className={cx(styles.metaCell, styles.metaCellFull)}>
                <span className={styles.metaLabel}>所需能力</span>
                <span className={styles.metaValue}>
                  {(task.requiredCapabilityIds?.length ?? 0) > 0
                    ? task.requiredCapabilityIds?.map((capability) => (
                        <Tag key={capability} style={{ marginBottom: 4 }}>
                          {capability}
                        </Tag>
                      ))
                    : '—'}
                </span>
              </div>
              <div className={cx(styles.metaCell, styles.metaCellFull)}>
                <span className={styles.metaLabel}>活跃 Assignment</span>
                <span className={styles.metaValue}>
                  <TaskExecutionLink task={task} />
                </span>
              </div>
            </div>
          </div>

          {/* ── 状态流转（F-3）：只消费 allowedTransitions，空列表 fail-closed ── */}
          <div className={styles.sectionCard}>
            <div className={styles.sectionHeader}>
              <span className={styles.sectionTitle}>状态流转</span>
              <Text type="secondary" style={{ fontSize: 12 }}>
                当前状态：{TASK_STATUS_LABELS[task.status]}
              </Text>
            </div>
            <Space direction="vertical" style={{ width: '100%' }} size={8}>
              {transitionOptions.length === 0 ? (
                <Text type="secondary" style={{ fontSize: 12 }}>
                  无可迁移状态
                </Text>
              ) : (
                <Select
                  style={{ width: '100%' }}
                  aria-label="目标状态"
                  placeholder="选择目标状态"
                  value={transitionTarget}
                  onChange={(value) =>
                    setTransitionTarget(value as TaskStatusWire)
                  }
                  options={transitionOptions}
                />
              )}
              <TextArea
                rows={2}
                placeholder="流转备注（可选）"
                value={transitionNote}
                onChange={(e) => setTransitionNote(e.target.value)}
              />
              <div>
                <Button
                  type="primary"
                  loading={transitioning}
                  disabled={
                    readOnly || !transitionTarget || transitionOptions.length === 0
                  }
                  onClick={handleTransition}
                  data-testid="transition-submit"
                >
                  流转
                </Button>
              </div>
            </Space>
          </div>

                  </div>
                ),
              },
              {
                key: 'discussion',
                label: comments.length ? `讨论 (${comments.length})` : '讨论',
                children: (
          <div className={styles.sectionCard}>
            <div className={styles.sectionHeader}>
              <span className={styles.sectionTitle}>讨论</span>
              <Text type="secondary">普通留言不会自动派单或审批。</Text>
            </div>
            {thread.error && (
              <Alert type="warning" message="暂时无法读取讨论。"
                action={<Button onClick={thread.refresh}>重试</Button>} />
            )}
            {thread.busy && <Spin />}
            {thread.more}
            {!thread.busy && !thread.error && !comments.length && (
              <Button type="link" onClick={() => input.current?.focus()}>写第一条留言</Button>
            )}
            <div>
              {comments.map((comment) => (
                <div key={comment.commentId} className={styles.commentItem}>
                  <div className={styles.commentHeader}>
                    <TaskAuthor post={comment} workspaceId={workspaceId} agents={agents} />
                    <Text type="secondary" style={{ fontSize: 11.5 }}>
                      {formatUtc(comment.createdAtUtc)}
                    </Text>
                  </div>
                  {comment.deliverable && <Tag color="green">交付物</Tag>}
                  {comment.content && <TaskMarkdown content={comment.content} compact />}
                  {comment.fileName && <Attachment api={api} post={comment} />}
                </div>
              ))}
            </div>
            <Space.Compact style={{ width: '100%', marginTop: 8 }}>
              <Input
                ref={input}
                disabled={readOnly || commentSubmitting}
                placeholder="写留言…"
                value={commentText}
                onChange={(e) => setCommentText(e.target.value)}
                onPressEnter={handleAddComment}
              />
              <Button
                type="primary"
                loading={commentSubmitting}
                disabled={readOnly || !commentText.trim()}
                onClick={handleAddComment}
                data-testid="comment-submit"
              >
                发送留言
              </Button>
            </Space.Compact>
          </div>

                ),
              },
              {
                key: 'audit',
                label: '记录与危险区',
                children: (
                  <div style={{ display: 'flex', flexDirection: 'column', gap: 14 }}>
          {/* ── 事件时间线（默认折叠） ─────────────────────────────────── */}
          <TaskEventTimeline events={events} />

          {/* ── 审计与系统元信息（默认折叠，保持 Quiet UI） ────────────── */}
          <Collapse
            size="small"
            items={[
              {
                key: 'audit',
                label: '审计与系统信息',
                children: (
                  <div className={styles.metaGrid}>
                    <div className={cx(styles.metaCell, styles.metaCellFull)}>
                      <span className={styles.metaLabel}>完整任务 ID</span>
                      <span
                        className={styles.metaValue}
                        style={{
                          fontFamily:
                            "'Cascadia Code', 'Fira Code', 'JetBrains Mono', monospace",
                          fontSize: 12,
                        }}
                      >
                        {task.taskId}
                      </span>
                    </div>
                    <div className={styles.metaCell}>
                      <span className={styles.metaLabel}>看板列</span>
                      <span className={styles.metaValue}>{task.boardColumn}</span>
                    </div>
                    <div className={styles.metaCell}>
                      <span className={styles.metaLabel}>版本</span>
                      <span className={styles.metaValue}>{task.version}</span>
                    </div>
                    <div className={styles.metaCell}>
                      <span className={styles.metaLabel}>创建者</span>
                      <span className={styles.metaValue}>
                        {task.createdBy ?? '—'}
                      </span>
                    </div>
                    <div className={styles.metaCell}>
                      <span className={styles.metaLabel}>更新者</span>
                      <span className={styles.metaValue}>
                        {task.updatedBy ?? '—'}
                      </span>
                    </div>
                    <div className={styles.metaCell}>
                      <span className={styles.metaLabel}>创建时间</span>
                      <span className={styles.metaValue}>
                        {formatUtc(task.createdAtUtc)}
                      </span>
                    </div>
                    <div className={styles.metaCell}>
                      <span className={styles.metaLabel}>更新时间</span>
                      <span className={styles.metaValue}>
                        {formatUtc(task.updatedAtUtc)}
                      </span>
                    </div>
                    <div className={styles.metaCell}>
                      <span className={styles.metaLabel}>完成时间</span>
                      <span className={styles.metaValue}>
                        {formatUtc(task.completedAtUtc)}
                      </span>
                    </div>
                    <div className={styles.metaCell}>
                      <span className={styles.metaLabel}>失败时间</span>
                      <span className={styles.metaValue}>
                        {formatUtc(task.failedAtUtc)}
                      </span>
                    </div>
                    <div className={styles.metaCell}>
                      <span className={styles.metaLabel}>归档时间</span>
                      <span className={styles.metaValue}>
                        {formatUtc(task.archivedAtUtc)}
                      </span>
                    </div>
                  </div>
                ),
              },
            ]}
          />

          {/* ── 危险区 ─────────────────────────────────────────────────── */}
          <div className={styles.dangerCard}>
            <div>
              <Text type="danger" strong>
                危险区
              </Text>
              <Text
                type="secondary"
                style={{ display: 'block', fontSize: 12, marginTop: 2 }}
              >
                无历史 Backlog 将永久删除；其余任务将归档（保留审计历史）。
              </Text>
            </div>
            <Button disabled={readOnly} danger icon={<DeleteOutlined />} onClick={handleDelete}>
              删除任务
            </Button>
          </div>
                  </div>
                ),
              },
            ]}
          />
        </div>
      )}
    </DetailFrame>
  );
};

export default TaskDetailsDrawer;
