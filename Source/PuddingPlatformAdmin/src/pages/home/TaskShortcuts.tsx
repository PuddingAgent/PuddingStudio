import { history } from '@umijs/max';
import { Button } from 'antd';
import React from 'react';
import { verified } from '@/components/tasks/taskListPagination';
import { bucketLabels } from '@/services/platform/taskExecution';
import { listTaskCatalog } from '@/services/platform/api';
import { buildTasksPath, taskFilters } from '@/utils/taskNavigation';
import { buildWorkspacePath } from '@/utils/workspaceNavigation';
import { useHomeStyles } from './styles';

const entries = [
  { key: 'pending', title: '待我处理' },
  { key: 'running', title: bucketLabels.Running },
] as const;

function TaskShortcut({
  workspaceId,
  entry,
}: {
  workspaceId: string;
  entry: (typeof entries)[number];
}) {
  const { styles } = useHomeStyles();
  const [count, setCount] = React.useState<number | string>('…');
  React.useEffect(() => {
    let active = true;
    listTaskCatalog(workspaceId, {
      scope: 'active',
      ...taskFilters[entry.key],
      limit: 1,
    })
      .then((page) => {
        if (active)
          setCount(verified(page, 'active') ? page.counts.active : '暂不可用');
      })
      .catch(() => {
        if (active) setCount('暂不可用');
      });
    return () => {
      active = false;
    };
  }, [entry.key, workspaceId]);

  return (
    <button
      type="button"
      className={styles.taskShortcut}
      onClick={() =>
        history.push(buildTasksPath(workspaceId), { taskEntry: entry.key })
      }
    >
      <span>{entry.title}</span>
      <strong>{count}</strong>
    </button>
  );
}

export function TaskShortcuts({
  workspaceId,
  name,
  loading,
}: {
  workspaceId?: string;
  name?: string;
  loading: boolean;
}) {
  const { styles } = useHomeStyles();
  if (loading)
    return <span className={styles.statusCaption}>正在加载工作区…</span>;
  if (!workspaceId)
    return (
      <Button onClick={() => history.push(buildWorkspacePath())}>
        选择可用工作区查看任务
      </Button>
    );
  return (
    <div>
      <div className={styles.statusCaption}>
        {name || workspaceId} · 当前任务
      </div>
      <div className={styles.taskShortcuts}>
        {entries.map((entry) => (
          <TaskShortcut
            key={entry.key}
            workspaceId={workspaceId}
            entry={entry}
          />
        ))}
      </div>
    </div>
  );
}
