import React from 'react';
import { message } from 'antd';
import { githubError, linkTask } from '@/components/github/githubApi';
import { formatTaskDisplayKey } from '@/components/tasks/taskNumber';
import TaskEditorWorkspace from '@/components/tasks/TaskEditorWorkspace';
import { TASK_STATUS_LABELS } from '@/services/platform/taskStatus';
import type { TaskDto } from '@/contracts/tasks';
import type { TaskEditorPage } from './tabModel';
import type { Studio } from './useStudioState';

/** A GitHub association belongs to exactly one draft, including when tabs are switched. */
export function EditTask({ studio, page, tabKey }: {
  studio: Studio;
  page: TaskEditorPage;
  tabKey: string;
}) {
  const { tabs } = studio;
  const saved = (task: TaskDto) => {
    studio.remember(task);
    tabs.finishEditor(tabKey, false, task);
    const source = page.github;
    if (!source || studio.readOnly || task.workspaceId !== source.target.workspaceId) return;
    const attach = async () => {
      try {
        await linkTask(source.user, source.target, task.taskId);
        studio.refreshGitHub();
        message.success('任务已关联到 GitHub');
      } catch (error) {
        message.warning({
          content: <>任务已创建，关联未完成。{githubError(error)} <button type="button" onClick={attach}>重试关联</button></>,
          duration: 10,
        });
      }
    };
    void attach();
  };
  return (
    <TaskEditorWorkspace
      open embedded active={tabs.current.key === tabKey}
      workspaceId={page.workspaceId} task={page.task ?? null} draftId={page.draftId}
      initialSection={page.initialSection} agents={studio.agents} defaults={page.defaults} prefill={page.prefill}
      parentOptions={page.parentOptions} draftText={page.draftText}
      taskRefs={studio.tasks.map(item => ({
        number: formatTaskDisplayKey(item), title: item.title, status: TASK_STATUS_LABELS[item.status],
      })).filter(ref => ref.number)}
      onState={state => tabs.editorChanged(tabKey, state)}
      confirmClose={tabs.closing === tabKey}
      onContinue={() => tabs.continueEditing(page)}
      onClose={keep => tabs.finishEditor(tabKey, !!keep)}
      onSaved={saved}
    />
  );
}
