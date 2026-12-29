import { listTaskCatalog } from '@/services/platform/api';
import React, { useState } from 'react';
import { githubError, linkTask, type Account, type Target } from './githubApi';
import { Notice, TaskBadge, useGitHub, useQuery } from './GitHubNavigation';

function TaskPicker({
  workspaceId,
  exclude,
  connect,
  busy,
}: {
  workspaceId: string;
  exclude: string[];
  connect: (id: string) => void;
  busy: boolean;
}) {
  const [text, setText] = useState('');
  const [q, setQuery] = useState('');
  const [cursor, setCursor] = useState<string>();
  const { data, error, retry } = useQuery(
    JSON.stringify([workspaceId, q, cursor]),
    () =>
      listTaskCatalog(workspaceId, {
        scope: 'all',
        q: q || undefined,
        cursor,
        limit: 30,
      }),
  );
  const tasks = data?.items.filter(
    (t) => t.workspaceId === workspaceId && !exclude.includes(t.taskId),
  );
  return (
    <div className="gh-picker">
      <form
        className="gh-row"
        onSubmit={(e) => {
          e.preventDefault();
          setCursor(undefined);
          setQuery(text.trim());
        }}
      >
        <input
          aria-label="搜索已有任务"
          type="search"
          value={text}
          placeholder="输入任务标题或编号"
          onChange={(e) => setText(e.target.value)}
        />
        <button type="submit">查找任务</button>
      </form>
      {!data ? (
        <Notice
          error={error ? '暂时无法读取任务，请重试。' : undefined}
          retry={retry}
        />
      ) : (
        <>
          {!tasks?.length && (
            <p>
              这一页没有可关联的任务。
              <button
                type="button"
                onClick={() => {
                  setCursor(undefined);
                  setQuery('');
                  setText('');
                  retry();
                }}
              >
                重新查找
              </button>
            </p>
          )}
          {tasks?.map((task) => (
            <button
              key={task.taskId}
              type="button"
              disabled={busy}
              onClick={() => connect(task.taskId)}
            >
              关联 {task.displayKey} {task.title}
            </button>
          ))}
          <div className="gh-row">
            {cursor && (
              <button type="button" onClick={() => setCursor(undefined)}>
                返回首页
              </button>
            )}
            {data.nextCursor && (
              <button
                type="button"
                onClick={() => setCursor(data.nextCursor ?? undefined)}
              >
                下一页任务
              </button>
            )}
          </div>
        </>
      )}
    </div>
  );
}

export function LinkedTasks({
  user,
  target,
  ids,
}: {
  user: Account;
  target: Target;
  ids: string[];
}) {
  const navigation = useGitHub();
  const [open, setOpen] = useState(false);
  const [busy, setBusy] = useState(false);
  const [hint, setError] = useState('');
  const update = async (id: string, remove = false) => {
    if (busy || !user.write) return;
    setBusy(true);
    setError('');
    try {
      await linkTask(user, target, id, remove);
      navigation.studio?.refreshGitHub();
      setOpen(false);
    } catch (reason) {
      setError(githubError(reason));
    } finally {
      setBusy(false);
    }
  };
  return (
    <section>
      <div className="gh-row">
        <h3>关联任务 · {ids.length}</h3>
        {user.write && (
          <button
            type="button"
            aria-expanded={open}
            onClick={() => setOpen(!open)}
          >
            {open ? '收起任务列表' : '关联已有任务'}
          </button>
        )}
      </div>
      {hint && <p role="alert">{hint}</p>}
      {ids.map((id, index) => (
        <div className="gh-row" key={id}>
          <TaskBadge
            ordinal={index + 1}
            id={id}
            onOpen={() => navigation.task(id)}
          />
          {user.write && (
            <button
              type="button"
              disabled={busy}
              onClick={() => update(id, true)}
            >
              解除关联
            </button>
          )}
        </div>
      ))}
      {user.write && open && (
        <TaskPicker
          workspaceId={target.workspaceId}
          exclude={ids}
          connect={update}
          busy={busy}
        />
      )}
    </section>
  );
}
