import { canDispatchTask } from '@/components/tasks/feedbackQueues';
import { TaskStageRoom } from '@/components/tasks/TaskStageRoom';
import { TaskGitHubLinks } from '@/components/github/TaskGitHubLinks';
import { isDiscussionCandidate } from '@/components/TaskConclusionActions';
import { errorContent } from '@/components/RecoveryMessage';
import { taskIssue, plainText } from '@/taskPresentation';
import React, { useEffect, useMemo, useState } from 'react';
import { Alert, Button, Input, Modal, Select, Space } from 'antd';
import { ApartmentOutlined, EditOutlined } from '@ant-design/icons';
import { TaskRoomHeader, type Section, type RoomStudio } from './TaskRoomHeader';
import { DeliveryReceipt } from '@/components/tasks/DeliveryReceipt';
import { DeliverableProvider } from '../documents/DeliverableProvider';
import { checkProgress, TaskDelivery, useDelivery } from './TaskDelivery';
import { TaskActivity, TaskExecutions } from './TaskRecords';
import {
  assignTask,
  getTask,
  reopenTask,
  updateTask,
} from '@/services/platform/api';
import {
  RUN_STATUS_LABELS,
  TASK_STATUS_LABELS,
  TASK_EXECUTION_WINDOW_LABELS,
  normalizeRunStatus,
} from '@/services/platform/taskStatus';
import type { TaskDto } from '@/contracts/tasks';
import { endedTask } from './taskProgress';
import type { TaskPipelineRunRecord as Run } from '@/services/platform/pipelineTypes';
import { getAgentName } from '../utils/chatStateUtils';
import { Body } from './NodeConversation';
import { TaskOwnerCard } from './TaskOwnerCard';
import { TaskOwnerPanel } from './TaskOwnerPanel';
import { InboxTarget } from './TaskInbox';
import { usePictureQueue } from '@/components/tasks/taskPictures';
import { TaskMarkdownEditor } from './TaskMarkdownEditor';
import { TaskDiscussion, usePosts } from './TaskDiscussion';
import { discussionApi, type TaskHistory } from './discussionApi';
import { parseTaskError } from '@/services/platform/taskError';

import type { StudioSubtasks } from '../../workspace-tasks/Subtasks';
import type { TaskChecklist, TaskConversion } from '../../workspace-tasks/TaskReviewTools';
import type { TaskConflictDetails } from '../../workspace-tasks/TaskConflicts';

export type TaskRoomTools = {
  StudioSubtasks: React.ComponentType<React.ComponentProps<typeof StudioSubtasks>>;
  TaskChecklist: React.ComponentType<React.ComponentProps<typeof TaskChecklist>>;
  TaskConversion: React.ComponentType<React.ComponentProps<typeof TaskConversion>>;
  TaskConflictDetails: React.ComponentType<React.ComponentProps<typeof TaskConflictDetails>>;
};

// Tests render the room directly without loading the workbench.
const testRoomTools: TaskRoomTools | undefined = process.env.NODE_ENV === 'test' ? {
  StudioSubtasks: require('../../workspace-tasks/Subtasks').StudioSubtasks,
  TaskChecklist: require('../../workspace-tasks/TaskReviewTools').TaskChecklist,
  TaskConversion: require('../../workspace-tasks/TaskReviewTools').TaskConversion,
  TaskConflictDetails: require('../../workspace-tasks/TaskConflicts').TaskConflictDetails,
} : undefined;

function TaskProperties({ task, studio, api, reload, discuss }: {
  task: TaskDto;
  studio: RoomStudio;
  api: ReturnType<typeof discussionApi>;
  reload: () => void;
  discuss: () => void;
}) {
  const [target, setTarget] = useState<TaskDto['status']>();
  const [note, setNote] = useState('');
  const [error, setError] = useState('');
  const [draftSaved, setDraftSaved] = useState(false);
  const [saving, setSaving] = useState(false);
  // Only the conclusion actions can accept or close a task.
  const transitions = (task.allowedTransitions ?? []).filter(s => s !== 'Completed' && s !== 'Closed');
  const submit = async () => {
    if (studio.readOnly || saving || !target || !transitions.some(s => s === target)) return;
    setSaving(true);
    setDraftSaved(false);
    setError('');
    try {
      const result = await updateTask(studio.workspaceId, task.taskId, { expectedVersion: task.version, status: target });
      studio.remember(result);
      setTarget(undefined);
      setNote('');
      if (note.trim()) {
        try {
          await api.publish({ content: '状态 ' + task.status + '→' + target + '：' + note.trim() });
        } catch {
          studio.setPostDrafts(old => ({
            ...old, [task.taskId]: { ...old[task.taskId], content: [old[task.taskId]?.content, note].filter(Boolean).join(' ') },
          }));
          setDraftSaved(true);
        }
      }
    } catch (ex) {
      setError(parseTaskError(ex).body?.code === 'task.version_conflict'
        ? '任务已被他人更新，请刷新后重试' : '暂时无法更改状态，请刷新后重试。');
    } finally {
      setSaving(false);
    }
  };
  return (
    <details>
      <summary>任务属性与状态</summary>
      <div className="ps-meta">
        <span>当前状态：{TASK_STATUS_LABELS[task.status]}</span>
        <span>{task.autoDispatchEnabled ? '自动调度' : '手动调度'}</span>
        <span>执行窗口 · {TASK_EXECUTION_WINDOW_LABELS[task.executionWindow] || '跟随工作区'}</span>
        <span>截止时间 · {task.dueAtUtc ? new Date(task.dueAtUtc).toLocaleString('zh-CN') : '未设置'}</span>
      </div>
      {!studio.readOnly && (transitions.length ? (
        <Space wrap>
          <Select aria-label="目标状态" placeholder="选择目标状态" value={target} disabled={saving}
            style={{ minWidth: 146 }} options={transitions.map(value => ({ value, label: TASK_STATUS_LABELS[value] }))}
            onChange={setTarget} />
          <Input value={note} disabled={saving} placeholder="流转备注（可选）" onChange={e => setNote(e.target.value)} />
          <Button data-testid="transition-submit" onClick={submit} loading={saving} disabled={!target}>更改状态</Button>
        </Space>
      ) : <span>当前无法手动切换状态。<Button type="link" onClick={reload}>刷新任务</Button></span>)}
      {draftSaved && <Alert type="warning" message="状态已更新，备注未发出，已存入讨论草稿。"
        action={<Button onClick={discuss}>前往讨论</Button>} />}
      {error && <Alert type="warning" message={error} action={<Button onClick={reload}>刷新</Button>} />}
    </details>
  );
}

export function TaskRoom({
  tools = testRoomTools,
  studio,
  task,
  records,
  run,
  children,
  onRefresh,
}: {
  tools?: TaskRoomTools;
  studio: RoomStudio;
  task: TaskDto;
  records: Run[];
  run?: Run;
  children: React.ReactNode;
  onRefresh: () => void;
}) {
  if (!tools) throw new Error('TaskRoom requires task tools');
  const { StudioSubtasks, TaskChecklist, TaskConversion, TaskConflictDetails } = tools;
  const page = studio.tabs.current.page;
  const current =
    page.kind === 'detail'
      ? page.section || (page.runId ? '执行记录' : '任务概述')
      : '任务概述';
  const room = React.useRef<HTMLDivElement>(null);
  const review = page.kind === 'detail' && page.inboxTarget?.kind === 'stage' ? page.inboxTarget : undefined;
  const setSection = (section: Section, clearReview = false) => {
    const pane = room.current?.closest('.ps-task-pane');
    if (pane) pane.scrollTop = 0;
    if (page.kind === 'detail') {
      // Switching between review surfaces must not turn a stale reminder into a fresh approval.
      const keepReview = !clearReview && (section === '任务概述' || section === '交付物');
      studio.tabs.activate({ ...page, task, section, inboxTarget: keepReview ? review : undefined });
    }
  };
  const ws = studio.workspaceId;
  const id = task.taskId;
  const scopedTask = useMemo(() => task.workspaceId ? task : { ...task, workspaceId: ws }, [task, ws]);
  const api = useMemo(() => discussionApi(ws, id), [ws, id]);
  const thread = usePosts(api, current === '讨论');
  React.useLayoutEffect(() => {
    const pane = room.current?.closest('.ps-task-pane');
    if (pane) pane.scrollTop = 0;
  }, [current, id, page.kind === 'detail' && page.nodeId]);
  const [history, setHistory] = useState<TaskHistory>();
  const [failed, setFailed] = useState(false);
  const [stale, setStale] = useState(false);
  const [revision, refresh] = React.useReducer((n) => n + 1, 0);
  const pin = ['NeedsReview', 'Ready', 'Completed', 'Archived'].includes(task.status);
  // Include deliverables for discussion candidates even before the delivery tab is opened.
  const includePosts = current === '交付物' || (current === '任务概述' && (pin || task.status === 'InProgress')) ||
    (!studio.readOnly && isDiscussionCandidate(task));
  const { delivery, failed: deliveryFailed } = useDelivery(api, task, includePosts, revision);
  const showReceipt = delivery?.isComplete && (pin || !!delivery.signature || delivery.canAccept);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [assigning, assign] = useState(false);
  const [recipient, choose] = useState<string>();
  const [raw, setRaw] = useState(false);
  const [editingOverview, setEditingOverview] = useState(false);
  const [overviewDraft, setOverviewDraft] = useState({
    title: '',
    description: '',
    acceptanceCriteria: '',
  });
  const pictures = usePictureQueue();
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
    if (pictures.uploading || savingOverview || !overviewDraft.title.trim()) return;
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
  const ended = endedTask(task.status);
  const terminal = ended || task.status === 'Failed';
  const canAssign =
    canDispatchTask(task) && !studio.readOnly && !task.activeAssignmentId && !task.executionView?.activeExecutions.length &&
    ['Ready', 'Backlog'].includes(task.status) &&
    !task.autoDispatchEnabled;
  const startAssignment = canAssign ? () => {
    choose(task.preferredAgentId);
    assign(true);
  } : undefined;
  const refreshAll = () => {
    refresh();
    thread.refresh();
    onRefresh();
  };
  useEffect(() => {
    setFailed(false);
    if (current !== '活动记录' && current !== '执行记录') return;
    let live = true;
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
    if (ended && !task.executionView?.activeExecutions.length) return;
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
  }, [ws, id, ended, busy, task.version, task.executionView?.activeExecutions.length, studio.remember]);

  // Catalog rows and launch receipts omit the profile. Load it on first use,
  // including when the task is closed and regular progress polling has stopped.
  const [loadingOwner, setLoadingOwner] = useState(false);
  const { remember } = studio;
  useEffect(() => {
    if (current !== '负责人对话' || task.ownerProfile) {
      setLoadingOwner(false);
      return;
    }
    let live = true;
    setLoadingOwner(true);
    void getTask(ws, id).then(detail => {
      if (!live || detail.workspaceId !== ws || detail.taskId !== id || detail.version < task.version) return;
      if (detail.version > task.version || detail.ownerProfile) remember(detail);
    }).catch(() => {
      if (live) setStale(true);
    }).finally(() => {
      if (live) setLoadingOwner(false);
    });
    return () => { live = false; };
  }, [current, ws, id, task.version, task.ownerProfile, remember]);

  const perform = async (
    mode: 'refresh' | 'reopen' | 'assign',
  ) => {
    if (busy) return;
    setBusy(true);
    setError('');
    try {
      let result: TaskDto;
      if (mode === 'refresh') {
        result = await getTask(ws, id);
        if (result.taskId !== id || result.version < task.version) throw new Error('Stale task');
        setStale(false);
      }
      else if (mode === 'reopen') {
        result = await reopenTask(ws, id, { expectedVersion: task.version });
      } else {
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
    <div ref={room} className="ps-stack ps-details ps-room">
      <TaskRoomHeader task={task} studio={studio} name={name} current={current} go={setSection}
        delivery={delivery} stale={stale} busy={busy} assign={startAssignment}
        reopen={() => perform('reopen')} reload={() => perform('refresh')}
        changed={result => { studio.remember(result); refreshAll(); }} />
      {current === '任务概述' && <React.Suspense fallback={null}>
        {!studio.readOnly && task.workItemKind && task.workItemKind !== 'task' && (
          <TaskConversion workspace={ws} task={task} onOpen={related => studio.open('details', related)}
            onChanged={studio.remember} />
        )}
        <TaskConflictDetails workspace={ws} task={task} />
        <StudioSubtasks key={id} task={scopedTask} readOnly={studio.readOnly} revision={revision}
          names={Object.fromEntries(studio.agents.map(a => [a.agentId, getAgentName(a)]))}
          onOpen={related => studio.open('details', related)}
          onChanged={result => { studio.remember(result); refreshAll(); }} />
      </React.Suspense>}
      {(current === '任务概述' || (current === '交付物' && (task.dispatchPolicyTemplateId || review))) &&
        <TaskStageRoom key={review ? JSON.stringify([id, review]) : id} workspace={ws} task={task} watch
        review={review}
        onRefreshReview={() => {
          studio.detailHost?.onRefreshReview?.();
          setSection(task.dispatchPolicyTemplateId ? current : '任务概述', true);
        }}
        agents={studio.agents} readOnly={studio.readOnly} revision={revision}
        onChanged={result => { studio.remember(result); refreshAll(); }} />}
      {deliveryFailed && <Alert type="warning" message="无法核对本版交付和验收进度，请刷新任务。"
        action={<Button onClick={() => perform('refresh')}>重新核对</Button>} />}
      {(error || failed || stale) && (
        <Alert
          type="warning"
          message={plainText(error, '') || (stale ? '暂时无法刷新执行进度。' : '暂时无法读取任务活动。')}
          action={<Button onClick={() => perform('refresh')}>刷新</Button>}
        />
      )}
      <InboxTarget studio={studio} version={task.version} />
      {current === '任务概述' && showReceipt && delivery && (
        <DeliverableProvider workspaceId={ws} key={delivery.verificationId || task.version}>
          <DeliveryReceipt data={delivery} name={name} />
        </DeliverableProvider>
      )}
      {current === '负责人对话' && (
        <>
          <TaskOwnerCard task={task} busy={busy || loadingOwner} reload={() => perform('refresh')}
            execution={() => setSection('执行记录')} delivery={() => setSection('交付物')} />
          <TaskOwnerPanel workspaceId={ws} task={task} fullHeight />
        </>
      )}
      {current === '任务概述' && (
        <section className="ps-brief" aria-label="任务概述">
          {editingOverview ? (
            <div className="ps-stack ps-brief-edit">
              <label className="ps-brief-field" htmlFor="ps-overview-title">
                <span>任务标题</span>
                <Input
                  id="ps-overview-title" aria-label="任务标题"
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
                <TaskMarkdownEditor key={id} pending={pictures.pending}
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
                <TaskMarkdownEditor key={id} pending={pictures.pending}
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
                  disabled={pictures.uploading || !overviewDraft.title.trim()}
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
                {!showReceipt && <strong>验收清单 · {checkProgress(delivery)}</strong>}
                <Button type="link" size="small" onClick={() => setSection('交付物')}>核对证据</Button>
                {!terminal && (
                  <Button
                    type="text"
                    size="small"
                    className="ps-brief-edit-btn"
                    icon={<EditOutlined />}
                    disabled={studio.readOnly}
                    onClick={startEditOverview}
                  >
                    编辑概述
                  </Button>
                )}
              </div>
              {!showReceipt && delivery?.checks.map(check => (
                <div key={check.id}>{check.passed ? '已通过' : check.conclusion} · {check.requirement}</div>
              ))}
              <TaskProperties task={task} studio={studio} api={api} discuss={() => setSection('讨论')} reload={() => perform('refresh')} />
              <TaskGitHubLinks workspaceId={ws} taskId={id} />
              {task.closeDecision?.startsWith('closed: ') && <div>关闭原因 · {task.closeDecision.slice(8)}</div>}
              {task.progressSummary && <div>{plainText(task.progressSummary)}</div>}
              {(task.blockerReason || task.blockerKind || task.failureReason || task.failureCode) && (
                <div>
                  <strong>{task.status === 'Failed' ? '失败原因' : '阻塞原因'}</strong>
                  {errorContent(taskIssue(task), undefined, { refresh: refreshAll })}
                </div>
              )}
              <div className="ps-meta">在正文中写“已完成”不会通过验收，结果以本版检查和签收记录为准。</div>
              {task.description || task.acceptanceCriteria ? (
                <details open>
                  <summary>任务说明与验收标准</summary>
                  {task.description && <>
                    <Button type="link" size="small" onClick={() => setRaw(!raw)}>{raw ? '预览' : '原文'}</Button>
                    {raw ? <pre style={{ whiteSpace: 'pre-wrap' }}>{task.description}</pre> : <Body text={task.description} workspaceId={ws} />}
                  </>}
                  {task.acceptanceCriteria && <div>
                    <strong>验收标准　</strong>
                    <Body text={task.acceptanceCriteria} workspaceId={ws} />
                  </div>}
                </details>
              ) : <div className="ps-quiet">{terminal ? '未记录任务说明。' : '点击「编辑概述」补充任务目标和验收标准。'}</div>}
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
      {current === '讨论' && (
        <TaskDiscussion studio={studio} task={task} api={api} thread={thread} onPublished={refresh} />
      )}
      {current === '交付物' && !deliveryFailed && (
        <TaskDelivery studio={studio} api={api} data={delivery} name={name}
          discuss={() => setSection('讨论')} execution={() => setSection('执行记录')}
          disabled={terminal || studio.readOnly || stale || busy}
          changed={result => { if (result) studio.remember(result); refreshAll(); }}
          reload={() => perform('refresh')}
          edit={task.acceptanceCriteria?.trim() ? undefined : () => { setSection('任务概述'); startEditOverview(); }} />
      )}
      {current === '交付物' && (
        <React.Suspense fallback={null}>
          <TaskChecklist workspace={ws} taskId={id} readOnly={studio.readOnly} />
        </React.Suspense>
      )}
      {current === '执行记录' && (
        <>
          <TaskExecutions task={task} name={name} history={history} select={studio.tabs.selectNode} />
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
      {current === '活动记录' && !failed && (
        <TaskActivity task={task} name={name} history={history} select={studio.tabs.selectNode}
          back={() => setSection('任务概述')} />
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
