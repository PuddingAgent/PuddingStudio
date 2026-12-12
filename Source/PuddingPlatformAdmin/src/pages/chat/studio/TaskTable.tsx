import React, { useState } from 'react';
import { Button, Input, Select, Spin, Alert, Modal } from 'antd';
import {
  PlusOutlined,
  ReloadOutlined,
  SearchOutlined,
} from '@ant-design/icons';
import { updateTask } from '@/services/platform/api';
import { TASK_STATUS_LABELS } from '@/services/platform/taskStatus';
import type { TaskDto } from '../../workspace-tasks/types';
import { getAgentName } from '../utils/chatStateUtils';
import { ProfileAvatar } from '../components/ProfileAvatar';
import type { Studio } from './StudioContext';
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
        onClick={() => {
          edit(task);
          setFailed(false);
        }}
      >
        编辑任务
      </Button>
      {editing && (
        <Modal
          title="编辑任务"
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
            <label>
              任务说明
              <Input.TextArea
                value={editing.description}
                autoSize={{ minRows: 2, maxRows: 7 }}
                onChange={(e) =>
                  edit({ ...editing, description: e.target.value })
                }
              />
            </label>
            <span>负责人</span>
            <Select
              aria-label="负责人"
              placeholder="未指定"
              value={editing.preferredAgentId}
              options={studio.agents.map((a) => ({
                label: getAgentName(a),
                value: a.agentId,
                disabled: !a.isEnabled,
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
                  options={[task.status, ...task.allowedTransitions].map(
                    (value) => ({ value, label: TASK_STATUS_LABELS[value] }),
                  )}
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

export function TaskTable({ studio }: { studio: Studio }) {
  const { query, setQuery, ended, setEnded } = studio;
  const search = query.trim().toLowerCase();
  const latest = new Map(
    studio.snapshots
      .slice()
      .reverse()
      .map((r) => [r.taskId, r]),
  );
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
      return { task, info, owner, name, flow, updated };
    })
    .sort((a, b) => b.updated - a.updated);
  const done = rows.filter((r) => r.info.tone === 'done').length;
  const filtered = rows.filter(({ task, info, name, flow }) =>
    search
      ? [task.title, task.description, flow, name, info.label, info.node].some(
          (value) => value?.toLowerCase().includes(search),
        )
      : (info.tone === 'done') === ended,
  );
  const retry = () => {
    void studio.fetchTasks(true);
    studio.refresh();
  };
  return (
    <section className="ps-list">
      <div className="ps-row">
        <h2>任务管理</h2>
        <div className="ps-stretch" />
        <Button
          type="text"
          aria-label="刷新任务"
          icon={<ReloadOutlined />}
          loading={studio.busy}
          onClick={retry}
        />
        <Button icon={<PlusOutlined />} onClick={() => studio.open('new')}>
          新任务
        </Button>
      </div>
      <div className="ps-task-tools">
        {search ? (
          <strong>全部结果 · {filtered.length}</strong>
        ) : (
          <>
            <button
              type="button"
              aria-pressed={!ended}
              onClick={() => setEnded(false)}
            >
              当前 {rows.length - done}
            </button>
            <button
              type="button"
              aria-pressed={ended}
              onClick={() => setEnded(true)}
            >
              已结束 {done}
            </button>
          </>
        )}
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
      <div className="ps-columns ps-headings">
        <span>任务与工作流</span>
        <span>当前进展</span>
        <span>负责人</span>
        <span>更新</span>
      </div>
      {Object.entries(groups).map(([tone, label]) => {
        const group = filtered.filter((r) => r.info.tone === tone);
        if (!group.length) return null;
        return (
          <section key={tone}>
            <h4 className="ps-group" data-tone={tone}>
              {label} <small>{group.length}</small>
            </h4>
            {group.map(({ task, info, owner, name, flow, updated }) => (
              <button
                type="button"
                key={task.taskId}
                className="ps-columns ps-task-line"
                onClick={() => studio.open('details', task)}
              >
                <span>
                  <strong>{task.title}</strong>
                  {flow && flow !== task.title && <small>{flow}</small>}
                </span>
                <span className="ps-step" data-tone={tone}>
                  {info.node || info.label}
                  {info.node && <small>{info.label}</small>}
                </span>
                <span className="ps-owner">
                  {owner && <ProfileAvatar agent={owner} size={24} />}
                  {name}
                </span>
                <time title={new Date(updated).toLocaleString()}>
                  {new Date(updated).toLocaleDateString('zh-CN') ===
                  new Date().toLocaleDateString('zh-CN')
                    ? new Date(updated).toLocaleTimeString('zh-CN', {
                        hour: '2-digit',
                        minute: '2-digit',
                      })
                    : new Date(updated).toLocaleDateString('zh-CN')}
                </time>
              </button>
            ))}
          </section>
        );
      })}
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
                : ended
                  ? setEnded(false)
                  : studio.open('new')
            }
          >
            {search
              ? '没有匹配项，清空搜索'
              : ended
                ? '暂无已结束任务，查看当前任务'
                : '暂无当前任务，新建任务'}
          </Button>
        )
      )}
    </section>
  );
}
