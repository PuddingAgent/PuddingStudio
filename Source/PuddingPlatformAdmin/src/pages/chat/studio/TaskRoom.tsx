import React, { useEffect, useMemo, useState } from 'react';
import { Alert, Button, Modal, Popconfirm, Select, Space } from 'antd';
import {
  ArrowLeftOutlined,
  ApartmentOutlined,
  UserAddOutlined,
  CheckOutlined,
  ReloadOutlined,
} from '@ant-design/icons';
import { assignTask, getTask, updateTask } from '@/services/platform/api';
import {
  TASK_STATUS_LABELS,
  RUN_STATUS_LABELS,
  normalizeRunStatus,
} from '@/services/platform/taskStatus';
import type { TaskDto } from '../../workspace-tasks/types';
import type { TaskPipelineRunRecord as Run } from '../../workspace-tasks/pipelineTypes';
import { ProfileAvatar } from '../components/ProfileAvatar';
import { getAgentName } from '../utils/chatStateUtils';
import { EditTask } from './TaskTable';
import { TaskDiscussion, usePosts } from './TaskDiscussion';
import { discussionApi, type TaskHistory } from './discussionApi';
import { finished } from './FlowCard';
import type { Studio } from './StudioContext';

const eventNames: Record<string, string> = {
  'task.created': '创建任务',
  'task.updated': '修改了任务',
  'task.ready': '转为待办',
  'task.deferred': '推迟执行',
  'task.reserved': '等待接手',
  'task.assigned': '已指派',
  'task.accepted': '已认领',
  'task.progressed': '更新了进度',
  'task.blocked': '遇到阻塞',
  'task.assignment_rejected': '拒绝认领',
  'task.completed': '完成任务',
  'task.failed': '任务失败',
  'task.reopened': '重新打开任务',
  'task.cancelled': '取消任务',
  'task.archived': '归档任务',
  'task.dispatch.requested': '请求派发',
  'task.dispatch.deferred': '暂缓派发',
  'task.evaluated': '已评估任务',
};
const assignmentNames: Record<string, string> = {
  Reserved: '等待接手',
  Assigned: '已指派',
  InProgress: '进行中',
  Completed: '已完成',
  Failed: '失败',
  Rejected: '未接手',
  Cancelled: '已取消',
};
const sections = ['讨论', '执行记录', '交付物', '活动记录'] as const;

export function TaskRoom({
  studio,
  task,
  records,
  run,
  children,
  onRefresh,
}: {
  studio: Studio;
  task: TaskDto;
  records: Run[];
  run?: Run;
  children: React.ReactNode;
  onRefresh: () => void;
}) {
  const page = studio.tabs.current.page;
  const current =
    page.kind === 'detail'
      ? page.section || (page.runId ? '执行记录' : '讨论')
      : '讨论';
  const setSection = (section: (typeof sections)[number]) => {
    if (page.kind === 'detail')
      studio.tabs.activate({ ...page, task, section });
  };
  const ws = studio.workspaceId;
  const id = task.taskId;
  const api = useMemo(() => discussionApi(ws, id), [ws, id]);
  const thread = usePosts(api);
  const [history, setHistory] = useState<TaskHistory>();
  const [failed, setFailed] = useState(false);
  const [revision, refresh] = React.useReducer((n) => n + 1, 0);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [assigning, assign] = useState(false);
  const [recipient, choose] = useState<string>();
  const getAgent = (agentId?: string) =>
    studio.agents.find((a) => a.agentId === agentId);
  const name = (key: string) => {
    const agent = getAgent(key);
    return agent ? getAgentName(agent) : key;
  };
  const active = history?.assignments.find(
    (a) => a.attemptId === task.activeAssignmentId,
  );
  const owner = getAgent(active?.agentId);
  const participants = new Set(
    thread.posts
      .filter((p) => p.authorKind !== 'system')
      .map((p) => p.authorKind + ':' + p.authorId),
  ).size;
  const terminal = ['Completed', 'Archived', 'Cancelled', 'Failed'].includes(
    task.status,
  );
  const closeable =
    !task.activeAssignmentId &&
    !task.autoDispatchEnabled &&
    ['Backlog', 'NeedsReview', 'Ready'].includes(task.status);
  const canAssign =
    !task.activeAssignmentId &&
    ['Ready', 'Backlog'].includes(task.status) &&
    !task.autoDispatchEnabled;
  const refreshAll = () => {
    refresh();
    thread.refresh();
    onRefresh();
  };
  useEffect(() => {
    let live = true;
    setFailed(false);
    api
      .history()
      .then((data) => {
        if (live) setHistory(data);
      })
      .catch(() => {
        if (live) setFailed(true);
      });
    return () => {
      live = false;
    };
  }, [api, revision, task.version, current]);
  const perform = async (mode: 'refresh' | 'close' | 'assign') => {
    if (busy) return;
    setBusy(true);
    setError('');
    try {
      let result: TaskDto;
      if (mode === 'refresh') result = await getTask(ws, id);
      else if (mode === 'close')
        result =
          task.status === 'Backlog'
            ? await api.resolve(task.version)
            : await updateTask(ws, id, {
                expectedVersion: task.version,
                status: 'Completed',
              });
      else {
        if (!recipient) return;
        let ready = task;
        if (task.status === 'Backlog') {
          ready = await updateTask(ws, id, {
            expectedVersion: task.version,
            status: 'Ready',
          });
          studio.remember(ready);
        }
        result = await assignTask(ws, id, {
          agentId: recipient,
          expectedVersion: ready.version,
        });
        assign(false);
      }
      studio.remember(result);
      refreshAll();
    } catch {
      assign(false);
      setError(
        mode === 'assign'
          ? '指派结果未确认。任务可能已转为待办，请刷新查看。'
          : '任务可能已更新，或还有未完成的子任务。请刷新查看。',
      );
    } finally {
      setBusy(false);
    }
  };
  return (
    <div className="ps-stack ps-details ps-room">
      <div className="ps-row ps-room-top">
        <Button
          size="small"
          type="text"
          icon={<ArrowLeftOutlined />}
          onClick={() => studio.open('tasks')}
        >
          任务管理
        </Button>
        <span title={id}>#{id.slice(0, 8)}</span>
        <span className="ps-stretch" />
        <Button
          type="text"
          size="small"
          icon={<ReloadOutlined />}
          aria-label="刷新任务详情"
          loading={busy}
          onClick={() => perform('refresh')}
        />
        {!terminal && <EditTask task={task} studio={studio} />}
        {closeable && (
          <Popconfirm
            title={
              task.status === 'Backlog'
                ? '讨论已有结论，确认完成？'
                : '确认已经验收通过？'
            }
            description={
              records.some((r) => !finished(r))
                ? '正在执行的工作流会继续运行。'
                : '完成后保留讨论、附件和执行历史。'
            }
            okText="确认完成"
            cancelText="返回"
            onConfirm={() => perform('close')}
          >
            <Button
              className="ps-primary"
              icon={<CheckOutlined />}
              loading={busy}
            >
              {task.status === 'Backlog' ? '结束讨论' : '验收完成'}
            </Button>
          </Popconfirm>
        )}
      </div>
      <h2>{task.title}</h2>
      <div className="ps-facts">
        <strong>{TASK_STATUS_LABELS[task.status]}</strong>
        <span>{task.priority?.toUpperCase()}</span>
        {active ? (
          <span>
            {owner && <ProfileAvatar agent={owner} size={20} />} 正在处理 ·{' '}
            {name(active.agentId)}
          </span>
        ) : (
          <span>
            {task.preferredAgentId
              ? '首选 · ' + name(task.preferredAgentId)
              : task.activeAssignmentId
                ? '已指派'
                : '未指派'}
          </span>
        )}
        {participants > 0 && <span>{participants} 位发言者</span>}
        <span className="ps-stretch" />
        {canAssign && (
          <Button
            type="text"
            size="small"
            icon={<UserAddOutlined />}
            onClick={() => {
              choose(task.preferredAgentId);
              assign(true);
            }}
          >
            指派
          </Button>
        )}
        {!terminal && (
          <Button
            type="text"
            size="small"
            icon={<ApartmentOutlined />}
            onClick={() => studio.open('launch', task)}
          >
            启动工作流
          </Button>
        )}
      </div>
      {(task.description ||
        task.acceptanceCriteria ||
        task.progressSummary ||
        task.blockerReason) && (
        <div className="ps-brief">
          {task.description && <div>{task.description}</div>}
          {task.acceptanceCriteria && (
            <div>
              <strong>验收标准　</strong>
              {task.acceptanceCriteria}
            </div>
          )}
          {task.progressSummary && <div>{task.progressSummary}</div>}
          {task.blockerReason && (
            <div>
              <strong>阻塞原因　</strong>
              {task.blockerReason}
            </div>
          )}
        </div>
      )}
      <nav className="ps-task-tools" aria-label="任务内容">
        {sections.map((s) => (
          <button
            type="button"
            key={s}
            aria-pressed={s === current}
            onClick={() => setSection(s)}
          >
            {s}
          </button>
        ))}
      </nav>
      {(error || failed) && (
        <Alert
          type="warning"
          message={error || '暂时无法读取任务活动。'}
          action={<Button onClick={() => perform('refresh')}>刷新</Button>}
        />
      )}
      {current === '讨论' && run && (
        <button
          type="button"
          className="ps-link ps-run-link"
          onClick={() => setSection('执行记录')}
        >
          <ApartmentOutlined />
          {run.title} · {RUN_STATUS_LABELS[normalizeRunStatus(run.status)]}
          　查看执行 ›
        </button>
      )}
      {(current === '讨论' || current === '交付物') && (
        <TaskDiscussion
          studio={studio}
          task={task}
          api={api}
          thread={thread}
          filesOnly={current === '交付物'}
          showDiscussion={() => setSection('讨论')}
        />
      )}
      {current === '执行记录' && (
        <>
          {history?.assignments.map((a) => (
            <div className="ps-history" key={a.attemptId}>
              <time>{new Date(a.createdAtUtc).toLocaleString()}</time>
              <strong>{name(a.agentId)}</strong>
              <span>{assignmentNames[a.status] || '已记录'}</span>
            </div>
          ))}
          {records.length > 1 && (
            <Select
              value={run?.runId}
              aria-label="运行记录"
              onChange={(v) => studio.tabs.selectNode(v)}
              options={records.map((r) => ({
                value: r.runId,
                label:
                  new Date(r.createdAtUtc).toLocaleString() +
                  ' · ' +
                  r.title +
                  ' · ' +
                  RUN_STATUS_LABELS[normalizeRunStatus(r.status)],
              }))}
            />
          )}
          {children}
        </>
      )}
      {current === '活动记录' && (
        <section>
          {history?.events.map((e) => (
            <div key={e.eventId} className="ps-history">
              <time>{new Date(e.createdAtUtc).toLocaleString('zh-CN')}</time>
              <strong>{eventNames[e.kind] || '任务进展有更新'}</strong>
              {e.agentId && name(e.agentId)}
            </div>
          ))}
          {!failed && history && !history.events.length && (
            <Button onClick={() => setSection('讨论')}>
              暂无活动，返回讨论
            </Button>
          )}
        </section>
      )}
      <Modal
        title="指派任务"
        open={assigning}
        okText="确认指派"
        cancelText="取消"
        confirmLoading={busy}
        okButtonProps={{ disabled: !recipient }}
        onCancel={() => {
          if (!busy) assign(false);
        }}
        onOk={() => perform('assign')}
      >
        <Space direction="vertical" style={{ width: '100%' }}>
          <div>指派后会请求智能体接手并执行，可能产生模型费用。</div>
          <Select
            placeholder="选择接手的智能体"
            aria-label="接手的智能体"
            style={{ width: '100%' }}
            value={recipient}
            onChange={choose}
            options={studio.agents
              .filter((a) => a.isEnabled && !a.isFrozen && a.mainSessionId)
              .map((a) => ({ label: getAgentName(a), value: a.agentId }))}
            notFoundContent={
              <Button onClick={() => assign(false)}>
                暂无可接手的智能体，返回讨论
              </Button>
            }
          />
        </Space>
      </Modal>
    </div>
  );
}
