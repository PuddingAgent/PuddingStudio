import React, { useCallback } from 'react';
import { App, Button } from 'antd';
import { batchUpdateTasks, deleteTask } from '@/services/platform/api';
import { TASK_STATUS_LABELS, type TaskDto, type TaskStatusWire } from './types';
import { updateBatches } from './workbench';
import type { useTaskSync } from './useTaskSync';

export function useTaskBatchActions(
  workspaceId: string,
  { afterBatchRemove, afterBatchStatus }: Pick<ReturnType<typeof useTaskSync>, 'afterBatchRemove' | 'afterBatchStatus'>,
  reloadTasks: () => void,
) {
  const { message } = App.useApp();

  const handleBatchRemove = useCallback(
    async (tasks: TaskDto[]) => {
      const succeededIds: string[] = [];
      let archived = 0;
      const failedTitles: string[] = [];
      for (const task of tasks) {
        try {
          if ((await deleteTask(workspaceId, task.taskId)).action === 'archived') archived++;
          succeededIds.push(task.taskId);
        } catch {
          failedTitles.push(task.title);
        }
      }
      if (succeededIds.length > 0) afterBatchRemove(succeededIds);

      if (archived && !failedTitles.length) {
        message.success(archived + ' 个任务已归档并保留历史，已删除 ' + (succeededIds.length - archived) + ' 个');
      } else if (failedTitles.length === 0) {
        message.success(`已移除 ${succeededIds.length} 个任务`);
      } else {
        message.warning(
          `${succeededIds.length} 个已移除，${failedTitles.length} 个失败`,
        );
      }
    },
    [workspaceId, message, afterBatchRemove],
  );

  const handleBatchStatus = useCallback(
    async (tasks: TaskDto[], status: TaskStatusWire) => {
      const results = await updateBatches(tasks, { status }, body => batchUpdateTasks(workspaceId, body));
      const succeeded = results.filter(item => item.succeeded).length;
      afterBatchStatus(results);

      if (succeeded === results.length) {
        message.success(`已更新 ${succeeded} 个任务状态为 ${TASK_STATUS_LABELS[status]}`);
      } else {
        const conflicts = results.filter(item => item.code === 'task.version_conflict').length;
        const reason = conflicts ? `其中 ${conflicts} 个已被其他人修改。` : '';
        message.warning({
          content: <>已更新 {succeeded} 个，{results.length - succeeded} 个未确认成功。{reason}请核对最新状态后重试。
            <Button type="link" size="small" onClick={() => reloadTasks()}>刷新列表</Button>
          </>,
          duration: 6,
        });
      }
    },
    [workspaceId, reloadTasks, afterBatchStatus, message],
  );

  return { handleBatchRemove, handleBatchStatus };
}
