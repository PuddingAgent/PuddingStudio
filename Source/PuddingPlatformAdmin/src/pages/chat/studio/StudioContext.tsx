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
import type { TaskPipelineRunRecord as Run } from '@/services/platform/pipelineTypes';
import {
  TASK_LIST_PAGE_SIZE,
  createEmptySlice,
  fetchSlicePage,
  probeSliceCounts,
  removeTasksFromSlices,
  upsertTaskIntoSlices,
} from './taskListPagination';
import type {
  TaskListBucketKind,
  TaskSliceState,
} from './taskListPagination';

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
  const [slices, setSlices] = useState<{
    active: TaskSliceState;
    ended: TaskSliceState;
  }>(() => ({
    active: createEmptySlice('active'),
    ended: createEmptySlice('ended'),
  }));
  const slicesRef = useRef(slices);
  slicesRef.current = slices;

  const [searchTasks, setSearchTasks] = useState<TaskDto[]>([]);
  const [searchLoaded, setSearchLoaded] = useState(false);
  const [searchBusy, setSearchBusy] = useState(false);
  const [searchFailed, setSearchFailed] = useState(false);

  const [runs, setRuns] = useState<Run[]>([]);
  const [runError, setRunError] = useState(false);
  const [chosen, setChosen] = useState<string>();
  const [revision, setRevision] = useState(0);
  const activeGen = useRef(0);
  const endedGen = useRef(0);
  const searchGen = useRef(0);
  const refresh = useCallback(() => setRevision((n) => n + 1), []);

  const taskFetcher = useCallback(
    (params: Parameters<typeof listTasks>[1]) =>
      listTasks(workspaceId ?? '', params),
    [workspaceId],
  );

  const loadSlice = useCallback(
    async (kind: TaskListBucketKind, mode: 'reset' | 'more' | 'poll' = 'reset') => {
      if (!workspaceId) return;
      const current = slicesRef.current[kind];
      if (mode === 'poll' && (current.loading || current.loadingMore)) return;
      if (mode === 'more') {
        if (!current.hasMore || current.loading || current.loadingMore) return;
      }
      const genRef = kind === 'ended' ? endedGen : activeGen;
      const ticket = ++genRef.current;
      if (mode !== 'poll') setSlices((prev) => ({
        ...prev,
        [kind]: {
          ...prev[kind],
          loading: mode === 'reset',
          loadingMore: mode === 'more',
          failed: false,
        },
      }));
      try {
        // Lease expiry and workflow progress need not emit a task event.
        let next = await fetchSlicePage(kind, current, taskFetcher, {
          mode: mode === 'poll' ? 'reset' : mode,
          pageSize: mode === 'poll' ? Math.max(TASK_LIST_PAGE_SIZE, Math.min(500, current.items.length)) : TASK_LIST_PAGE_SIZE,
        });
        while (mode === 'poll' && ticket === genRef.current && next.hasMore && next.items.length < current.items.length) {
          next = await fetchSlicePage(kind, next, taskFetcher, { mode: 'more', pageSize: 500 });
        }
        if (ticket !== genRef.current) return;
        setSlices((prev) => ({ ...prev, [kind]: next }));
      } catch {
        if (ticket !== genRef.current) return;
        setSlices((prev) => ({
          ...prev,
          [kind]: {
            ...prev[kind],
            loading: false,
            loadingMore: false,
            failed: true,
          },
        }));
      }
    },
    [workspaceId, taskFetcher],
  );

  const probeEndedCounts = useCallback(async () => {
    if (!workspaceId) return;
    const ticket = ++endedGen.current;
    try {
      const probed = await probeSliceCounts('ended', taskFetcher);
      if (ticket !== endedGen.current) return;
      setSlices((prev) => ({
        ...prev,
        ended: prev.ended.loaded
          ? {
              ...prev.ended,
              totalCount: probed.totalCount,
            }
          : probed,
      }));
    } catch {
      if (ticket !== endedGen.current) return;
      setSlices((prev) => ({
        ...prev,
        ended: { ...prev.ended, failed: true },
      }));
    }
  }, [workspaceId, taskFetcher]);

  const loadSearchTasks = useCallback(async () => {
    if (!workspaceId) return;
    const ticket = ++searchGen.current;
    setSearchBusy(true);
    setSearchFailed(false);
    try {
      const items: TaskDto[] = [];
      const seen = new Set<string>();
      let after: string | undefined;
      do {
        const result = await listTasks(workspaceId, {
          limit: 300,
          cursor: after,
        });
        if (ticket !== searchGen.current) return;
        items.push(...result.items);
        after = result.nextCursor || undefined;
        if (!after) break;
        if (seen.has(after)) throw new Error('Duplicate cursor');
        seen.add(after);
      } while (after);
      setSearchTasks(
        Array.from(new Map(items.map((t) => [t.taskId, t])).values()).sort(
          (a, b) => Date.parse(b.updatedAtUtc) - Date.parse(a.updatedAtUtc),
        ),
      );
      setSearchLoaded(true);
    } catch {
      if (ticket === searchGen.current) setSearchFailed(true);
    } finally {
      if (ticket === searchGen.current) setSearchBusy(false);
    }
  }, [workspaceId]);

  const loadMoreTasks = useCallback(
    (kind: TaskListBucketKind) => loadSlice(kind, 'more'),
    [loadSlice],
  );

  const reloadTasks = useCallback(async () => {
    if (!workspaceId) return;
    searchGen.current++;
    setSearchTasks([]);
    setSearchLoaded(false);
    setSearchBusy(false);
    setSearchFailed(false);
    const shouldLoadEnded =
      (taskView === '列表' && ended) || slicesRef.current.ended.loaded;
    const jobs: Promise<void>[] = [
      loadSlice('active', 'reset'),
      shouldLoadEnded ? loadSlice('ended', 'reset') : probeEndedCounts(),
    ];
    if (query.trim()) {
      jobs.push(loadSearchTasks());
    }
    await Promise.all(jobs);
  }, [
    workspaceId,
    taskView,
    ended,
    query,
    loadSlice,
    probeEndedCounts,
    loadSearchTasks,
  ]);

  const fetchTasks = useCallback(
    async (all = false) => {
      if (!workspaceId) return;
      if (all) {
        await reloadTasks();
        return;
      }
      await loadSlice('active', 'reset');
    },
    [workspaceId, reloadTasks, loadSlice],
  );

  useEffect(() => {
    activeGen.current++;
    endedGen.current++;
    searchGen.current++;
    const empty = {
      active: createEmptySlice('active'),
      ended: createEmptySlice('ended'),
    };
    slicesRef.current = empty;
    setSlices(empty);
    setSearchTasks([]);
    setSearchLoaded(false);
    setSearchBusy(false);
    setSearchFailed(false);
    return () => {
      activeGen.current++;
      endedGen.current++;
      searchGen.current++;
    };
  }, [workspaceId]);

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

  const managing = page.kind === 'tasks';
  useEffect(() => {
    if (!managing || !workspaceId || (taskView === '列表' && ended)) return;
    const timer = window.setInterval(() => {
      if (!document.hidden) void loadSlice('active', 'poll');
    }, 15000);
    return () => window.clearInterval(timer);
  }, [managing, workspaceId, taskView, ended, loadSlice]);

  // 进入「任务管理」时只拉取「当前」首页（50/页）并轻量探测「已结束」总数，
  // 避免一次性拉完数百条已结束任务。
  useEffect(() => {
    if (!managing || !workspaceId) return;
    void loadSlice('active', 'reset');
    if (taskView === '列表' && ended) {
      void loadSlice('ended', 'reset');
    } else if (!slicesRef.current.ended.loaded) {
      void probeEndedCounts();
    }
    // 仅在进入任务管理页或切换工作空间时重置拉取，切子视图由下方 effect 按需触发。
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [managing, workspaceId]);

  // 切换到「列表 → 已结束」且尚未加载首页时，按 status 分桶拉取第 1 页（50 条）。
  useEffect(() => {
    if (!managing || !workspaceId) return;
    if (taskView === '列表' && ended) {
      const currentEnded = slicesRef.current.ended;
      if (!currentEnded.loaded && !currentEnded.loading) {
        void loadSlice('ended', 'reset');
      }
    }
  }, [managing, workspaceId, taskView, ended, loadSlice]);

  // 跨视图搜索：仅在用户输入关键词且本地尚未覆盖全量任务时按需加载全量。
  const hasSearch = query.trim().length > 0;
  useEffect(() => {
    if (!managing || !workspaceId || !hasSearch) return;
    if (searchLoaded || searchBusy) return;
    const { active: a, ended: e } = slicesRef.current;
    if (a.loaded && !a.hasMore && e.loaded && !e.hasMore) {
      setSearchLoaded(true);
      return;
    }
    void loadSearchTasks();
  }, [managing, workspaceId, hasSearch, searchLoaded, searchBusy, loadSearchTasks]);

  const tasks = useMemo(() => {
    const map = new Map<string, TaskDto>();
    for (const item of searchTasks) map.set(item.taskId, item);
    for (const item of slices.ended.items) map.set(item.taskId, item);
    for (const item of slices.active.items) map.set(item.taskId, item);
    return Array.from(map.values()).sort(
      (a, b) => Date.parse(b.updatedAtUtc) - Date.parse(a.updatedAtUtc),
    );
  }, [slices.active.items, slices.ended.items, searchTasks]);
  const total = slices.active.totalCount + slices.ended.totalCount;
  const busy = hasSearch
    ? searchBusy
    : taskView === '列表' && ended
      ? slices.ended.loading
      : slices.active.loading;
  const failed = hasSearch
    ? searchFailed
    : taskView === '列表' && ended
      ? slices.ended.failed
      : slices.active.failed;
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
  const remember = useCallback(
    (task: TaskDto) => {
      activeGen.current++;
      endedGen.current++;
      setSlices((prev) => {
        const updated = upsertTaskIntoSlices(prev, task);
        const next = {
          active: { ...updated.active, loading: false, loadingMore: false },
          ended: { ...updated.ended, loading: false, loadingMore: false },
        };
        slicesRef.current = next;
        return next;
      });
      setSearchTasks((old) =>
        old.length > 0 || searchLoaded
          ? [task, ...old.filter((t) => t.taskId !== task.taskId)]
          : old,
      );
    },
    [searchLoaded],
  );

  const forgetTasks = useCallback((taskIds: readonly string[]) => {
    if (!taskIds.length) return;
    activeGen.current++;
    endedGen.current++;
    const idSet = new Set(taskIds);
    setSlices((prev) => {
      const next = removeTasksFromSlices(prev, taskIds);
      slicesRef.current = next;
      return next;
    });
    setSearchTasks((old) => old.filter((t) => !idSet.has(t.taskId)));
  }, []);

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
    activeTasks: slices.active,
    endedTasks: slices.ended,
    searchTasks,
    searchBusy,
    searchFailed,
    total,
    failed,
    busy,
    fetchTasks,
    loadMoreTasks,
    reloadTasks,
    forgetTasks,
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
