import React, {
  useCallback,
  useContext,
  useEffect,
  useMemo,
  useRef,
  useState,
} from 'react';
import { mergeRun, pendingNodes } from './runState';
import { useStudioTabs, type TabNavigation } from './useStudioTabs';
import type { AgentStatusChipProjection } from '../components/SessionSidebar';
import type { WorkspaceAgentDto } from '@/services/platform/api';
import type { TaskDto } from '../../workspace-tasks/types';
import type { TaskPipelineRunRecord as Run } from '@/services/platform/pipelineTypes';
import { useTaskCatalog } from './useTaskCatalog';

export type Panel = 'new' | 'tasks' | 'details' | 'launch' | 'graph';
type View = { panel: Panel; task?: TaskDto; nodeId?: string; runId?: string };
type Props = TabNavigation & {
  workingAgentIds?: string[];
  agentStatuses?: Record<string, AgentStatusChipProjection>;
  unreadCounts?: Record<string, number>;
  inputValue?: string;
  onNewSession?: (agentId?: string) => void;
  workspaceId?: string;
  sessionId: string | null;
  title?: string;
  agents: WorkspaceAgentDto[];
  agentId?: string;
  loading: boolean;
  onCreateWorkspace: () => void;
  children: React.ReactNode;
};

const loadPipelines = (): Promise<
  typeof import('@/services/platform/pipelineApi')
> =>
  process.env.NODE_ENV === 'test'
    ? Promise.resolve(require('@/services/platform/pipelineApi'))
    : import('@/services/platform/pipelineApi');
const Tasks =
  process.env.NODE_ENV === 'test'
    ? (require('./StudioTasks')
        .default as typeof import('./StudioTasks').default)
    : React.lazy(() => import('./StudioTasks'));
const Context = React.createContext<ReturnType<typeof useStudioState> | null>(
  null,
);
export const useStudio = () => useContext(Context);

function useStudioState(props: Props) {
  const { workspaceId, sessionId, agentId, loading, onCreateWorkspace } = props;
  const [footer, setFooter] = useState<HTMLDivElement | null>(null);
  const [goal, setGoal] = useState<HTMLDivElement | null>(null);
  const tabs = useStudioTabs(props);
  const page = tabs.current.page;
  const [dialog, setView] = useState<View>();
  const catalog = useTaskCatalog(workspaceId, page.kind === 'tasks');
  const [postDrafts, setPostDrafts] = useState<
    Record<string, import('./discussionApi').PostDraft>
  >({});
  const [drafts, setDrafts] = useState<Record<string, string>>({});
  const [chatDrafts, setChatDrafts] = useState<Record<string, boolean>>({});
  const hasText = !!props.inputValue?.trim();
  useEffect(() => {
    setChatDrafts((old) => ({ ...old, [tabs.chatKey]: hasText }));
  }, [tabs.chatKey, hasText]);
  const [runs, setRuns] = useState<Run[]>([]);
  const [runError, setRunError] = useState(false);
  const [chosen, setChosen] = useState<string>();
  const [revision, setRevision] = useState(0);
  const refresh = useCallback(() => setRevision((n) => n + 1), []);

  useEffect(() => {
    setChosen(undefined);
    setRunError(false);
  }, [workspaceId, sessionId, agentId]);
  useEffect(() => {
    setView((current) => (current?.panel === 'graph' ? undefined : current));
  }, [workspaceId, sessionId, agentId, tabs.current.key]);

  const watching = tabs.deck.items.some(
    (t) => t.page.kind === 'detail' || t.page.kind === 'tasks',
  );
  const [overviewError, setOverviewError] = useState(false);
  useEffect(() => {
    if (!watching || !workspaceId) return;
    let alive = true;
    let timer: number;
    const poll = async () => {
      try {
        if (document.hidden) return;
        const api = await loadPipelines();
        const latest = await api.listPipelineRuns(workspaceId, undefined, 50);
        if (alive) {
          setOverviewError(false);
          setRuns((old) =>
            latest
              .filter((r) => r.workspaceId === workspaceId)
              .reduce(mergeRun, old),
          );
        }
      } catch {
        if (alive) setOverviewError(true);
      } finally {
        if (alive) timer = window.setTimeout(poll, 30000);
      }
    };
    void poll();
    return () => {
      alive = false;
      window.clearTimeout(timer);
    };
  }, [watching, workspaceId, revision]);

  const view: View | undefined =
    page.kind === 'tasks'
      ? { panel: 'tasks' }
      : page.kind === 'detail'
        ? {
            panel: 'details',
            task:
              catalog.tasks.find(
                (t) => t.taskId === (page.task?.taskId || page.taskId),
              ) || page.task,
            runId: page.runId,
            nodeId: page.nodeId,
          }
        : undefined;

  // A task opened from the sidebar never becomes the destination of a chat reply.
  // Only an exact conversation match can attach a graph to the timeline.
  const scoped = useMemo(
    () =>
      runs.filter(
        (r) =>
          r.workspaceId === workspaceId &&
          (sessionId ? r.rootSessionId === sessionId : r.runId === chosen),
      ),
    [runs, workspaceId, sessionId, chosen],
  );
  const active = scoped.find((r) => r.runId === chosen) ?? scoped[0];
  const pending = useMemo(() => pendingNodes(scoped), [scoped]);
  const update = useCallback(
    (run: Run) => {
      if (run.workspaceId === workspaceId)
        setRuns((prev) => mergeRun(prev, run));
    },
    [workspaceId],
  );
  useEffect(() => {
    if (!workspaceId || !sessionId) return;
    let alive = true;
    let timer: number;
    // An agent can start a workflow mid-turn. Discover it before the chat
    // stream ends, then let the run's event stream carry node updates.
    const discover = async () => {
      try {
        if (document.hidden && loading) return;
        const api = await loadPipelines();
        const latest = await api.listPipelineRuns(
          workspaceId,
          undefined,
          8,
          sessionId,
        );
        if (!alive) return;
        setRunError(false);
        setRuns((old) =>
          latest
            .filter((r) => r.rootSessionId === sessionId)
            .reduce(mergeRun, old),
        );
      } catch {
        if (alive) setRunError(true);
      } finally {
        if (alive && loading) timer = window.setTimeout(discover, 10000);
      }
    };
    timer = window.setTimeout(discover, 240);
    return () => {
      alive = false;
      window.clearTimeout(timer);
    };
  }, [workspaceId, agentId, sessionId, loading, revision]);

  const open = (
    panel: Panel,
    task?: TaskDto,
    nodeId?: string,
    runId?: string,
  ) => {
    if (!workspaceId) {
      onCreateWorkspace();
      return;
    }
    if (panel === 'graph') {
      if (!runId || !scoped.some((r) => r.runId === runId)) return;
      setChosen(runId);
      setView({ panel, runId, nodeId });
      return;
    }
    if (panel === 'new' || panel === 'launch') {
      setView({ panel, task });
      return;
    }
    setView(undefined);
    if (panel === 'tasks' || (!task && !active))
      tabs.activate({ kind: 'tasks' });
    else if (task) {
      tabs.activate({
        kind: 'detail',
        task,
        nodeId,
        runId,
        section: runId || nodeId ? '执行记录' : '任务概述',
      });
    } else if (active)
      tabs.activate({
        kind: 'detail',
        taskId: active.taskId ?? undefined,
        runId: active.runId,
        title: active.title,
        nodeId,
      });
  };
  const workflows = () =>
    workspaceId ? tabs.activate({ kind: 'workflows' }) : onCreateWorkspace();
  return {
    tabs,
    dialog,
    ...catalog,
    postDrafts,
    setPostDrafts,
    drafts,
    setDrafts,
    chatDrafts,
    workingAgentIds: props.workingAgentIds,
    agentStatuses: props.agentStatuses,
    unreadCounts: props.unreadCounts,
    snapshots: runs,
    overviewError,
    agentId,
    agents: props.agents,
    title: props.title,
    sessionId,
    workspaceId: workspaceId || '',
    footer,
    setFooter,
    goal,
    setGoal,
    view,
    open,
    close: () => setView(undefined),
    runs: scoped,
    pending,
    active,
    choose: setChosen,
    update,
    workflows,
    newSession: (id = agentId) => {
      tabs.newChat(id);
      props.onNewSession?.(id);
    },
    runError,
    refresh,
  };
}

export function TaskContent() {
  const studio = useStudio()!;
  if (!studio.view) return null;
  return (
    <React.Suspense fallback={<span>正在加载任务…</span>}>
      <Tasks studio={studio} />
    </React.Suspense>
  );
}

export const StudioProvider: React.FC<Props> = (props) => {
  const state = useStudioState(props);
  return (
    <Context.Provider value={state}>
      {props.children}
      {state.dialog && (
        <React.Suspense fallback={null}>
          <Tasks studio={{ ...state, view: state.dialog }} />
        </React.Suspense>
      )}
    </Context.Provider>
  );
};
export type Studio = ReturnType<typeof useStudioState>;
