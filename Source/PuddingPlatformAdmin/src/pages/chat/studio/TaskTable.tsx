import './discussion.less';
import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Button, Checkbox, Input, Select, Spin, Alert, Modal } from 'antd';
import {
  DeleteOutlined,
  EditOutlined,
  InboxOutlined,
  PlusOutlined,
  ReloadOutlined,
  SearchOutlined,
} from '@ant-design/icons';
import { archiveTask, deleteTask, updateTask } from '@/services/platform/api';
import {
  TASK_STATUS_LABELS,
  normalizeNodeStatus,
} from '@/services/platform/taskStatus';
import { canApplyCommand } from '@/services/platform/taskCommands';
import type { TaskDto } from '../../workspace-tasks/types';
import { getAgentName } from '../utils/chatStateUtils';
import { ProfileAvatar } from '../components/ProfileAvatar';
import type { Studio } from './StudioContext';
import { TaskMarkdownEditor } from './TaskMarkdownEditor';
import { executor } from '@/services/platform/taskExecution';
import { groups, progress } from './taskProgress';

export function EditTask({ studio, task }: { studio: Studio; task: TaskDto }) {
  const [editing, edit] = useState<TaskDto>();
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
      edit(undefined);
    } catch {
      setFailed(true);
    } finally {
      setBusy(false);
    }
  };
  return (
    <>
      <Button
        type="text"
        size="small"
        aria-label="编辑任务"
        title="编辑任务"
        icon={<EditOutlined />}
        onClick={() => {
          edit(task);
          setFailed(false);
        }}
      />
      {editing && (
        <Modal
          title="编辑任务"
          width={680}
          open
          confirmLoading={busy}
          okText="保存"
          cancelText="取消"
          onOk={save}
          onCancel={() => !busy && edit(undefined)}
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
            {!!task.allowedTransitions?.length && (
              <>
                <span>任务状态</span>
                <Select
                  aria-label="任务状态"
                  value={editing.status}
                  options={[
                    task.status,
                    ...task.allowedTransitions.filter(
                      (value) =>
                        !['Assigned', 'Reserved'].includes(value) &&
                        !(
                          value === 'Completed' &&
                          (task.activeAssignmentId ||
                            ['Assigned', 'InProgress'].includes(task.status))
                        ),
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
      )}
    </>
  );
}

const views = ['待我处理', '任务看板', '列表'] as const;

type NoticeState = {
  type: 'success' | 'warning';
  message: string;
} | null;

export function TaskTable({ studio }: { studio: Studio }) {
  const { query, setQuery, taskView, setTaskView, ended, setEnded } = studio;
  const search = query.trim().toLowerCase();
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
      const action = info.tone === 'waiting' || info.tone === 'failed' || task.executionView?.hasWaitingRequest;
      return { task, run, info, owner, name, flow, updated, action };
    },
    [latest, owners],
  );

  const activeSlice = studio.activeTasks;
  const endedSlice = studio.endedTasks;

  const activeRows = useMemo(
    () =>
      activeSlice.items
        .map(toRow)
        .filter((r) => r.info.tone !== 'done')
        .sort((a, b) => b.updated - a.updated),
    [activeSlice.items, toRow],
  );

  const endedRows = useMemo(
    () => endedSlice.items.map(toRow).filter((r) => r.info.tone === 'done'),
    [endedSlice.items, toRow],
  );

  const searchRows = useMemo(
    () =>
      studio.tasks
        .map(toRow)
        .sort((a, b) => b.updated - a.updated),
    [studio.tasks, toRow],
  );

  const pending = useMemo(
    () => activeRows.filter((r) => r.action),
    [activeRows],
  );

  const unavailable = activeRows.some(({ task }) => task.executionView?.isComplete === false);
  const incomplete = studio.failed || studio.overviewError || activeSlice.failed ||
    !activeSlice.loaded || activeSlice.loading || activeSlice.hasMore || activeSlice.totalCount !== activeRows.length ||
    activeRows.some(({ task }) => !task.executionView?.isComplete);
  const activeTotal = Math.max(activeSlice.totalCount, activeRows.length);
  const endedTotal = Math.max(endedSlice.totalCount, endedRows.length);
  const listTotal = activeTotal + endedTotal;

  const board = !search && taskView === '任务看板';
  const inbox = !search && taskView === '待我处理';
  const listView = !search && taskView === '列表';
  const isEndedList = listView && ended;
  const isActiveList = listView && !ended;

  const filtered = useMemo(() => {
    if (search) {
      return searchRows.filter(({ task, info, name, flow }) =>
        [
          task.title,
          task.taskId,
          task.description,
          name,
          flow,
          info.label,
          info.node,
        ].some((value) => value?.toLowerCase().includes(search)),
      );
    }
    if (inbox) return pending;
    if (board || isActiveList) return activeRows;
    return endedRows;
  }, [search, searchRows, inbox, pending, board, isActiveList, activeRows, endedRows]);

  // 切出「已结束」列表或切换工作空间时清空批量勾选与待确认删除弹窗。
  useEffect(() => {
    if (!isEndedList) {
      setSelectedIds([]);
      setPendingDelete([]);
    }
  }, [isEndedList, studio.workspaceId]);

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

  const currentKind = isEndedList
    ? ('ended' as const)
    : isActiveList || board || inbox
      ? ('active' as const)
      : undefined;
  const currentSlice = isEndedList
    ? endedSlice
    : isActiveList || board || inbox
      ? activeSlice
      : undefined;

  // 滚动触底自动加载下一页（与手动「加载更多」按钮协同）。
  useEffect(() => {
    if (!currentKind || !currentSlice?.hasMore) return;
    if (currentSlice.loading || currentSlice.loadingMore || currentSlice.failed)
      return;
    const node = sentinelRef.current;
    if (!node || typeof IntersectionObserver === 'undefined') return;
    const observer = new IntersectionObserver(
      (entries) => {
        if (entries.some((entry) => entry.isIntersecting)) {
          void studio.loadMoreTasks(currentKind);
        }
      },
      { rootMargin: '120px' },
    );
    observer.observe(node);
    return () => observer.disconnect();
  }, [
    currentKind,
    currentSlice?.hasMore,
    currentSlice?.loading,
    currentSlice?.loadingMore,
    currentSlice?.failed,
    studio.loadMoreTasks,
  ]);

  const retry = () => {
    setNotice(null);
    void studio.reloadTasks();
    studio.refresh();
  };
  const showList = () => {
    setTaskView('列表');
    setEnded(false);
    setQuery('');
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
    const succeededIds: string[] = [];
    const failedTitles: string[] = [];
    for (const task of archivable) {
      try {
        const updated = await archiveTask(studio.workspaceId, task.taskId, {
          expectedVersion: task.version,
        });
        studio.remember(updated);
        succeededIds.push(task.taskId);
      } catch {
        failedTitles.push(task.title);
      }
    }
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
    for (const task of targets) {
      try {
        await deleteTask(studio.workspaceId, task.taskId);
        succeededIds.push(task.taskId);
      } catch {
        failedTitles.push(task.title);
      }
    }
    if (succeededIds.length > 0) {
      studio.forgetTasks(succeededIds);
      const removedSet = new Set(succeededIds);
      setSelectedIds((prev) => prev.filter((id) => !removedSet.has(id)));
    }
    if (failedTitles.length === 0) {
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
    run,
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

    if (isEndedList) {
      const checked = selectedIds.includes(task.taskId);
      const canArchive = canApplyCommand(task.status, 'Archive');
      return (
        <div
          key={task.taskId}
          className="ps-columns ps-ended-cols ps-task-line ps-ended-line"
          data-selected={checked || undefined}
        >
          <span className="ps-select-cell">
            <Checkbox
              aria-label={`选择 ${task.title}`}
              checked={checked}
              disabled={acting !== null}
              onChange={(e) => toggleSelectOne(task.taskId, e.target.checked)}
            />
          </span>
          <button
            type="button"
            className="ps-task-trigger"
            onClick={() => studio.open('details', task)}
          >
            <strong>{task.title}</strong>
            {flow && flow !== task.title && <small>{flow}</small>}
          </button>
          <span className="ps-step" data-tone={info.tone}>
            {info.node || info.label}
            {info.node && <small>{info.label}</small>}
          </span>
          <span className="ps-owner" title={name}>
            {owner && <ProfileAvatar agent={owner} size={22} />}
            {name}
          </span>
          <span className="ps-ended-tail">
            <time title={when.toLocaleString()}>{timeText}</time>
            <span className="ps-row-actions">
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
            </span>
          </span>
        </div>
      );
    }

    const node =
      inbox &&
      run?.nodes.find((n) =>
        normalizeNodeStatus(n.status).startsWith('awaiting'),
      );
    const action = node
      ? normalizeNodeStatus(node.status) !== 'awaitingHumanInput'
        ? '查看并决定'
        : '回复问题'
      : task.status === 'NeedsReview'
        ? '查看交付'
        : '查看详情';
    return (
      <button
        type="button"
        key={task.taskId}
        className={board ? 'ps-ticket' : 'ps-columns ps-task-line'}
        onClick={() =>
          studio.open(
            'details',
            task,
            node ? node.nodeId : undefined,
            node && run ? run.runId : undefined,
          )
        }
      >
        <span>
          <strong>{task.title}</strong>
          {flow && flow !== task.title && <small>{flow}</small>}
          {inbox && task.blockerReason && <small>{task.blockerReason}</small>}
        </span>
        <span className="ps-step" data-tone={info.tone}>
          {info.node || info.label}
          {info.node && <small>{info.label}</small>}
        </span>
        <span className="ps-owner" title={name}>
          {owner && <ProfileAvatar agent={owner} size={22} />}
          {name}
        </span>
        {inbox ? (
          <span className="ps-action">{action} ›</span>
        ) : (
          <time title={when.toLocaleString()}>{timeText}</time>
        )}
      </button>
    );
  };

  return (
    <section className="ps-list">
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
            aria-pressed={!search && view === taskView}
            onClick={() => {
              setQuery('');
              setTaskView(view);
            }}
          >
            {view}{' '}
            {view === '待我处理'
              ? incomplete ? '同步中' : pending.length
              : view === '任务看板'
                ? activeSlice.failed || !activeSlice.loaded || activeSlice.loading ? '同步中' : activeTotal
                : listTotal}
          </button>
        ))}
        <Input
          prefix={<SearchOutlined />}
          allowClear
          value={query}
          onChange={(e) => setQuery(e.target.value)}
          placeholder="搜索全部任务，含已结束"
        />
      </div>
      {(studio.failed || studio.overviewError || unavailable) && (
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
      {search ? (
        <p>搜索结果 · {filtered.length}</p>
      ) : (
        taskView === '列表' && (
          <div className="ps-filter">
            <Button
              size="small"
              type={!ended ? 'default' : 'text'}
              onClick={() => setEnded(false)}
            >
              当前 {activeTotal}
            </Button>
            <Button
              size="small"
              type={ended ? 'default' : 'text'}
              onClick={() => setEnded(true)}
            >
              已结束 {endedTotal}
            </Button>
          </div>
        )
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
        <div
          className={
            isEndedList
              ? 'ps-columns ps-ended-cols ps-headings'
              : 'ps-columns ps-headings'
          }
        >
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
          <span>当前进展</span>
          <span>执行者</span>
          <span>
            {inbox ? '下一步' : isEndedList ? '更新与操作' : '更新'}
          </span>
        </div>
      )}
      <div className={board ? 'ps-board' : ''}>
        {Object.entries(groups).map(([tone, label]) => {
          const group = filtered.filter((r) => r.info.tone === tone);
          if (!group.length && (!board || tone === 'done')) return null;
          const groupCountText =
            isEndedList && tone === 'done' && endedTotal > group.length
              ? `${group.length} / ${endedTotal}`
              : String(group.length);
          return (
            <section key={tone}>
              <h4 className="ps-group" data-tone={tone}>
                {label} <small>{board && incomplete ? '同步中' : groupCountText}</small>
              </h4>
              {group.map(renderRow)}
              {board && !incomplete && !group.length && (
                <button type="button" className="ps-link" onClick={showList}>
                  暂无任务 · 查看列表
                </button>
              )}
            </section>
          );
        })}
      </div>
      {!search && currentKind && currentSlice?.hasMore && (
        <div ref={sentinelRef} className="ps-load-more">
          <span>
            已加载 {filtered.length} /{' '}
            {currentKind === 'ended' ? endedTotal : activeTotal}
          </span>
          <Button
            size="small"
            aria-label="加载更多"
            disabled={currentSlice.loading || currentSlice.loadingMore}
            onClick={() => void studio.loadMoreTasks(currentKind)}
          >
            {currentSlice.loadingMore ? '加载中…' : '加载更多'}
          </Button>
        </div>
      )}
      {studio.busy ? (
        <Spin />
      ) : (
        !filtered.length &&
        !((inbox || board) && incomplete) &&
        !studio.failed &&
        !(currentSlice?.hasMore) && (
          <Button
            className="ps-no-results"
            onClick={() =>
              search
                ? setQuery('')
                : inbox || ended
                  ? showList()
                  : studio.open('new')
            }
          >
            {search
              ? '没有匹配项，清空搜索'
              : inbox
                ? '暂无需要你处理的任务，查看任务列表'
                : ended
                  ? '暂无已结束任务，查看当前任务'
                  : '还没有任务，创建第一条'}
          </Button>
        )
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
          确认后将从列表移除所选任务（无历史待规划任务将永久删除，其余任务将归档软删并保留审计记录）。
        </p>
      </Modal>
    </section>
  );
}
