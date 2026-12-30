import { message } from 'antd';
import React, { useContext } from 'react';
import { githubError, linkTask } from '@/components/github/githubApi';
import { GitNavigationContext } from '@/components/git/GitNavigation';
import type { TaskDto } from '@/contracts/tasks';
import { MessageTaskContext } from '../components/MessageTaskContext';
import { SideOpener } from '../documents/SideOpener';
import type { TaskTools } from './StudioTasks';
import { useStudioState, type StudioProps, type Studio } from './useStudioState';

export type { Panel, SideTarget, Studio } from './useStudioState';

const Tasks =
  process.env.NODE_ENV === 'test'
    ? (require('./StudioTasks')
        .default as typeof import('./StudioTasks').default)
    : React.lazy(() => import('./StudioTasks'));
type TaskHost = { taskTools?: TaskTools };
const Context = React.createContext<(Studio & TaskHost) | null>(null);
export const useStudio = () => useContext(Context);

export function TaskDetailContent() {
  const studio = useStudio()!;
  if (studio.view?.panel !== 'details') return null;
  return (
    <React.Suspense fallback={<span>正在加载任务…</span>}>
      <Tasks tools={studio.taskTools} studio={studio} />
    </React.Suspense>
  );
}

export const StudioProvider: React.FC<StudioProps & TaskHost> = (props) => {
  const state = { ...useStudioState(props), taskTools: props.taskTools };
  // Only the new-task dialog receives this save callback. Closing it drops the association.
  const source = state.dialog?.github;
  const rememberSaved = (saved: TaskDto) => {
    state.remember(saved);
    if (!source || state.readOnly || saved.workspaceId !== source.target.workspaceId) return;
    const attach = async () => {
      try {
        await linkTask(source.user, source.target, saved.taskId);
        state.refreshGitHub();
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
  const canDraft = state.tabs.current.page.kind === 'chat' && state.workspaceId && !state.readOnly;
  return (
    <Context.Provider value={state}>
      <GitNavigationContext.Provider value={state.gitNavigation}>
      <SideOpener.Provider value={state.openSide}>
        <MessageTaskContext.Provider value={canDraft ? state.fromMessage : undefined}>
          {props.children}
        </MessageTaskContext.Provider>
      </SideOpener.Provider>
      </GitNavigationContext.Provider>
      {state.dialog && (!source || source.target.workspaceId === state.workspaceId) && (
        <React.Suspense fallback={null}>
          <Tasks tools={props.taskTools} key={state.workspaceId} studio={{ ...state, view: state.dialog, remember: source ? rememberSaved : state.remember }} />
        </React.Suspense>
      )}
    </Context.Provider>
  );
};
