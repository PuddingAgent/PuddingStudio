import './discussion.less';
import React, { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { Button, Checkbox, Input, Select, Spin, Alert, Modal } from 'antd';
import {
  DeleteOutlined,
  InboxOutlined,
  PlusOutlined,
  ReloadOutlined,
  SearchOutlined,
} from '@ant-design/icons';
import { archiveTask, deleteTask, updateTask } from '@/services/platform/api';
import {
  TASK_STATUS_LABELS,
} from '@/services/platform/taskStatus';
import { canApplyCommand } from '@/services/platform/taskCommands';
import type { TaskDto } from '../../workspace-tasks/types';
import { getAgentName } from '../utils/chatStateUtils';
import { ProfileAvatar } from '../components/ProfileAvatar';
import type { Studio } from './StudioContext';
import { TaskMarkdownEditor } from './TaskMarkdownEditor';
import { executor } from '@/services/platform/taskExecution';
import { TaskInbox, inboxActions, openRequest } from './TaskInbox';
import { useTaskInbox } from './useTaskInbox';
import { groups, progress } from './taskProgress';

export function EditTask({ studio, task, close }: { studio: Studio; task: TaskDto; close: () => void }) {
  const [editing, edit] = useState(task);
  const [busy, setBusy] = useState(false);
  const [failed, setFailed] = useState(false);
  const save = async () => {
    if (!editing || busy || !editing.title.trim()) return;
    setBusy(true);
    try {
      const {
        version,
        title,
        description,
        priority,
        preferredAgentId,
        status,
      } = editing;
      const result = await updateTask(studio.workspaceId, task.taskId, {
        expectedVersion: version,
        title: title.trim(),
        description,
        acceptanceCriteria: editing.acceptanceCriteria,
        priority,
        preferredAgentId,
        status: status !== task.status ? status : undefined,
      });
      studio.remember(result);
      close();
    } catch {
      setFailed(true);
    } finally {
      setBusy(false);
    }
  };
  return (
    <Modal
          title="编辑任务"
          width={680}
          open
          confirmLoading={busy}
          okText="保存"
          cancelText="取消"
          onOk={save}
          onCancel={() => !busy && close()}
          okButtonProps={{ disabled: !editing.title.trim() }}
        >
          <div className="ps-stack">
            <label>
              任务名称
              <Input
                value={editing.title}
                maxLength={160}
                onChange={(e) => edit({ ...editing, title: e.target.value })}
              />
            </label>
            <div>
              任务说明
              <TaskMarkdownEditor
                label="任务说明"
                studio={studio}
                value={editing.description}
                disabled={busy}
                onChange={(description) => edit({ ...editing, description })}
              />
            </div>
            <div>
              验收标准
              <TaskMarkdownEditor
                label="验收标准"
                studio={studio}
                value={editing.acceptanceCriteria}
                disabled={busy}
                placeholder="可以用任务清单列出验收条件"
                onChange={(acceptanceCriteria) =>
                  edit({ ...editing, acceptanceCriteria })
                }
              />
            </div>
            <span>首选智能体（不会发起指派）</span>
            <Select
              aria-label="首选智能体"
              placeholder="未指定"
              value={editing.preferredAgentId}
              options={studio.agents.map((a) => ({
                label: getAgentName(a),
                value: a.agentId,
                disabled: !a.isEnabled || a.isFrozen,
              }))}
              onChange={(id) => edit({ ...editing, preferredAgentId: id })}
            />
            <span>优先级</span>
            <Select
              aria-label="优先级"
              value={editing.priority}
              options={['紧急', '高', '普通', '低'].map((label, i) => ({
                label,
                value: 'p' + i,
              }))}
              onChange={(priority) => edit({ ...editing, priority })}
            />
            {task.allowedTransitions?.some((s) => !['Assigned', 'Reserved', 'Completed', 'Closed'].includes(s)) && (
              <>
                <span>任务状态</span>
                <Select
                  aria-label="任务状态"
                  value={editing.status}
                  options={[
                    task.status,
                    ...task.allowedTransitions.filter(
                      (value) =>
                        !['Assigned', 'Reserved', 'Completed', 'Closed'].includes(value),
                    ),
                  ].map((value) => ({
                    value,
                    label: TASK_STATUS_LABELS[value],
                  }))}
                  onChange={(status) => edit({ ...editing, status })}
                />
              </>
            )}
            {failed && (
              <Alert
                type="warning"
                message="保存失败，任务可能已更新。可以重试或回列表刷新后重新编辑。"
                action={
                  <Button onClick={() => studio.open('tasks')}>返回列表</Button>
                }
              />
            )}
          </div>
    </Modal>
  );
}

const scopes = { active: '当前', ended: '已结束', all: '全部' } as const;
const boardKeys = { waiting: 'waiting', failed: 'attention', running: 'running', idle: 'ready' } as const;

const views = ['待我处理', '任务看板', '列表'] as const;

type NoticeState = {
  type: 'success' | 'warning';
  message: string;
} | null;

export function TaskTable({ studio }: { studio: Studio }) {
  const { query, setQuery, taskView, setTaskView, scope, setScope, filters, setFilters, catalog } = studio;
  const { page, key, position, loadingMore } = catalog;
  const complete = catalog.complete && !studio.overviewError;
  const board = taskView === '任务看板';
  const inbox = taskView === '待我处理';
  const isEndedList = scope === 'ended';
  const rowClass = isEndedList ? 'ps-catalog-row ps-with-checks' : 'ps-catalog-row';
  const search = !!query.trim() || !!filters.executorId || !!filters.outcome || !!filters.priority;
  const count = (kind: keyof typeof scopes) => complete && page ? page.counts[kind] : '同步中';
  const list = useRef<HTMLElement>(null);
  useLayoutEffect(() => {
    const pane = list.current?.closest('.ps-task-pane');
    if (!pane) return;
    const location = taskView + key;
    pane.scrollTop = position.current.key === location ? position.current.top : 0;
    return () => { position.current = { key: location, top: pane.scrollTop }; };
  }, [taskView, key, position]);

  const [selectedIds, setSelectedIds] = useState<string[]>([]);
  const [pendingDelete, setPendingDelete] = useState<TaskDto[]>([]);
  const [acting, setActing] = useState<'archive' | 'delete' | null>(null);
  const [notice, setNotice] = useState<NoticeState>(null);
  const sentinelRef = useRef<HTMLDivElement | null>(null);

  // Snapshots arrive newest first. Keep an older unresolved approval reachable after a retry.
  const latest = useMemo(() => {
    const map = new Map<string, Studio['snapshots'][number]>();
    for (const run of studio.snapshots) {
      if (!run.taskId) continue;
      const previous = map.get(run.taskId);
      if (
        !previous ||
        (progress(undefined, run).tone === 'waiting' &&
          progress(undefined, previous).tone !== 'waiting')
      )
        map.set(run.taskId, run);
    }
    return map;
  }, [studio.snapshots]);

  const owners = useMemo(
    () => new Map(studio.agents.map((a) => [a.agentId, a])),
    [studio.agents],
  );

  const toRow = useCallback(
    (task: TaskDto) => {
      const run = latest.get(task.taskId);
      const info = progress(task, run);
      const { id, label: name } = executor(task, (key) => {
        const agent = owners.get(key);
        return agent ? getAgentName(agent) : key;
      });
      const owner = owners.get(id || '');
      const flow = run?.definition?.title || run?.title;
      const updated = Math.max(
        Date.parse(task.updatedAtUtc),
        run ? Date.parse(run.updatedAtUtc) : 0,
      );
      return { task, info, owner, name, flow, updated };
    },
    [latest, owners],
  );

  const filtered = useMemo(
    () => inbox ? [] : (page?.items ?? []).map(toRow),
    [inbox, page, toRow],
  );
  const personal = useTaskInbox(studio.workspaceId);
  const inboxById = useMemo(() => new Map(personal.rows.map(row => [row.taskId, row])), [personal.rows]);
  useEffect(() => {
    setSelectedIds([]);
    setPendingDelete([]);
    setNotice(null);
  }, [key]);

  const selectedTasks = useMemo(() => {
    if (!isEndedList || selectedIds.length === 0) return [];
    const idSet = new Set(selectedIds);
    return filtered
      .map((r) => r.task)
      .filter((task) => idSet.has(task.taskId));
  }, [isEndedList, selectedIds, filtered]);

  const archivableSelected = useMemo(
    () => selectedTasks.filter((t) => canApplyCommand(t.status, 'Archive')),
    [selectedTasks],
  );

  const allSelected =
    isEndedList &&
    filtered.length > 0 &&
    selectedTasks.length === filtered.length;
  const someSelected =
    isEndedList &&
    selectedTasks.length > 0 &&
    selectedTasks.length < filtered.length;

  const hasMore = !inbox && !!page?.nextCursor;
  useEffect(() => {
    if (!hasMore || loadingMore || studio.failed) return;
    const node = sentinelRef.current;
    if (!node || typeof IntersectionObserver === 'undefined') return;
    const observer = new IntersectionObserver((entries) => {
      if (entries.some(entry => entry.isIntersecting)) void studio.loadMoreTasks();
    }, { rootMargin: '120px' });
    observer.observe(node);
    return () => observer.disconnect();
  }, [hasMore, loadingMore, studio.failed, studio.loadMoreTasks, page?.nextCursor]);

  const retry = () => {
    setNotice(null);
    personal.retry();
    void studio.reloadTasks();
    studio.refresh();
  };
  const clearFilters = () => {
    setQuery('');
    setFilters({});
  };
  const showList = () => {
    setTaskView('列表');
    setScope('active');
    clearFilters();
  };

  const toggleSelectOne = (taskId: string, checked: boolean) => {
    setSelectedIds((prev) =>
      checked
        ? prev.includes(taskId)
          ? prev
          : [...prev, taskId]
        : prev.filter((id) => id !== taskId),
    );
  };

  const toggleSelectAll = (checked: boolean) => {
    setSelectedIds(checked ? filtered.map((r) => r.task.taskId) : []);
  };

  const handleArchiveTasks = async (targets: TaskDto[], fromBatch = false) => {
    if (acting || targets.length === 0) return;
    const archivable = targets.filter((task) =>
      canApplyCommand(task.status, 'Archive'),
    );
    if (archivable.length === 0) {
      setNotice({ type: 'warning', message: '所选任务均已归档' });
      return;
    }
    setActing('archive');
    setNotice(null);
    const archived: TaskDto[] = [];
    const failedTitles: string[] = [];
    for (const task of archivable) {
      try {
        const updated = await archiveTask(studio.workspaceId, task.taskId, {
          expectedVersion: task.version,
        });
        archived.push(updated);
      } catch {
        failedTitles.push(task.title);
      }
    }
    studio.applyTaskChanges(archived, []);
    const succeededIds = archived.map(task => task.taskId);
    if (fromBatch && succeededIds.length > 0) {
      const doneSet = new Set(succeededIds);
      setSelectedIds((prev) => prev.filter((id) => !doneSet.has(id)));
    }
    if (failedTitles.length === 0) {
      setNotice({
        type: 'success',
        message:
          succeededIds.length === 1 && !fromBatch
            ? `任务「${archivable[0].title}」已归档`
            : `已归档 ${succeededIds.length} 个任务`,
      });
    } else {
      setNotice({
        type: 'warning',
        message: `${succeededIds.length} 个已归档，${failedTitles.length} 个失败`,
      });
    }
    setActing(null);
  };

  const confirmDeleteTasks = async () => {
    if (acting || pendingDelete.length === 0) return;
    const targets = pendingDelete;
    setActing('delete');
    setNotice(null);
    const succeededIds: string[] = [];
    const failedTitles: string[] = [];
    const archived: TaskDto[] = [];
    for (const task of targets) {
      try {
        const result = await deleteTask(studio.workspaceId, task.taskId);
        if (result.action === 'archived' && result.task) archived.push(result.task);
        else succeededIds.push(task.taskId);
      } catch {
        failedTitles.push(task.title);
      }
    }
    if (succeededIds.length || archived.length) {
      studio.applyTaskChanges(archived, succeededIds);
      const removedSet = new Set([...succeededIds, ...archived.map(t => t.taskId)]);
      setSelectedIds((prev) => prev.filter((id) => !removedSet.has(id)));
    }
    if (archived.length) {
      setNotice({
        type: failedTitles.length ? 'warning' : 'success',
        message: [
          succeededIds.length && succeededIds.length + ' 个已删除',
          archived.length + ' 个有历史记录，已归档并保留在已结束列表',
          failedTitles.length && failedTitles.length + ' 个失败',
        ].filter(Boolean).join('，'),
      });
    } else if (failedTitles.length === 0) {
      setNotice({
        type: 'success',
        message:
          targets.length === 1
            ? `任务「${targets[0].title}」已删除`
            : `已删除 ${succeededIds.length} 个任务`,
      });
    } else {
      setNotice({
        type: 'warning',
        message: `${succeededIds.length} 个已删除，${failedTitles.length} 个失败`,
      });
    }
    setPendingDelete([]);
    setActing(null);
  };

  const renderRow = ({
    task,
    info,
    owner,
    name,
    flow,
    updated,
  }: ReturnType<typeof toRow>) => {
    const when = new Date(updated);
    const timeText =
      when.toDateString() === new Date().toDateString()
        ? when.toLocaleTimeString('zh-CN', {
            hour: '2-digit',
            minute: '2-digit',
          })
        : when.toLocaleDateString('zh-CN');

    const title = (
      <>
        <strong>{task.title}</strong>
        <small>#{task.taskId.slice(0, 8)} · {task.priority?.toUpperCase()}{flow && flow !== task.title ? ' · ' + flow : ''}</small>
      </>
    );
    const step = (
      <span className="ps-step" data-tone={info.tone}>
        {info.node || info.label}
        {info.node && <small>{info.label}</small>}
      </span>
    );
    const person = (
      <span className="ps-owner" title={name}>
        {owner && <ProfileAvatar agent={owner} size={22} />}
        {name}
      </span>
    );
    const time = <time title={when.toLocaleString()}>{timeText}</time>;
    const open = () => studio.open('details', task);
    const activity = task.closeDecision?.startsWith('closed: ')
      ? task.closeDecision.slice(8) : task.blockerReason || task.failureReason || task.progressSummary;
    const ended = info.tone === 'done';
    const row = inboxById.get(task.taskId);
    const pending = row?.version === task.version ? row?.requests[0] : undefined;
    const active = task.executionView?.activeExecutions[0];
    const next = pending ? inboxActions[pending.kind] : info.tone === 'running' ? '查看进展'
      : task.status === 'NeedsReview' ? '查看交付' : '查看详情';
    const followStep = () => {
      if (info.tone === 'running' || task.status === 'NeedsReview') {
        studio.tabs.activate({ kind: 'detail', task, section: info.tone === 'running' ? '执行记录' : '交付物',
          runId: active?.nodeId ? active.runId || undefined : undefined, nodeId: active?.nodeId || undefined });
      } else open();
    };
    const follow = pending ? () => openRequest(studio, task, pending) : followStep;
    if (board) return (
      <article className="ps-ticket" key={task.taskId}>
        <button type="button" onClick={open}>{title}</button>
        <button type="button" onClick={followStep}>{step}</button>
        {person}{time}
        {pending && <button type="button" className="ps-attention" onClick={follow}>{next} ›</button>}
      </article>
    );
    const checked = selectedIds.includes(task.taskId);
    const canArchive = canApplyCommand(task.status, 'Archive');
    return (
      <div
        key={task.taskId}
        className={rowClass + ' ps-task-line'}
        data-selected={checked || undefined}
      >
        {isEndedList && <span className="ps-select-cell">
          <Checkbox
            aria-label={`选择 ${task.title}`}
            checked={checked}
            disabled={acting !== null}
            onChange={(e) => toggleSelectOne(task.taskId, e.target.checked)}
          />
        </span>}
        <button type="button" className="ps-task-trigger" onClick={open}>{title}</button>
        {step}
        {person}
        <span className="ps-activity">
          {activity && activity !== info.node && <span title={activity}>{activity}</span>}
          {time}
        </span>
        <span className="ps-row-actions">
          {!ended ? <Button size="small" type="link" onClick={follow}>{next}</Button> : <>
            <Button
              type="text"
              size="small"
              icon={<InboxOutlined />}
              aria-label={`归档 ${task.title}`}
              title={canArchive ? '归档任务' : '任务已归档'}
              disabled={acting !== null || !canArchive}
              onClick={() => void handleArchiveTasks([task])}
            >
              归档
            </Button>
            <Button
              type="text"
              size="small"
              danger
              icon={<DeleteOutlined />}
              aria-label={`删除 ${task.title}`}
              title="删除任务"
              disabled={acting !== null}
              onClick={() => setPendingDelete([task])}
            >
              删除
            </Button>
          </>}
        </span>
      </div>
    );
  };

  return (
    <section className="ps-list" ref={list}>
      <div className="ps-row">
        <h2>任务管理</h2>
        <Button
          type="text"
          aria-label="刷新任务"
          icon={<ReloadOutlined />}
          loading={studio.busy}
          onClick={retry}
        />
        <Button
          className="ps-primary"
          icon={<PlusOutlined />}
          onClick={() => studio.open('new')}
        >
          新任务
        </Button>
      </div>
      <div className="ps-task-tools">
        {views.map((view) => (
          <button
            type="button"
            key={view}
            aria-pressed={view === taskView}
            onClick={() => {
              if (view === '待我处理') clearFilters();
              if (view === '列表' && board) setScope('active');
              setTaskView(view);
            }}
          >
            {view}{' '}
            {view === '待我处理'
              ? personal.complete ? personal.rows.length : '同步中'
              : count(view === '任务看板' ? 'active' : 'all')}
          </button>
        ))}
        <Input
          prefix={<SearchOutlined />}
          allowClear
          value={query}
          maxLength={300}
          aria-label="按标题、编号、执行者或结果搜索"
          onChange={(e) => {
            if (!query.trim() && e.target.value.trim()) {
              setTaskView('列表');
              setScope('all');
            }
            setQuery(e.target.value);
          }}
          placeholder="搜索全部任务，含已结束"
        />
      </div>
      {!inbox && (
        <div className="ps-filter">
          {!board && (Object.keys(scopes) as Array<keyof typeof scopes>).map(kind => (
            <Button key={kind} size="small" aria-pressed={kind === scope}
              type={kind === scope ? 'default' : 'text'} onClick={() => setScope(kind)}>
              {scopes[kind]} {count(kind)}
            </Button>
          ))}
          <Select size="small" allowClear showSearch optionFilterProp="label"
            aria-label="筛选执行者" placeholder="执行者不限" value={filters.executorId}
            options={studio.agents.map(agent => ({ label: getAgentName(agent), value: agent.agentId }))}
            onChange={executorId => setFilters({ ...filters, executorId })} />
          <Select size="small" allowClear aria-label="筛选优先级" placeholder="优先级不限"
            value={filters.priority} onChange={priority => setFilters({ ...filters, priority })}
            options={['p0', 'p1', 'p2', 'p3'].map(value => ({ value, label: value.toUpperCase() }))} />
          <Select size="small" allowClear aria-label="筛选结案结果" placeholder="结果不限"
            value={filters.outcome} options={['验收通过', '讨论已结束', '已关闭', '已取消'].map(value => ({ value }))}
            onChange={outcome => {
              setFilters({ ...filters, outcome });
              if (outcome) { setScope('ended'); setTaskView('列表'); }
            }} />
          {search && <>
            <span role="status">{scopes[scope]} · {complete ? '命中 ' + count(scope) + ' 条' : '同步中'}</span>
            <Button type="link" size="small" onClick={clearFilters}>清除筛选</Button>
          </>}
        </div>
      )}
      {inbox && <TaskInbox studio={studio} inbox={personal} />}
      {!inbox && (studio.failed || studio.overviewError || (page && !complete)) && (
        <Alert
          type="warning"
          message={
            studio.failed
              ? '任务未能完整加载'
              : '部分任务的执行进度暂时不可用'
          }
          action={<Button onClick={retry}>重试</Button>}
        />
      )}
      {notice && (
        <Alert
          type={notice.type}
          message={notice.message}
          closable
          onClose={() => setNotice(null)}
        />
      )}
      {isEndedList && selectedTasks.length > 0 && (
        <section className="ps-batch-bar" aria-label="批量操作">
          <span>已选 {selectedTasks.length} 项</span>
          <Button
            size="small"
            icon={<InboxOutlined />}
            loading={acting === 'archive'}
            disabled={acting !== null || archivableSelected.length === 0}
            title={
              archivableSelected.length === 0
                ? '所选任务均已归档'
                : `归档所选 ${archivableSelected.length} 个任务`
            }
            onClick={() => void handleArchiveTasks(selectedTasks, true)}
          >
            归档所选
          </Button>
          <Button
            size="small"
            danger
            icon={<DeleteOutlined />}
            loading={acting === 'delete'}
            disabled={acting !== null}
            onClick={() => setPendingDelete(selectedTasks)}
          >
            删除所选
          </Button>
          <Button
            size="small"
            type="text"
            disabled={acting !== null}
            onClick={() => setSelectedIds([])}
          >
            取消选择
          </Button>
        </section>
      )}
      {!board && filtered.length > 0 && (
        <div className={rowClass + ' ps-headings'}>
          {isEndedList && (
            <span className="ps-select-cell">
              <Checkbox
                aria-label="全选已结束任务"
                checked={allSelected}
                indeterminate={someSelected}
                disabled={acting !== null}
                onChange={(e) => toggleSelectAll(e.target.checked)}
              />
            </span>
          )}
          <span>任务</span>
          <span>进展 / 结果</span>
          <span>执行者</span>
          <span>最近动态</span>
          <span>下一步 / 操作</span>
        </div>
      )}
      {board ? (
        <div className="ps-board">
          {(Object.keys(boardKeys) as Array<keyof typeof boardKeys>).map(tone => {
            const group = filtered.filter(r => r.info.tone === tone);
            const total = complete ? page?.counts.board[boardKeys[tone]] : undefined;
            return (
              <section key={tone}>
                <h4 className="ps-group" data-tone={tone}>
                  {groups[tone]} <small>{total ?? '同步中'}</small>
                </h4>
                {group.map(renderRow)}
                {total === 0 && (
                  <button type="button" className="ps-link" onClick={showList}>
                    暂无任务 · 查看列表
                  </button>
                )}
                {total !== undefined && total > group.length && (
                  <small>已加载 {group.length} / {total}</small>
                )}
              </section>
            );
          })}
        </div>
      ) : filtered.map(renderRow)}
      {hasMore && (
        <div ref={sentinelRef} className="ps-load-more">
          <span>已加载 {filtered.length} / {count(scope)}</span>
          <Button size="small" aria-label="加载更多" disabled={loadingMore}
            onClick={() => void studio.loadMoreTasks()}>
            {loadingMore ? '加载中…' : '加载更多'}
          </Button>
        </div>
      )}
      {!inbox && studio.busy && <Spin />}
      {!inbox && complete && !filtered.length && !hasMore && (
        <Button className="ps-no-results" onClick={search ? clearFilters : isEndedList ? showList : () => studio.open('new')}>
          {search ? '没有匹配项，清除筛选' : isEndedList ? '暂无已结束任务，查看当前任务' : '还没有任务，创建第一条'}
        </Button>
      )}
      <Modal
        open={pendingDelete.length > 0}
        title={
          pendingDelete.length === 1
            ? `删除任务「${pendingDelete[0].title}」？`
            : `删除所选 ${pendingDelete.length} 个任务？`
        }
        okText="确认删除"
        cancelText="取消"
        okButtonProps={{ danger: true }}
        confirmLoading={acting === 'delete'}
        onOk={() => void confirmDeleteTasks()}
        onCancel={() => acting !== 'delete' && setPendingDelete([])}
      >
        <p>
          无历史记录的待规划任务将永久删除。其余任务将归档，仍可在已结束列表查看。
        </p>
      </Modal>
    </section>
  );
}
