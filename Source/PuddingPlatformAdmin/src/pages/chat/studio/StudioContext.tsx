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
import { listTasks, type WorkspaceAgentDto } from '@/services/platform/api';
import type { TaskDto } from '../../workspace-tasks/types';
import type { TaskPipelineRunRecord as Run } from '../../workspace-tasks/pipelineTypes';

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
  const tabs = useStudioTabs(props);
  const page = tabs.current.page;
  const [dialog, setView] = useState<View>();
  const [taskView, setTaskView] = useState<'待我处理' | '任务看板' | '列表'>(
    '待我处理',
  );
  const [postDrafts, setPostDrafts] = useState<
    Record<string, import('./discussionApi').PostDraft>
  >({});
  const [query, setQuery] = useState('');
  const [ended, setEnded] = useState(false);
  const [drafts, setDrafts] = useState<Record<string, string>>({});
  const [chatDrafts, setChatDrafts] = useState<Record<string, boolean>>({});
  const hasText = !!props.inputValue?.trim();
  useEffect(() => {
    setChatDrafts((old) => ({ ...old, [tabs.chatKey]: hasText }));
  }, [tabs.chatKey, hasText]);
  const [tasks, setTasks] = useState<TaskDto[]>([]);
  const [total, setTotal] = useState(0);
  const [busy, setBusy] = useState(false);
  const [failed, setFailed] = useState(false);
  const [runs, setRuns] = useState<Run[]>([]);
  const [runError, setRunError] = useState(false);
  const [chosen, setChosen] = useState<string>();
  const [revision, setRevision] = useState(0);
  const generation = useRef(0);
  const refresh = useCallback(() => setRevision((n) => n + 1), []);
  const fetchTasks = useCallback(
    async (all = false) => {
      if (!workspaceId) return;
      const ticket = ++generation.current;
      setBusy(true);
      setFailed(false);
      try {
        const items: TaskDto[] = [];
        const seen = new Set<string>();
        let after: string | undefined;
        do {
          const result = await listTasks(workspaceId, {
            limit: all ? 300 : 80,
            cursor: after,
          });
          if (ticket !== generation.current) return;
          items.push(...result.items);
          setTotal(result.totalCount);
          after = result.nextCursor || undefined;
          if (!after || !all) break;
          if (seen.has(after)) throw new Error('Duplicate cursor');
          seen.add(after);
        } while (after);
        setTasks(
          Array.from(new Map(items.map((t) => [t.taskId, t])).values()).sort(
            (a, b) => Date.parse(b.updatedAtUtc) - Date.parse(a.updatedAtUtc),
          ),
        );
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
    void fetchTasks();
    return () => {
      generation.current++;
    };
  }, [fetchTasks]);
  useEffect(() => {
    setChosen(undefined);
    setRunError(false);
  }, [workspaceId, sessionId, agentId]);
  useEffect(() => {
    setView((current) => current?.panel === 'graph' ? undefined : current);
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
  const managing = page.kind === 'tasks';
  useEffect(() => {
    if (managing) void fetchTasks(true);
  }, [managing, fetchTasks]);
  const view: View | undefined =
    page.kind === 'tasks'
      ? { panel: 'tasks' }
      : page.kind === 'detail'
        ? {
            panel: 'details',
            task:
              tasks.find(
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
        section: runId || nodeId ? '执行记录' : '讨论',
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
  const remember = (task: TaskDto) => {
    generation.current++;
    setBusy(false);
    setFailed(false);
    setTasks((old) => [task, ...old.filter((t) => t.taskId !== task.taskId)]);
    if (!tasks.some((t) => t.taskId === task.taskId)) setTotal((n) => n + 1);
  };
  return {
    tabs,
    dialog,
    taskView,
    setTaskView,
    postDrafts,
    setPostDrafts,
    query,
    setQuery,
    ended,
    setEnded,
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
    tasks,
    total,
    failed,
    busy,
    fetchTasks,
    view,
    open,
    close: () => setView(undefined),
    runs: scoped,
    pending,
    active,
    choose: setChosen,
    update,
    remember,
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
