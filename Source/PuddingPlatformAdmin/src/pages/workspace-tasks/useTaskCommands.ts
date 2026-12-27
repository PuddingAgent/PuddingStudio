import { useCallback, useMemo, useState } from 'react';
import { App } from 'antd';
import { errorContent } from '@/components/RecoveryMessage';
import {
  archiveTask,
  assignTask,
  cancelTask,
  markFailedTask,
  reopenTask,
  requeueTask,
  resumeTask,
  runNowTask,
  updateTask,
} from '@/services/platform/api';
import type { TaskActions } from './TaskCard';
import {
  parseTaskError,
  type CommandTaskRequest,
  type TaskCommandWire,
  type TaskDto,
  type WindowDecisionWire,
} from './types';
import type { useTaskSync } from './useTaskSync';

interface AssignmentState {
  task: TaskDto;
  mode: 'assign' | 'runNow';
}

const COMMAND_LABELS: Record<TaskCommandWire, string> = {
  Create: '创建',
  Update: '更新',
  Assign: '指派',
  RunNow: '执行',
  Close: '关闭任务',
  Cancel: '取消',
  Archive: '归档',
  Reopen: '重新打开',
  MarkFailed: '标记失败',
  Resume: '恢复',
  Requeue: '重新排队',
};

type TaskSync = Pick<ReturnType<typeof useTaskSync>, 'setSelectedTask' | 'handleSaved' | 'reconcileTask'>;

export function useTaskCommands(
  workspaceId: string,
  { setSelectedTask, handleSaved, reconcileTask }: TaskSync,
  onEdit: TaskActions['onEdit'],
) {
  const { message, modal } = App.useApp();
  const [assignment, setAssignment] = useState<AssignmentState | null>(null);
  const [markFailed, setMarkFailed] = useState<TaskDto | null>(null);

  // ─── 命令执行（通用） ─────────────────────────────────────────────────
  const executeCommand = useCallback(
    async (task: TaskDto, command: TaskCommandWire, reason?: string) => {
      const body: CommandTaskRequest = {
        expectedVersion: task.version,
        reason,
      };
      const result = await (() => {
        switch (command) {
          case 'Cancel':
            return cancelTask(workspaceId, task.taskId, body);
          case 'Archive':
            return archiveTask(workspaceId, task.taskId, body);
          case 'Reopen':
            return reopenTask(workspaceId, task.taskId, body);
          case 'MarkFailed':
            return markFailedTask(workspaceId, task.taskId, body);
          case 'Resume':
            return resumeTask(workspaceId, task.taskId, body);
          case 'Requeue':
            return requeueTask(workspaceId, task.taskId, body);
          default:
            throw new Error(`不支持的命令：${command}`);
        }
      })();
      return result;
    },
    [workspaceId],
  );

  const handleCommand = useCallback(
    (task: TaskDto, command: TaskCommandWire) => {
      if (command === 'Close') {
        setSelectedTask(task);
        return;
      }
      if (command === 'MarkFailed') {
        setMarkFailed(task);
        return;
      }
      const label = COMMAND_LABELS[command];
      modal.confirm({
        title: `${label}该任务？`,
        content: `任务「${task.title}」将执行「${label}」操作。`,
        okText: label,
        okType: command === 'Cancel' || command === 'Archive' ? 'danger' : 'primary',
        cancelText: '取消',
        onOk: async () => {
          try {
            const result = await executeCommand(task, command);
            handleSaved(result);
            message.success(`${label}成功`);
          } catch (error) {
            const parsed = parseTaskError(error);
            if (parsed.body?.code === 'task.version_conflict') {
              message.error('任务已被更新，已刷新最新状态');
              reconcileTask(task.taskId);
            } else {
              message.error(errorContent(error, `${label}失败`));
            }
          }
        },
      });
    },
    [modal, executeCommand, handleSaved, message, reconcileTask, setSelectedTask],
  );

  // ─── 指派 / 执行 ──────────────────────────────────────────────────────
  const handleAssignmentSubmit = useCallback(
    async (agentId: string, windowDecision?: WindowDecisionWire) => {
      if (!assignment) return;
      const { task, mode } = assignment;
      try {
        const result =
          mode === 'assign'
            ? await assignTask(workspaceId, task.taskId, {
                agentId,
                expectedVersion: task.version,
              }, 'inline')
            : await runNowTask(workspaceId, task.taskId, {
                agentId,
                expectedVersion: task.version,
                windowDecision,
              }, 'inline');
        handleSaved(result);
        message.success(mode === 'assign' ? '指派成功' : '已提交执行');
        setAssignment(null);
      } catch (error) {
        const parsed = parseTaskError(error);
        if (parsed.body?.code === 'task.version_conflict') {
          message.error('任务已被更新，已刷新最新状态');
          setAssignment(null);
          reconcileTask(task.taskId);
        } else {
          message.error(errorContent(error, '操作失败'));
        }
      }
    },
    [assignment, workspaceId, handleSaved, message, reconcileTask],
  );

  const handleMarkFailed = async (reason: string) => {
    if (!markFailed) return;
    try {
      const result = await executeCommand(markFailed, 'MarkFailed', reason);
      handleSaved(result);
      message.success('已标记失败');
      setMarkFailed(null);
    } catch (error) {
      message.error(errorContent(error, '标记失败'));
    }
  };

  const actions: TaskActions = useMemo(
    () => ({
      onOpen: (task) => setSelectedTask(task),
      onEdit,
      onAssign: (task) => setAssignment({ task, mode: 'assign' }),
      onRunNow: (task) => setAssignment({ task, mode: 'runNow' }),
      onToggleAutoDispatch: async (task) => {
        try {
          const updated = await updateTask(workspaceId, task.taskId, {
            expectedVersion: task.version,
            autoDispatchEnabled: !task.autoDispatchEnabled,
          });
          handleSaved(updated);
          message.success(
            updated.autoDispatchEnabled ? '已纳入自动调度' : '已退出自动调度',
          );
        } catch (error) {
          const parsed = parseTaskError(error);
          if (parsed.body?.code === 'task.version_conflict') {
            message.error('任务已被更新，已刷新最新状态');
            void reconcileTask(task.taskId);
          } else {
            message.error(errorContent(error, '自动调度设置失败'));
          }
        }
      },
      onCommand: handleCommand,
    }),
    [handleCommand, handleSaved, message, reconcileTask, workspaceId, onEdit, setSelectedTask],
  );

  return {
    actions,
    assignment: {
      open: assignment !== null,
      mode: assignment?.mode ?? ('assign' as const),
      task: assignment?.task ?? null,
      onCancel: () => setAssignment(null),
      onSubmit: handleAssignmentSubmit,
    },
    markFailed: {
      task: markFailed,
      onCancel: () => setMarkFailed(null),
      onSubmit: handleMarkFailed,
    },
  };
}
