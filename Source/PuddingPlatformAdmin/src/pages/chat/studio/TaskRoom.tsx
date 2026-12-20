import React, { useEffect, useMemo, useState } from 'react';
import { Alert, Button, Input, Modal, Popconfirm, Select, Space } from 'antd';
import {
  ArrowLeftOutlined,
  ApartmentOutlined,
  UserAddOutlined,
  CheckOutlined,
  CloseCircleOutlined,
  EditOutlined,
  UndoOutlined,
  ReloadOutlined,
} from '@ant-design/icons';
import {
  assignTask,
  closeTask,
  getTask,
  reopenTask,
  updateTask,
} from '@/services/platform/api';
import {
  RUN_STATUS_LABELS,
  normalizeRunStatus,
} from '@/services/platform/taskStatus';
import type { TaskDto } from '../../workspace-tasks/types';
import { executionStatus, executor } from '@/services/platform/taskExecution';
import { endedTask } from './taskProgress';
import type { TaskPipelineRunRecord as Run } from '@/services/platform/pipelineTypes';
import { ProfileAvatar } from '../components/ProfileAvatar';
import { getAgentName } from '../utils/chatStateUtils';
import { Body } from './NodeConversation';
import { EditTask } from './TaskTable';
import { TaskMarkdownEditor } from './TaskMarkdownEditor';
import { TaskDiscussion, usePosts } from './TaskDiscussion';
import { discussionApi, type TaskHistory } from './discussionApi';
import { finished } from './runState';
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
  'task.closed': '关闭任务',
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
const sections = ['任务概述', '讨论', '执行记录', '交付物', '活动记录'] as const;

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
      ? page.section || (page.runId ? '执行记录' : '任务概述')
      : '任务概述';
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
  const [stale, setStale] = useState(false);
  const [revision, refresh] = React.useReducer((n) => n + 1, 0);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [assigning, assign] = useState(false);
  const [recipient, choose] = useState<string>();
  const [editingOverview, setEditingOverview] = useState(false);
  const [overviewDraft, setOverviewDraft] = useState({
    title: '',
    description: '',
    acceptanceCriteria: '',
  });
  const [savingOverview, setSavingOverview] = useState(false);
  const [overviewError, setOverviewError] = useState('');
  useEffect(() => {
    setEditingOverview(false);
    setOverviewError('');
  }, [id]);
  const startEditOverview = () => {
    setOverviewDraft({
      title: task.title || '',
      description: task.description || '',
      acceptanceCriteria: task.acceptanceCriteria || '',
    });
    setOverviewError('');
    setEditingOverview(true);
  };
  const saveOverview = async () => {
    if (savingOverview || !overviewDraft.title.trim()) return;
    setSavingOverview(true);
    setOverviewError('');
    try {
      const result = await updateTask(ws, id, {
        expectedVersion: task.version,
        title: overviewDraft.title.trim(),
        description: overviewDraft.description,
        acceptanceCriteria: overviewDraft.acceptanceCriteria,
        priority: task.priority,
        preferredAgentId: task.preferredAgentId,
      });
      studio.remember(result);
      setEditingOverview(false);
    } catch {
      setOverviewError('保存失败，任务可能已在别处更新，请刷新后重试。');
    } finally {
      setSavingOverview(false);
    }
  };
  const getAgent = (agentId?: string) =>
    studio.agents.find((a) => a.agentId === agentId);
  const name = (key: string) => {
    const agent = getAgent(key);
    return agent ? getAgentName(agent) : key;
  };
  const { id: executorId, label: responsible } = executor(task, name);
  const owner = getAgent(executorId);
  const participants = new Set(
    thread.posts
      .filter((p) => p.authorKind !== 'system')
      .map((p) => p.authorKind + ':' + p.authorId),
  ).size;
  const ended = endedTask(task.status);
  const terminal = ended || task.status === 'Failed';
  const canComplete =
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
  useEffect(() => {
    if (ended) return;
    let live = true;
    const timer = window.setInterval(async () => {
      if (document.hidden || busy) return;
      try {
        const updated = await getTask(ws, id);
        if (live && updated.version >= task.version) {
          setStale(false);
          studio.remember(updated);
        }
      } catch {
        if (live) setStale(true);
      }
    }, 15000);
    return () => { live = false; window.clearInterval(timer); };
  }, [ws, id, ended, busy, task.version, studio.remember]);

  const perform = async (
    mode: 'refresh' | 'close' | 'complete' | 'reopen' | 'assign',
  ) => {
    if (busy) return;
    setBusy(true);
    setError('');
    try {
      let result: TaskDto;
      if (mode === 'refresh') {
        result = await getTask(ws, id);
        setStale(false);
      }
      else if (mode === 'close' || mode === 'reopen') {
        const command = mode === 'close' ? closeTask : reopenTask;
        result = await command(ws, id, { expectedVersion: task.version });
      } else if (mode === 'complete')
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
  const working = records.some((r) => !finished(r));
  return (
    <div className="ps-stack ps-details ps-room">
      <header className="ps-room-top">
        <Button
          type="text"
          size="small"
          aria-label="返回任务管理"
          title="返回任务管理"
          icon={<ArrowLeftOutlined />}
          onClick={() => studio.open('tasks')}
        />
        <span className="ps-number" title={id}>
          #{id.slice(0, 8)}
        </span>
        <h2>
          <button
            type="button"
            aria-label={task.title}
            title={task.title + ' · 查看任务概述'}
            onClick={() => setSection('任务概述')}
          >
            <span>{task.title}</span>
          </button>
        </h2>
        <strong className="ps-room-state" data-status={task.status}>
          {stale ? '同步中' : executionStatus(task)}
        </strong>
        <span className="ps-room-priority">{task.priority?.toUpperCase()}</span>
        <span className="ps-room-owner" title={responsible}>
          {responsible}
        </span>
        <span className="ps-room-count">
          {participants > 0 && participants + ' 位发言者'}
        </span>
        <Button
          type="text"
          size="small"
          icon={<ReloadOutlined />}
          aria-label="刷新任务详情"
          title="刷新任务详情"
          loading={busy}
          onClick={() => perform('refresh')}
        />
        {!terminal && <EditTask task={task} studio={studio} />}
        {canAssign && (
          <Button
            type="text"
            size="small"
            aria-label="指派"
            title="指派"
            icon={<UserAddOutlined />}
            onClick={() => {
              choose(task.preferredAgentId);
              assign(true);
            }}
          />
        )}
        {!terminal && (
          <Button
            type="text"
            size="small"
            aria-label="启动工作流"
            title="启动工作流"
            icon={<ApartmentOutlined />}
            onClick={() => studio.open('launch', task)}
          />
        )}
        {canComplete && (
          <Popconfirm
            title="确认已经验收通过？"
            description={
              working ? '正在执行的工作流会继续运行。' : '该任务将记为已完成。'
            }
            okText="确认完成"
            cancelText="返回"
            onConfirm={() => perform('complete')}
          >
            <Button
              size="small"
              type="text"
              icon={<CheckOutlined />}
              title="验收完成"
              aria-label="验收完成"
              disabled={busy}
            >
              <span className="ps-room-label">验收完成</span>
            </Button>
          </Popconfirm>
        )}
        {!ended && (
          <Popconfirm
            title="关闭这个任务？"
            description={
              '保留讨论、附件和执行历史，不计为验收通过。' +
              (task.activeAssignmentId ? '将解除当前指派。' : '') +
              (working ? '正在执行的工作流会继续运行。' : '')
            }
            okText="确认关闭"
            cancelText="返回"
            onConfirm={() => perform('close')}
          >
            <Button
              className="ps-primary"
              size="small"
              icon={<CloseCircleOutlined />}
              disabled={busy}
              aria-label="关闭任务"
              title="关闭任务"
            >
              <span className="ps-room-action">关闭任务</span>
            </Button>
          </Popconfirm>
        )}
        {task.status === 'Closed' && (
          <Button
            size="small"
            disabled={busy}
            icon={<UndoOutlined />}
            title="重新打开，回到待规划"
            aria-label="重新打开"
            onClick={() => perform('reopen')}
          >
            <span className="ps-room-action">重新打开</span>
          </Button>
        )}
      </header>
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
      {(error || failed || stale) && (
        <Alert
          type="warning"
          message={error || (stale ? '暂时无法刷新执行进度。' : '暂时无法读取任务活动。')}
          action={<Button onClick={() => perform('refresh')}>刷新</Button>}
        />
      )}
      {current === '任务概述' && (
        <section className="ps-brief" aria-label="任务概述">
          {editingOverview ? (
            <div className="ps-stack ps-brief-edit">
              <label className="ps-brief-field">
                <span>任务标题</span>
                <Input
                  aria-label="任务标题"
                  value={overviewDraft.title}
                  maxLength={160}
                  disabled={savingOverview}
                  placeholder="简短明确地描述组件与核心问题"
                  onChange={(e) =>
                    setOverviewDraft((d) => ({ ...d, title: e.target.value }))
                  }
                />
              </label>
              <div className="ps-brief-field">
                <span>任务描述</span>
                <TaskMarkdownEditor
                  label="任务描述"
                  studio={studio}
                  value={overviewDraft.description}
                  disabled={savingOverview}
                  placeholder="支持 Markdown，描述背景、现象、根因或方案"
                  onChange={(description) =>
                    setOverviewDraft((d) => ({ ...d, description }))
                  }
                />
              </div>
              <div className="ps-brief-field">
                <span>验收标准</span>
                <TaskMarkdownEditor
                  label="验收标准"
                  studio={studio}
                  value={overviewDraft.acceptanceCriteria}
                  disabled={savingOverview}
                  placeholder="可以用任务清单列出验收条件"
                  onChange={(acceptanceCriteria) =>
                    setOverviewDraft((d) => ({ ...d, acceptanceCriteria }))
                  }
                />
              </div>
              {overviewError && (
                <Alert type="warning" message={overviewError} />
              )}
              <div className="ps-row ps-brief-actions">
                <Button
                  type="primary"
                  size="small"
                  loading={savingOverview}
                  disabled={!overviewDraft.title.trim()}
                  onClick={saveOverview}
                >
                  保存
                </Button>
                <Button
                  size="small"
                  disabled={savingOverview}
                  onClick={() => setEditingOverview(false)}
                >
                  取消
                </Button>
              </div>
            </div>
          ) : (
            <>
              <div className="ps-facts">
                <strong>{task.title}</strong>
                <span>#{id.slice(0, 8)}</span>
                <span>{task.priority?.toUpperCase()}</span>
                <span>
                  {owner && <ProfileAvatar agent={owner} size={20} />}
                  {responsible}
                </span>
                {participants > 0 && <span>{participants} 位发言者</span>}
                {!terminal && (
                  <Button
                    type="text"
                    size="small"
                    className="ps-brief-edit-btn"
                    icon={<EditOutlined />}
                    onClick={startEditOverview}
                  >
                    编辑概述
                  </Button>
                )}
              </div>
              {task.description && (
                <Body text={task.description} workspaceId={ws} />
              )}
              {task.acceptanceCriteria && (
                <div>
                  <strong>验收标准　</strong>
                  <Body text={task.acceptanceCriteria} workspaceId={ws} />
                </div>
              )}
              {task.progressSummary && <div>{task.progressSummary}</div>}
              {task.blockerReason && (
                <div>
                  <strong>阻塞原因　</strong>
                  {task.blockerReason}
                </div>
              )}
              {!task.description &&
                !task.acceptanceCriteria &&
                !task.progressSummary &&
                !task.blockerReason && (
                  <div className="ps-quiet">暂无任务描述</div>
                )}
            </>
          )}
        </section>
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
