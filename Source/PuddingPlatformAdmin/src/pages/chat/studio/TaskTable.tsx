import './discussion.less';
import React, { useState } from 'react';
import { Button, Input, Select, Spin, Alert, Modal } from 'antd';
import {
  EditOutlined,
  PlusOutlined,
  ReloadOutlined,
  SearchOutlined,
} from '@ant-design/icons';
import { updateTask } from '@/services/platform/api';
import {
  TASK_STATUS_LABELS,
  normalizeNodeStatus,
} from '@/services/platform/taskStatus';
import type { TaskDto } from '../../workspace-tasks/types';
import { getAgentName } from '../utils/chatStateUtils';
import { ProfileAvatar } from '../components/ProfileAvatar';
import type { Studio } from './StudioContext';
import { TaskMarkdownEditor } from './TaskMarkdownEditor';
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
export function TaskTable({ studio }: { studio: Studio }) {
  const { query, setQuery, taskView, setTaskView, ended, setEnded } = studio;
  const search = query.trim().toLowerCase();
  // Snapshots arrive newest first. Keep an older unresolved approval reachable after a retry.
  const latest = new Map<string, Studio['snapshots'][number]>();
  for (const run of studio.snapshots) {
    if (!run.taskId) continue;
    const previous = latest.get(run.taskId);
    if (
      !previous ||
      (progress(undefined, run).tone === 'waiting' &&
        progress(undefined, previous).tone !== 'waiting')
    )
      latest.set(run.taskId, run);
  }
  const owners = new Map(studio.agents.map((a) => [a.agentId, a]));
  const rows = studio.tasks
    .map((task) => {
      const run = latest.get(task.taskId);
      const info = progress(task, run);
      const owner = owners.get(task.preferredAgentId || '');
      const name = owner ? getAgentName(owner) : '未指定';
      const flow = run?.definition?.title || run?.title;
      const updated = Math.max(
        Date.parse(task.updatedAtUtc),
        run ? Date.parse(run.updatedAtUtc) : 0,
      );
      const action = info.tone === 'waiting' || info.tone === 'failed';
      return { task, run, info, owner, name, flow, updated, action };
    })
    .sort((a, b) => b.updated - a.updated);
  const pending = rows.filter((r) => r.action);
  const done = rows.filter((r) => r.info.tone === 'done').length;
  const board = !search && taskView === '任务看板';
  const inbox = !search && taskView === '待我处理';
  const filtered = search
    ? rows.filter(({ task, info, name, flow }) =>
        [
          task.title,
          task.taskId,
          task.description,
          name,
          flow,
          info.label,
          info.node,
        ].some((value) => value?.toLowerCase().includes(search)),
      )
    : inbox
      ? pending
      : rows.filter(
          (r) => (r.info.tone === 'done') === (board ? false : ended),
        );
  const retry = () => {
    void studio.fetchTasks(true);
    studio.refresh();
  };
  const showList = () => {
    setTaskView('列表');
    setEnded(false);
    setQuery('');
  };
  const renderRow = ({
    task,
    run,
    info,
    owner,
    name,
    flow,
    updated,
  }: (typeof rows)[number]) => {
    const when = new Date(updated);
    const node =
      inbox &&
      run?.nodes.find((n) =>
        normalizeNodeStatus(n.status).startsWith('awaiting'),
      );
    const action = node
      ? info.label.includes('审批')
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
        <span className="ps-owner">
          {owner && <ProfileAvatar agent={owner} size={22} />}
          {name}
        </span>
        {inbox ? (
          <span className="ps-action">{action} ›</span>
        ) : (
          <time title={when.toLocaleString()}>
            {when.toDateString() === new Date().toDateString()
              ? when.toLocaleTimeString('zh-CN', {
                  hour: '2-digit',
                  minute: '2-digit',
                })
              : when.toLocaleDateString('zh-CN')}
          </time>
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
              ? pending.length
              : view === '任务看板'
                ? rows.length - done
                : rows.length}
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
      {(studio.failed || studio.overviewError) && (
        <Alert
          type="warning"
          message={
            studio.failed
              ? '任务未能完整加载'
              : '部分工作流的最新进度暂时不可用'
          }
          action={<Button onClick={retry}>重试</Button>}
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
              当前 {rows.length - done}
            </Button>
            <Button
              size="small"
              type={ended ? 'default' : 'text'}
              onClick={() => setEnded(true)}
            >
              已结束 {done}
            </Button>
          </div>
        )
      )}
      {!board && filtered.length > 0 && (
        <div className="ps-columns ps-headings">
          <span>任务</span>
          <span>当前进展</span>
          <span>首选智能体</span>
          <span>{inbox ? '下一步' : '更新'}</span>
        </div>
      )}
      <div className={board ? 'ps-board' : ''}>
        {Object.entries(groups).map(([tone, label]) => {
          const group = filtered.filter((r) => r.info.tone === tone);
          if (!group.length && (!board || tone === 'done')) return null;
          return (
            <section key={tone}>
              <h4 className="ps-group" data-tone={tone}>
                {label} <small>{group.length}</small>
              </h4>
              {group.map(renderRow)}
              {board && !group.length && (
                <button type="button" className="ps-link" onClick={showList}>
                  暂无任务 · 查看列表
                </button>
              )}
            </section>
          );
        })}
      </div>
      {studio.busy ? (
        <Spin />
      ) : (
        !filtered.length &&
        !studio.failed && (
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
    </section>
  );
}
