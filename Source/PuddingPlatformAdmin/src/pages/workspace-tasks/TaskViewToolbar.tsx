import { useViewportMode } from '@/hooks/useViewportMode';
import { ResponsiveDrawer } from '@/components/ResponsiveOverlay';
import React from 'react';
import { Badge, Button, Segmented, Select } from 'antd';
import {
  type catalogSummary, clearTaskFilters, TaskFilters, TaskFilterStatus, TaskScopeSwitch, TaskSearchInput,
} from '@/components/tasks/TaskCatalogControls';
import type { useTaskCatalog } from '@/components/tasks/useTaskCatalog';
import type { WorkspaceAgentDto } from '@/services/platform/api';
import { useTaskBoardStyles } from './styles';
import { WorkspaceTaskFilters } from './WorkspaceTaskFilters';

type Catalog = ReturnType<typeof useTaskCatalog>;
export type WorkbenchView = Exclude<Catalog['taskView'], '待我确认'>;

interface TaskViewToolbarProps {
  state: Catalog;
  agents: WorkspaceAgentDto[];
  summary: ReturnType<typeof catalogSummary>;
  pipeline: boolean;
  catalogVisible: boolean;
  switchView: (view: WorkbenchView) => void;
  onShowPipeline: () => void;
}

function filterCount({ query, filters }: Catalog) {
  // 起止日期属于同一个筛选项，与“更多筛选”的计数保持一致。
  const { updatedFromUtc, updatedBeforeUtc, ...other } = filters;
  return [query.trim(), updatedFromUtc || updatedBeforeUtc, ...Object.values(other)].filter(Boolean).length;
}

export function TaskViewToolbar({
  state, agents, summary, pipeline, catalogVisible, switchView: changeView, onShowPipeline,
}: TaskViewToolbarProps) {
  const mobile = useViewportMode() === 'mobile';
  const [open, setOpen] = React.useState(false);
  const { styles, cx } = useTaskBoardStyles();
  const { taskView, filters, setFilters, setScope, catalog: { page, loadingMore } } = state;
  const { count } = summary;
  function switchView(view: WorkbenchView) {
    changeView(view);
    // 看板只显示未结束任务，带搜索词返回两种列表时应包含已结束的命中项。
    if (taskView === '任务看板' && (view === '列表' || view === '表格') && state.query.trim()) {
      setScope('all');
    }
  }
  const views = [
    { label: `层级列表 ${count('all')}`, value: '列表', title: '按父子任务分组，可用目录和分类快速筛选' },
    { label: '平铺表格', value: '表格', title: '按列查看任务，方便批量筛选和排序' },
    { label: `状态看板 ${count('active')}`, value: '任务看板', title: '按进度分列，查看哪些任务需要关注' },
    { label: '依赖关系图', value: 'DAG 流程图', title: '查看任务的先后顺序和可并行的任务' },
  ];
  const filterControls = (
    <>
      <TaskFilters
        state={state}
        agents={agents}
        summary={summary}
        showScope={false}
        showStatus={false}
        activeSelectClassName={styles.filterSelectActive}
      >
        <WorkspaceTaskFilters state={state} agents={agents} activeSelectClassName={styles.filterSelectActive} />
      </TaskFilters>
      {!mobile && <span className={styles.filterDivider} aria-hidden="true" />}
      {(['onlyAutoDispatch', 'onlyBlocked', 'onlyPendingForMe'] as const).map(key => (
        <button key={key} type="button" aria-pressed={!!filters[key]}
          className={cx(styles.quickFilterBtn, filters[key] && (
            key === 'onlyBlocked' ? styles.quickFilterDangerActive : styles.quickFilterBtnActive
          ))}
          onClick={() => {
            if (!filters[key] && key !== 'onlyAutoDispatch' && state.scope === 'ended') setScope('active');
            setFilters({ ...filters, [key]: !filters[key] || undefined });
          }}>
          {key === 'onlyBlocked' ? '仅看阻塞' : key === 'onlyPendingForMe' ? '仅看待我确认' : '自动调度'}
        </button>
      ))}
    </>
  );
  if (mobile) {
    const activeCount = filterCount(state);
    return (
      <div className={styles.mobileToolbar}>
        <Select<WorkbenchView | 'pipeline'>
          aria-label="任务视图"
          value={pipeline ? 'pipeline' : taskView as WorkbenchView}
          onChange={view => view === 'pipeline' ? onShowPipeline() : switchView(view)}
          options={[...views, { value: 'pipeline', label: '流水线运行' }]}
        />
        {catalogVisible && <>
          {page?.nextCursor && (
            <Button loading={loadingMore} onClick={() => void state.loadMoreTasks()}>加载更多</Button>
          )}
          <Badge count={activeCount}>
            <Button aria-expanded={open} onClick={() => setOpen(true)}>
              {state.scope === 'active' ? '筛选' : state.scope === 'ended' ? '已结束 · 筛选' : '全部 · 筛选'}
            </Button>
          </Badge>
          <ResponsiveDrawer open={open} title="筛选任务" onClose={() => setOpen(false)}
            extra={<Button type="primary" onClick={() => setOpen(false)}>完成</Button>}>
            <div className={styles.mobileFilters}>
              <TaskSearchInput state={state} />
              <TaskScopeSwitch state={state} summary={summary} />
              {filterControls}
              <Button onClick={() => { clearTaskFilters(state); setScope('active'); }}>清除筛选</Button>
            </div>
          </ResponsiveDrawer>
          <TaskFilterStatus state={state} summary={summary} />
        </>}
      </div>
    );
  }
  return (
    <div className={styles.toolbar}>
      <div className={styles.toolbarRow}>
        <div className={styles.toolbarLeft}>
          <Segmented
            size="small"
            aria-label="任务视图"
            value={pipeline ? '' : taskView}
            onChange={value => {
              if (value === '列表' || value === '表格' || value === '任务看板' || value === 'DAG 流程图')
                switchView(value);
            }}
            options={views}
          />
          <Button size="small" type={pipeline ? 'primary' : 'default'} onClick={onShowPipeline}>流水线运行</Button>
          {catalogVisible && (
            <>
              <div style={{ width: 260 }}><TaskSearchInput state={state} /></div>
              <TaskScopeSwitch state={state} summary={summary} />
            </>
          )}
        </div>
        {catalogVisible && (
          <div className={styles.toolbarRight}>
            <TaskFilterStatus state={state} summary={summary} />
            {page?.nextCursor && (
              <>
                <span>已加载 {page.items.length} / {count(state.scope)}</span>
                <Button size="small" loading={loadingMore} onClick={() => void state.loadMoreTasks()}>
                  加载更多
                </Button>
              </>
            )}
          </div>
        )}
      </div>
      {catalogVisible && <div className={styles.filterRow}>{filterControls}</div>}
    </div>
  );
}
