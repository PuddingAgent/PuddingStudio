import { useViewportMode } from '@/hooks/useViewportMode';
import React, { useEffect, useMemo, useRef, useState } from 'react';
import { Alert, App, Button, Segmented, Select } from 'antd';
import { hasFilters } from '@/components/tasks/TaskCatalogControls';
import type { useTaskCatalog } from '@/components/tasks/useTaskCatalog';
import type { WorkspaceAgentDto } from '@/services/platform/api';
import { applyAction, BatchErrors, type TaskOperations } from './TaskBulk';
import { TaskNavigator } from './TaskNavigator';
import { navigateRows, TaskTable, type TaskTableProps } from './TaskTable';
import { useTaskBoardStyles } from './styles';
import { useTaskOrganization } from './useTaskOrganization';
import { kindNames, matchesList, type ListFilter } from './workbench';
import type { TaskDto } from './types';

interface Props extends TaskTableProps {
  workspace: string;
  agents: WorkspaceAgentDto[];
  state: ReturnType<typeof useTaskCatalog>;
  revision: number;
  list: ListFilter;
  onFilter: (list: ListFilter) => void;
  selectedId?: string;
  onRefresh: () => void;
  review?: (navigate: (delta: -1 | 1) => void) => React.ReactNode;
  onCloseReview?: () => void;
  onCreate?: () => void;
}

export function TaskList(props: Props) {
  if (props.state.taskView !== '表格') return <ListWorkbench {...props} />;
  const { workspace, state, onRefresh, items, ...rest } = props;
  return <TaskTable {...rest} sort={state.sort} filtered={hasFilters(state) || state.scope === 'ended'}
    items={items} workspaceId={workspace} onPolicyChanged={onRefresh}
    positionKey={state.catalog.key}
    loadMore={state.catalog.page?.nextCursor && !state.catalog.loadingMore && !state.failed ? state.loadMoreTasks : undefined} />;
}

export const TASK_NAVIGATOR_EXPAND_BREAKPOINT = 1440;

function ListWorkbench({ workspace, state, revision, list, agents, selectedId, onRefresh, onFilter, review, onCloseReview, onCreate, ...table }: Props) {
  const { styles } = useTaskBoardStyles();
  const { message, modal } = App.useApp();

  const mobile = useViewportMode() === 'mobile';
  const [navigation, setNavigation] = useState(() => window.innerWidth >= TASK_NAVIGATOR_EXPAND_BREAKPOINT);
  useEffect(() => { if (mobile) setNavigation(false); }, [mobile]);
  const [busy, setBusy] = useState(false);
  const [cycle, setCycle] = useState(0);
  useEffect(() => {
    const timer = window.setInterval(() => {
      if (!document.hidden) setCycle(n => n + 1);
    }, 60000);
    return () => window.clearInterval(timer);
  }, []);
  const data = useTaskOrganization(workspace, table.items, true, revision + cycle);
  const [selected, select] = useState<React.Key[]>([]);
  const [selectAll, setSelectAll] = useState(false);
  const dragged = useRef<TaskDto[]>([]);
  const { page, loadingMore } = state.catalog;
  const filterKey = JSON.stringify(list);
  const filtered = !!(list.kind || list.labels?.length || list.ready ||
    list.moduleId !== undefined || list.milestoneId !== undefined);
  const items = useMemo(() => matchesList(table.items, list, data.modules, data.labelsByTask, data.dependencies),
    [table.items, list, data.modules, data.labelsByTask, data.dependencies]);
  const pending = loadingMore || !!(data.pending && (list.labels?.length || list.ready));
  const hasMore = !!page?.nextCursor;
  const loadAll = state.loadAllTasks;
  useEffect(() => {
    select([]);
    setSelectAll(false);
  }, [filterKey]);
  useEffect(() => {
    if ((filtered || selectAll) && hasMore && !state.failed && !loadingMore) void loadAll();
  }, [filtered, selectAll, hasMore, state.failed, loadingMore, loadAll]);
  useEffect(() => {
    if (!selectAll) return;
    if (state.failed || (!hasMore && !pending && (!state.catalog.complete || data.errors.length > 0 && (list.ready || list.labels?.length)))) {
      setSelectAll(false);
      message.warning('未加载全部单据，请刷新后重新全选。');
    } else if (!hasMore && !pending) {
      select(items.map(t => t.taskId));
      setSelectAll(false);
    }
  }, [selectAll, hasMore, pending, items, state.failed, state.catalog.complete, data.errors.length, list, message]);
  const host = useRef<HTMLDivElement>(null);
  const navigate = (delta: -1 | 1, from = selectedId) => navigateRows(host.current, from, delta);
  useEffect(() => {
    function handleKey(event: KeyboardEvent) {
      const target = event.target;
      if (event.defaultPrevented || event.isComposing || event.ctrlKey || event.altKey || event.metaKey ||
          (target instanceof HTMLElement && (target.isContentEditable ||
            target.closest('input, textarea, select, [role=combobox], [role=menu]') ||
            (target !== document.body && !host.current?.contains(target)))) ||
          document.querySelector('.ant-dropdown:not(.ant-dropdown-hidden), .ant-popover:not(.ant-popover-hidden)')) return;
      const shortcut = event.key.toLowerCase();
      const field = ({ m: 'module', l: 'labels', p: 'priority' } as Record<string, string>)[shortcut];
      if (shortcut === 'c' && onCreate) onCreate();
      else if (field) {
        const container = selected.length ? host.current?.querySelector('[data-bulk-actions]') :
          (target instanceof Element && target.closest('[data-row-key]')) || host.current?.querySelector('tr[aria-current=true]');
        const button = container?.querySelector<HTMLButtonElement>('[data-task-field="' + field + '"]');
        if (!button) return;
        button.click();
      }
      else if (event.key === 'Escape' && selectedId) onCloseReview?.();
      else if (event.key === 'ArrowUp' || event.key === 'ArrowDown') {
        const id = target instanceof HTMLElement ? target.closest<HTMLElement>('[data-row-key]')?.dataset.rowKey : undefined;
        navigate(event.key === 'ArrowUp' ? -1 : 1, id);
      }
      else if (event.key === 'Enter' && !selectedId && target === document.body) navigate(1);
      else return;
      event.preventDefault();
      event.stopPropagation();
    }
    document.addEventListener('keydown', handleKey);
    return () => document.removeEventListener('keydown', handleKey);
  });
  const kindOptions = [{ value: 'all', label: '全部类型' },
    ...Object.entries(kindNames).map(([value, label]) => ({ value, label }))];
  const changeKind = (kind: string) => onFilter({ ...list, kind: kind === 'all' ? undefined : kind as ListFilter['kind'] });
  const ops: TaskOperations = {
    data, agents, busy: busy || !!table.readOnly,
    apply: async (tasks, action) => {
      if (table.readOnly || busy || !tasks.length) return;
      setBusy(true);
      try {
        const results = await applyAction(workspace, tasks, action, data);
        const failed = results.filter(item => !item.succeeded);
        const completed = new Set(results.filter(item => item.succeeded).map(item => item.taskId));
        select(keys => keys.filter(key => !completed.has(String(key))));
        if (failed.length) modal.warning({
          title: '已更新 ' + completed.size + ' 张，' + failed.length + ' 张未更新',
          content: <BatchErrors results={failed} tasks={tasks} />, okText: '知道了',
        });
        else message.success('已更新 ' + completed.size + ' 张单据');
        onRefresh();
        data.reload();
      } finally { setBusy(false); }
    },
  };
  return <div ref={host} className={styles.workbench}>
    {navigation && <TaskNavigator readOnly={table.readOnly} data={data} onCollapse={() => setNavigation(false)}
      current={{ list, scope: state.scope, query: state.query, filters: state.filters }}
      onFilter={onFilter}
      onApply={view => {
        state.setScope(view.scope);
        state.setQuery(view.query);
        state.setFilters(view.filters);
        onFilter(view.list);
      }}
      onDrop={action => {
        ops.apply(dragged.current, action);
        dragged.current = [];
      }} />}
    <div className={styles.taskList}>
      {data.errors.length > 0 && <Alert type="warning" message={data.errors.join('、') + '未完整加载'}
        action={<Button size="small" onClick={data.reload}>重试</Button>} />}
      <TaskTable {...table} sort={state.sort} source={table.items}
        filtered={filtered || hasFilters(state) || state.scope === 'ended'}
        workspaceId={workspace} onPolicyChanged={onRefresh} items={items}
        loadMore={hasMore && !pending && !state.failed ? state.loadMoreTasks : undefined}
        positionKey={state.catalog.key + filterKey}
        loading={table.loading || pending}
        emptyText={filtered ? <Button type="link" onClick={() => onFilter({})}>没有匹配项，重置左侧筛选</Button> : table.emptyText}
        workbench={{ ops, selected, select: keys => { setSelectAll(false); select(keys); }, selectedId, drag: tasks => { dragged.current = tasks; },
          toolbar: <>
            <Button size="small" aria-expanded={navigation} onClick={() => setNavigation(!navigation)}>目录</Button>
            {mobile
              ? <Select aria-label="单据类型" value={list.kind ?? 'all'} options={kindOptions} onChange={changeKind} />
              : <Segmented size="small" value={list.kind ?? 'all'} options={kindOptions} onChange={changeKind} />}
            <Button size="small" loading={selectAll} disabled={table.readOnly || busy || pending || state.busy || state.failed ||
              !state.catalog.complete || (!items.length && !hasMore)}
              onClick={() => setSelectAll(true)}>
              全选匹配项{!pending && !hasMore && ' · ' + items.length}
            </Button>
            {filtered && <Button type="link" size="small" onClick={() => onFilter({})}>重置分类</Button>}
          </> }} />
    </div>
    {review?.(navigate)}
  </div>;
}
