import { useEffect, useMemo, useState } from 'react';
import { hasFilters } from '@/components/tasks/TaskCatalogControls';
import type { useTaskCatalog } from '@/components/tasks/useTaskCatalog';
import { taskOrganization } from '@/services/platform/taskOrganizationApi';
import type { TopSection } from './TaskSectionTabs';
import { isTerminalStatus, type TaskDefectSeverityWire, type TaskModule } from './types';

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

  const [cachedOpenDefects, setCachedOpenDefects] = useState(0);
  const liveOpenDefectCount = useMemo(
    () =>
      (page?.items ?? []).filter(
        (t) => t.workItemKind === 'defect' && !isTerminalStatus(t.status),
      ).length,
    [page?.items],
  );
  useEffect(() => {
    if (!page) return;
    if (!hasFilters(state) && state.scope !== 'ended') {
      setCachedOpenDefects(liveOpenDefectCount);
    }
  }, [page, liveOpenDefectCount, state]);
  const openDefectCount = !hasFilters(state) && state.scope !== 'ended'
    ? liveOpenDefectCount
    : cachedOpenDefects;

  const openQuickBug = (severity?: TaskDefectSeverityWire) => {
    if (isReadOnly) return;
    setQuickBugSeverity(severity);
    setQuickBugOpen(true);
  };

  return {
    workspaceModules, openDefectCount, quickBugOpen, quickBugSeverity, openQuickBug,
    closeQuickBug: () => setQuickBugOpen(false),
  };
}
