import { useEffect, useState } from 'react';
import { needsTriage } from '@/components/tasks/feedbackQueues';
import { hasFilters } from '@/components/tasks/TaskCatalogControls';
import { fetchCatalog } from '@/components/tasks/taskListPagination';
import type { useTaskCatalog } from '@/components/tasks/useTaskCatalog';
import { taskOrganization } from '@/services/platform/taskOrganizationApi';
import type { TopSection } from './TaskSectionTabs';
import { isTerminalStatus, type TaskDefectSeverityWire, type TaskDto, type TaskModule } from './types';

function countOpenDefects(items: TaskDto[]) {
  return items.filter(t => t.workItemKind === 'defect' && !isTerminalStatus(t.status)).length;
}

interface DefectSnapshot {
  workspaceId: string;
  count: number;
  triageCount: number;
  items?: TaskDto[];
}

export function useWorkbenchDefects(
  workspaceId: string,
  state: ReturnType<typeof useTaskCatalog>,
  topSection: TopSection,
  isReadOnly: boolean,
) {
  const { page } = state.catalog;
  const [quickBugOpen, setQuickBugOpen] = useState(false);
  const [quickBugSeverity, setQuickBugSeverity] = useState<TaskDefectSeverityWire | undefined>(undefined);
  const [workspaceModules, setWorkspaceModules] = useState<TaskModule[]>([]);

  // 仅在打开缺陷工作台或快速提 Bug 弹窗时懒加载工作区模块，避免影响默认任务视图请求序
  useEffect(() => {
    if (!workspaceId || (!quickBugOpen && topSection !== 'defects')) return;
    let active = true;
    taskOrganization(workspaceId)
      .modules.list()
      .then((rows) => {
        if (active && Array.isArray(rows)) setWorkspaceModules(rows);
      })
      .catch(() => {
        /* 模块列表可选，失败时保留空选项 */
      });
    return () => {
      active = false;
    };
  }, [workspaceId, quickBugOpen, topSection]);

  // The catalog can filter by severity, but that would miss ungraded defects.
  // Reuse a complete unfiltered window, otherwise scan independently of the visible cursor.
  const showing = topSection === 'defects' || topSection === 'triage';
  const { revision } = state;
  const [snapshot, setSnapshot] = useState<DefectSnapshot>();
  const [failed, setFailed] = useState(false);
  const [attempt, setAttempt] = useState(0);
  const current = snapshot?.workspaceId === workspaceId ? snapshot : undefined;
  const fullWindow = !showing && state.catalog.complete && page && !page.nextCursor &&
    !hasFilters(state) && state.scope !== 'ended' ? page.items : undefined;
  const ready = showing || !!current || !!page || state.failed;

  useEffect(() => {
    if (!workspaceId || !ready) return;
    setFailed(false);
    if (fullWindow) {
      setSnapshot({ workspaceId, count: countOpenDefects(fullWindow), triageCount: fullWindow.filter(needsTriage).length });
      return;
    }
    let cancelled = false;
    let pending = false;
    async function load() {
      if (pending) return;
      pending = true;
      try {
        const scope = showing ? 'all' : 'active';
        const result = await fetchCatalog(workspaceId, { scope }, undefined, false, () => cancelled, true);
        if (cancelled) return;
        if (result.items.length !== result.counts[scope]) throw new Error('Incomplete task window');
        const count = countOpenDefects(result.items);
        const triageCount = result.items.filter(needsTriage).length;
        const items = showing ? result.items : undefined;
        setSnapshot(previous => previous?.workspaceId === workspaceId && previous.count === count &&
          previous.triageCount === triageCount && previous.items === items ? previous : { workspaceId, count, triageCount, items });
        setFailed(false);
      } catch {
        if (!cancelled) setFailed(true);
      } finally {
        pending = false;
      }
    }
    void load();
    const timer = window.setInterval(() => {
      if (!document.hidden) void load();
    }, showing ? 15000 : 60000);
    return () => {
      cancelled = true;
      window.clearInterval(timer);
    };
  }, [workspaceId, revision, showing, fullWindow, ready, attempt]);

  const openQuickBug = (severity?: TaskDefectSeverityWire) => {
    if (isReadOnly) return;
    setQuickBugSeverity(severity);
    setQuickBugOpen(true);
  };

  return {
    workspaceModules, openDefectCount: current?.count ?? 0, quickBugOpen, quickBugSeverity, openQuickBug,
    triageCount: current?.triageCount ?? 0,
    defectItems: current?.items, defectsFailed: failed, retryDefects: () => setAttempt(n => n + 1),
    closeQuickBug: () => setQuickBugOpen(false),
  };
}
