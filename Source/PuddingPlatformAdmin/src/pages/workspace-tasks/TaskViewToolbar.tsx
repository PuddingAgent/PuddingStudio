import React from 'react';
import { Button, Segmented } from 'antd';
import {
  type catalogSummary, TaskFilters, TaskFilterStatus, TaskScopeSwitch, TaskSearchInput,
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

export function TaskViewToolbar({
  state, agents, summary, pipeline, catalogVisible, switchView, onShowPipeline,
}: TaskViewToolbarProps) {
  const { styles, cx } = useTaskBoardStyles();
  const { taskView, filters, setFilters, setScope, catalog: { page, loadingMore } } = state;
  const { count } = summary;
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
            options={[
              { label: `列表 ${count('all')}`, value: '列表' },
              { label: '表格', value: '表格' },
              { label: `任务看板 ${count('active')}`, value: '任务看板' },
              { label: 'DAG 流程图', value: 'DAG 流程图' },
            ]}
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
      {catalogVisible && (
        <div className={styles.filterRow}>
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
          <span className={styles.filterDivider} aria-hidden="true" />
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
        </div>
      )}
    </div>
  );
}
