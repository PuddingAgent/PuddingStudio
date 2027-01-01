import { message } from 'antd';
import {
  type ReactNode,
  useCallback,
  useEffect,
  useMemo,
  useRef,
  useState,
} from 'react';
import type {
  ConsoleMemory,
  GitNavigation,
} from '@/components/git/GitNavigation';
import type { Account, Target } from '@/components/github/githubApi';
import { hasFilters } from '@/components/tasks/TaskCatalogControls';
import { verified } from '@/components/tasks/taskListPagination';
import {
  loadPipelines,
  mergeRun,
  useTaskOverview,
} from '@/components/tasks/useTaskOverview';
import type { TaskEditorSeed } from '@/components/tasks/TaskEditorWorkspace';
import type { TaskDto } from '@/contracts/tasks';
import type { WorkspaceAgentDto } from '@/services/platform/api';
import { listTaskCatalog } from '@/services/platform/api';
import type { TaskPipelineRunRecord as Run } from '@/services/platform/pipelineTypes';
import type { AgentStatusChipProjection } from '../components/agentStatus';
import type { SearchPin, SideOpenRequest } from '../documents/SideOpener';
import type { TaskPrefill } from '../references/addToContext';
import { addFileToContext } from '../references/addToContext';
import type { WorkspaceShape } from '../references/fileTreeApi';
import { useReferenceDrafts } from '../references/useReferenceDrafts';
import { pendingNodes } from './runState';
import { type TabNavigation, useStudioTabs } from './useStudioTabs';
import { useTaskCatalog } from './useTaskCatalog';

/** 中央并排副栏当前打开的资源；nonce 变化表示同一文件重新定位。 */
export type SideTarget = (SideOpenRequest | SearchPin) & { nonce: number };

export type Panel = 'new' | 'tasks' | 'details' | 'launch' | 'graph';
type GitHubSource = { target: Target; user: Account };
type View = {
  panel: Panel;
  task?: TaskDto;
  nodeId?: string;
  runId?: string;
};
export type StudioProps = TabNavigation & {
  workingAgentIds?: string[];
  agentStatuses?: Record<string, AgentStatusChipProjection>;
  unreadCounts?: Record<string, number>;
  inputValue?: string;
  onNewSession?: (agentId?: string) => void;
  workspaceId?: string;
  readOnly?: boolean;
  sessionId: string | null;
  title?: string;
  agents: WorkspaceAgentDto[];
  agentId?: string;
  loading: boolean;
  onCreateWorkspace: () => void;
  children: ReactNode;
};

function useTaskCounts(
  workspaceId: string | undefined,
  managing: boolean,
  state: ReturnType<typeof useTaskCatalog>,
) {
  const { catalog, revision } = state;
  const filteredCounts = catalog.complete ? catalog.page?.counts : undefined;
  const canReuseCatalog = managing && !hasFilters(state);
  const workspaceCounts = canReuseCatalog ? filteredCounts : undefined;
  const [snapshot, setSnapshot] = useState<{
    workspaceId: string;
    revision: number;
    active: number;
  }>();
  const current = snapshot?.workspaceId === workspaceId ? snapshot : undefined;

  // 未筛选时复用同一次目录查询。搜索期间只在任务变更或刷新时重新核对全局数。
  useEffect(() => {
    if (!workspaceId) return;
    if (canReuseCatalog) {
      if (workspaceCounts)
        setSnapshot({ workspaceId, revision, active: workspaceCounts.active });
      return;
    }
    let cancelled = false;
    let pending = false;
    const refreshCount = async () => {
      if (pending) return;
      pending = true;
      try {
        const page = await listTaskCatalog(workspaceId, {
          scope: 'active',
          limit: 1,
        });
        if (!cancelled && verified(page, 'active')) {
          setSnapshot({ workspaceId, revision, active: page.counts.active });
        }
      } catch {
        // 保留上次核实的数量，不把请求失败显示为零。
      } finally {
        pending = false;
      }
    };
    const timer =
      current?.revision === revision
        ? undefined
        : window.setTimeout(refreshCount, 0);
    window.addEventListener('focus', refreshCount);
    return () => {
      cancelled = true;
      window.clearTimeout(timer);
      window.removeEventListener('focus', refreshCount);
    };
  }, [
    workspaceId,
    revision,
    canReuseCatalog,
    workspaceCounts,
    current?.revision,
  ]);

  return {
    filteredCounts,
    workspaceActiveCount: workspaceCounts?.active ?? current?.active,
  };
}

export function useStudioState(props: StudioProps) {
  const { workspaceId, sessionId, agentId, loading, onCreateWorkspace } = props;
  const [footer, setFooter] = useState<HTMLDivElement | null>(null);
  const [goal, setGoal] = useState<HTMLDivElement | null>(null);
  const tabs = useStudioTabs(props);
  const page = tabs.current.page;
  const [dialog, setView] = useState<View>();
  const catalog = useTaskCatalog(workspaceId, page.kind === 'tasks');
  const counts = useTaskCounts(workspaceId, page.kind === 'tasks', catalog);
  const [postDrafts, setPostDrafts] = useState<
    Record<string, import('./discussionApi').PostDraft>
  >({});
  const [drafts, setDrafts] = useState<Record<string, string>>({});
  const [chatDrafts, setChatDrafts] = useState<Record<string, boolean>>({});
  const hasText = !!props.inputValue?.trim();
  const references = useReferenceDrafts();
  const [side, setSide] = useState<SideTarget | null>(null);
  const [filesOpen, setFilesOpen] = useState(false);
  const [git, setGit] = useState<{ rootId?: string }>();
  const gitConsoleState = useRef<ConsoleMemory>({});
  const [gitRevision, updateGit] = useState(0);
  const [githubRevision, updateGitHub] = useState(0);
  const refreshGitHub = () => updateGitHub((n) => n + 1);
  const gitNavigation: GitNavigation = {
    revision: gitRevision,
    readOnly: props.readOnly,
    refresh: () => updateGit((n) => n + 1),
    open: (target) => {
      if (target.workspaceId !== workspaceId) return;
      setSide(null);
      tabs.openGitDiff(target);
    },
    showFile: ({ workspaceId: id, rootId, path, worktreeId }) => {
      if (worktreeId || id !== workspaceId) return;
      setSide(null);
      setFilesOpen(false);
      tabs.activate({
        kind: 'resource',
        path,
        ref: { workspaceId: id, rootId, resourceType: 'file', stableId: path },
      });
    },
    quote: props.readOnly
      ? undefined
      : async (target, patch) => {
          if (target.workspaceId !== workspaceId) return;
          const result = await addFileToContext(
            { workspaceId, scope: tabs.chatKey, references },
            {
              ref: {
                workspaceId,
                rootId: target.rootId,
                resourceType: 'diff',
                stableId: target.path,
                repoId: target.worktreeId,
                versionRef: [target.mode, target.baseCommit, target.headCommit]
                  .filter(Boolean)
                  .join('/'),
              },
              content: patch,
              language: 'diff',
            },
          );
          if (result.status === 'added')
            message.success('改动已添加到对话草稿');
          if (result.status === 'duplicate') message.info('这份改动已在草稿里');
          if (result.status === 'failed')
            message.error('无法添加改动，请重新打开文件再试');
        },
  };
  const [directory, setDirectory] = useState<{
    path: string;
    rootId: string;
  }>();
  const [shape, setShape] = useState<WorkspaceShape>('unknown');
  const nonce = useRef(0);
  const refCount = references.count(tabs.chatKey);
  useEffect(() => {
    setChatDrafts((old) => ({
      ...old,
      [tabs.chatKey]: hasText || refCount > 0,
    }));
  }, [tabs.chatKey, hasText, refCount]);
  const openSide = useCallback((target: SideOpenRequest | SearchPin) => {
    if ('search' in target) setFilesOpen(false);
    setSide({ ...target, nonce: ++nonce.current });
  }, []);
  const closeSide = useCallback(() => setSide(null), []);
  const [runs, setRuns] = useState<Run[]>([]);
  const [runError, setRunError] = useState(false);
  const [chosen, setChosen] = useState<string>();
  const [revision, setRevision] = useState(0);
  const refresh = useCallback(() => setRevision((n) => n + 1), []);

  useEffect(() => {
    setChosen(undefined);
    setRunError(false);
    // 搜索引用属于打开时的对话，不能把旧结果追加到新草稿。
    setSide((current) => (current && 'search' in current ? null : current));
  }, [workspaceId, sessionId, agentId]);
  useEffect(() => {
    setView((current) => (current?.panel === 'graph' ? undefined : current));
  }, [workspaceId, sessionId, agentId, tabs.current.key]);

  const watching = tabs.deck.items.some(
    (t) => t.page.kind === 'detail' || t.page.kind === 'tasks',
  );
  const overviewError = useTaskOverview(
    workspaceId,
    watching,
    revision,
    setRuns,
  );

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

  const openTaskEditor = (task: TaskDto | null, seed: TaskEditorSeed = {}, github?: GitHubSource) => {
    if (props.readOnly) return;
    if (!workspaceId) return onCreateWorkspace();
    setView(undefined);
    setSide(null);
    setFilesOpen(false);
    tabs.activate(task
      ? { ...seed, kind: 'task-editor', mode: 'edit', workspaceId, draftId: task.taskId, taskId: task.taskId, task }
      : { ...seed, kind: 'task-editor', mode: 'create', workspaceId, github, draftId: crypto.randomUUID?.() ?? crypto.getRandomValues(new Uint32Array(4)).join('-') });
  };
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
    if (panel === 'new') return openTaskEditor(null, { defaults: { workItemKind: 'requirement' } });
    if (panel === 'launch') {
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
    openTaskEditor,
    fromMessage: (draftText: string) => {
      if (draftText.trim()) openTaskEditor(null, { draftText });
    },
    dialog,
    ...catalog,
    ...counts,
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
    readOnly: props.readOnly,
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
    githubRevision,
    refreshGitHub,
    openGitHubItem: (target: Target) => {
      if (target.workspaceId !== workspaceId) return;
      setSide(null);
      tabs.activate({ ...target, kind: 'github-item' });
    },
    newTask: (
      kind: TaskDto['workItemKind'],
      prefill?: TaskPrefill,
      github?: GitHubSource,
    ) => {
      if (!workspaceId) return onCreateWorkspace();
      openTaskEditor(null, { defaults: { workItemKind: kind }, prefill }, github);
    },
    newSession: (id = agentId) => {
      tabs.newChat(id);
      props.onNewSession?.(id);
    },
    runError,
    refresh,
    references,
    referenceScope: tabs.chatKey,
    side,
    openSide,
    closeSide,
    // 升格后复用工作台的最近关闭记录。
    openResource: (target: SideOpenRequest) => {
      setSide(null);
      tabs.activate({ kind: 'resource', ...target });
    },
    directory,
    setDirectory: (folder?: { path: string; rootId: string }) => {
      setGit(undefined);
      setDirectory(folder);
    },
    git,
    setGit,
    gitNavigation,
    gitConsoleState,
    openGitDiff: gitNavigation.open,
    pinCurrentGitDiff: tabs.pinCurrentGitDiff,
    returnToGit: () => {
      if (page.kind !== 'git-diff') return;
      const remembered = gitConsoleState.current;
      if (
        remembered.rootId !== page.rootId ||
        (remembered.worktreeId || undefined) !== page.worktreeId ||
        remembered.selected?.headCommit !== page.headCommit ||
        remembered.selected?.baseCommit !== page.baseCommit
      ) {
        gitConsoleState.current = {
          rootId: page.rootId,
          worktreeId: page.worktreeId,
          selected: page,
          section:
            page.mode === 'commit'
              ? 'history'
              : page.mode === 'range'
                ? 'branches'
                : 'changes',
          expanded: page.headCommit,
          base: page.baseCommit,
          compare: page.headCommit,
        };
      }
      setGit({ rootId: page.rootId });
      setFilesOpen(true);
    },
    filesOpen,
    setFilesOpen,
    shape,
    setShape,
  };
}

export type Studio = ReturnType<typeof useStudioState>;
