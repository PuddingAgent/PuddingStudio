import React, {
  useCallback,
  useContext,
  useEffect,
  useMemo,
  useRef,
  useState,
} from 'react';
import { mergeRun } from './runState';
import { history } from '@umijs/max';
import { listTasks, type WorkspaceAgentDto } from '@/services/platform/api';
import type { TaskDto } from '../../workspace-tasks/types';
import type { TaskPipelineRunRecord as Run } from '../../workspace-tasks/pipelineTypes';

export type Panel = 'new' | 'tasks' | 'details' | 'launch' | 'graph';
type View = { panel: Panel; task?: TaskDto; nodeId?: string };
type Props = {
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
  typeof import('../../workspace-tasks/pipelineApi')
> =>
  process.env.NODE_ENV === 'test'
    ? Promise.resolve(require('../../workspace-tasks/pipelineApi'))
    : import('../../workspace-tasks/pipelineApi');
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
  const [search, setSearch] = useState<HTMLDivElement | null>(null);
  const [view, setView] = useState<View>();
  const [tasks, setTasks] = useState<TaskDto[]>([]);
  const [total, setTotal] = useState(0);
  const [cursor, setCursor] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [failed, setFailed] = useState(false);
  const [runs, setRuns] = useState<Run[]>([]);
  const [runError, setRunError] = useState(false);
  const [chosen, setChosen] = useState<string>();
  const [revision, setRevision] = useState(0);
  const generation = useRef(0);
  const refresh = useCallback(() => setRevision((n) => n + 1), []);
  const fetchTasks = useCallback(
    async (after?: string) => {
      if (!workspaceId) return;
      const ticket = ++generation.current;
      setBusy(true);
      setFailed(false);
      try {
        const page = await listTasks(workspaceId, { limit: 80, cursor: after });
        if (ticket !== generation.current) return;
        setTasks((old) =>
          Array.from(
            new Map(
              [...(after ? old : []), ...page.items].map((t) => [t.taskId, t]),
            ).values(),
          ).sort(
            (a, b) => Date.parse(b.updatedAtUtc) - Date.parse(a.updatedAtUtc),
          ),
        );
        setCursor(page.nextCursor);
        setTotal(page.totalCount);
      } catch {
        if (ticket === generation.current) setFailed(true);
      } finally {
        if (ticket === generation.current) setBusy(false);
      }
    },
    [workspaceId],
  );
  useEffect(() => {
    setBusy(false);
    setFailed(false);
    setTasks([]);
    setTotal(0);
    setCursor(null);
    void fetchTasks();
    return () => {
      generation.current++;
    };
  }, [fetchTasks]);
  useEffect(() => {
    setView(undefined);
    setRuns([]);
    setChosen(undefined);
    setRunError(false);
  }, [workspaceId, sessionId, agentId]);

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

  const open = (panel: Panel, task?: TaskDto, nodeId?: string) => {
    if (!workspaceId) {
      onCreateWorkspace();
      return;
    }
    if (panel === 'tasks') void fetchTasks();
    setView({ panel, task, nodeId });
  };
  const workflows = () =>
    workspaceId
      ? history.push('/workflows?workspace=' + encodeURIComponent(workspaceId))
      : onCreateWorkspace();
  const remember = (task: TaskDto) => {
    generation.current++;
    setBusy(false);
    setFailed(false);
    setTasks((old) => [task, ...old.filter((t) => t.taskId !== task.taskId)]);
    setTotal((n) => n + 1);
  };
  return {
    agentId,
    agents: props.agents,
    title: props.title,
    sessionId,
    workspaceId: workspaceId || '',
    footer,
    setFooter,
    goal,
    setGoal,
    search,
    setSearch,
    tasks,
    total,
    failed,
    busy,
    cursor,
    fetchTasks,
    view,
    open,
    close: () => setView(undefined),
    runs: scoped,
    active,
    choose: setChosen,
    update,
    remember,
    workflows,
    runError,
    refresh,
  };
}

export const StudioProvider: React.FC<Props> = (props) => {
  const state = useStudioState(props);
  return (
    <Context.Provider value={state}>
      {props.children}
      {state.view && (
        <React.Suspense fallback={null}>
          <Tasks
            key={[state.workspaceId, state.sessionId, state.agentId].join('/')}
            studio={state}
          />
        </React.Suspense>
      )}
    </Context.Provider>
  );
};
export type Studio = ReturnType<typeof useStudioState>;
