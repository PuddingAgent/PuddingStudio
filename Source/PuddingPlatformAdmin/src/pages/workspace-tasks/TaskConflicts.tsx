import { worktreeName } from '@/components/git/worktreeName';
import { Alert, Button, Checkbox, Space } from 'antd';
import React, { useCallback, useEffect, useRef, useState } from 'react';
import { ConflictSummary } from '@/components/tasks/ConflictSummary';
import { getTaskConflicts, type TaskResourceConflict } from '@/services/platform/taskResourcesApi';
import type { TaskDto } from './types';

type Snapshot = { key: string; hits: TaskResourceConflict[]; failed?: boolean };

export function useTaskConflicts(workspace: string, taskId?: string | null, version?: number) {
  const key = JSON.stringify([workspace, taskId, version]);
  const generation = useRef(0);
  const [snapshot, setSnapshot] = useState<Snapshot>();
  const [accepted, setAccepted] = useState(false);
  const current = snapshot?.key === key ? snapshot : undefined;
  const check = useCallback(async () => {
    const ticket = ++generation.current;
    if (!taskId) return;
    try {
      const hits = await getTaskConflicts(workspace, taskId);
      if (ticket !== generation.current) return;
      if (!Array.isArray(hits)) throw new Error();
      setSnapshot({ key, hits });
      return hits;
    } catch {
      if (ticket === generation.current) setSnapshot({ key, hits: [], failed: true });
      return undefined;
    }
  }, [workspace, taskId, key]);

  useEffect(() => {
    setSnapshot(undefined);
    setAccepted(false);
    void check();
    return () => { ++generation.current; };
  }, [check]);

  const disabled = Boolean(taskId && (!current || current.failed || (current.hits.length && !accepted)));
  // Acknowledgement covers exactly the set that was visible at click time.
  const beforeSubmit = async () => {
    if (!taskId) return true;
    if (disabled) return false;
    const hits = await check();
    if (!hits || (hits.length && JSON.stringify(hits) !== JSON.stringify(current?.hits))) {
      setAccepted(false);
      return false;
    }
    return true;
  };

  function warning(confirm = false) {
    if (!taskId) return null;
    if (!current) return <span role="status">正在检查并发冲突…</span>;
    if (current.failed) return (
      <Alert showIcon type="error" message="暂时无法检查冲突，请重试。"
        action={<Button size="small" onClick={() => void check()}>重试</Button>} />
    );
    if (!current.hits.length) return null;
    return (
      <Alert type="warning" showIcon message="可能与其他任务同时修改相同资源" description={
        <Space direction="vertical" size={6} style={{ overflowWrap: 'anywhere' }}>
          <ConflictSummary workspace={workspace} hits={current.hits} />
          {confirm && (
            <Checkbox checked={accepted} onChange={event => setAccepted(event.target.checked)}>
              已核对以上冲突，继续执行
            </Checkbox>
          )}
        </Space>
      } />
    );
  }
  return { disabled, beforeSubmit, warning, check };
}

export function TaskConflictDetails({ workspace, task }: { workspace: string; task: TaskDto }) {
  const ended = ['Completed', 'Failed', 'Archived', 'Cancelled', 'Closed'].includes(task.status);
  const { warning, check } = useTaskConflicts(workspace, ended ? null : task.taskId, task.version);
  useEffect(() => {
    if (ended) return;
    const timer = window.setInterval(() => void check(), 15000);
    return () => window.clearInterval(timer);
  }, [ended, check]);
  return (
    <>
      {warning()}
      {(task.writeScopes?.length || task.repositoryId || task.branch || task.worktree) ? (
        <div style={{ overflowWrap: 'anywhere' }}>
          <strong>计划修改</strong>
          {task.repositoryId && <div>仓库 · {task.repositoryId}</div>}
          {!!task.writeScopes?.length && <div>路径 · {task.writeScopes.join('、')}</div>}
          {task.worktree && <div>工作树 · {worktreeName(task.worktree)}</div>}
          {task.branch && <div>分支 · {task.branch}</div>}
        </div>
      ) : null}
    </>
  );
}
