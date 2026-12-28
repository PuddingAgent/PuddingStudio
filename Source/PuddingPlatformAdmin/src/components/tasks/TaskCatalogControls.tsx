import React from 'react';
import { Button, Input, Segmented, Select, Tooltip } from 'antd';
import { SearchOutlined } from '@ant-design/icons';
import type { WorkspaceAgentDto } from '@/services/platform/api';
import type { TaskScope } from '@/pages/workspace-tasks/types';
import type { useTaskCatalog } from './useTaskCatalog';
import { boardKeys, endedTask, scopeDescriptions, scopes } from './taskProgress';

type Catalog = ReturnType<typeof useTaskCatalog>;
type FilterState = Pick<Catalog, 'query' | 'setQuery' | 'taskView' | 'setTaskView' | 'scope' | 'setScope' | 'filters' | 'setFilters'>;

export function catalogSummary(catalog: Catalog['catalog'], overviewError: boolean) {
  const { page } = catalog;
  const complete = catalog.complete && !overviewError;
  return {
    complete,
    count: (kind: TaskScope) => complete && page ? page.counts[kind] : '同步中',
    boardCount: (tone: keyof typeof boardKeys) => complete ? page?.counts.board[boardKeys[tone]] : undefined,
  };
}

export function hasFilters({ query, filters }: FilterState) {
  return !!query.trim() || Object.values(filters).some(Boolean);
}

export function clearTaskFilters(state: FilterState) {
  state.setQuery('');
  state.setFilters({});
}

export function applyScopeChange(state: FilterState, next: TaskScope) {
  const { filters, setFilters, setScope } = state;
  if (next === 'ended') {
    const patch = {
      ...filters,
      boardBucket: undefined,
      onlyBlocked: undefined,
      onlyPendingForMe: undefined,
      status: filters.status && !endedTask(filters.status) ? undefined : filters.status,
    };
    if (
      patch.boardBucket !== filters.boardBucket ||
      patch.onlyBlocked !== filters.onlyBlocked ||
      patch.onlyPendingForMe !== filters.onlyPendingForMe ||
      patch.status !== filters.status
    ) {
      setFilters(patch);
    }
  } else if (next === 'active') {
    const patch = {
      ...filters,
      outcome: undefined,
      status: filters.status && endedTask(filters.status) ? undefined : filters.status,
    };
    if (patch.outcome !== filters.outcome || patch.status !== filters.status) {
      setFilters(patch);
    }
  }
  setScope(next);
}

export function TaskSearchInput({ state }: { state: FilterState }) {
  const { query, setQuery, setTaskView, setScope } = state;
  return (
    <Input
      size="small"
      prefix={<SearchOutlined />}
      allowClear
      value={query}
      maxLength={300}
      aria-label="按标题、编号、执行者或结果搜索"
      onChange={(e) => {
        if (!query.trim() && e.target.value.trim()) {
          if (state.taskView !== '表格') setTaskView('列表');
          setScope('all');
        }
        setQuery(e.target.value);
      }}
      placeholder="搜索标题、编号（如 #256、256_01）或执行者"
    />
  );
}

export function TaskScopeSwitch({ state, summary }: {
  state: FilterState;
  summary: ReturnType<typeof catalogSummary>;
}) {
  const { taskView, scope } = state;
  if (taskView === '任务看板') return null;
  return (
    <Segmented
      size="small"
      aria-label="任务范围"
      value={scope}
      onChange={(value) => applyScopeChange(state, value as TaskScope)}
      options={(Object.keys(scopes) as TaskScope[]).map(kind => ({
        value: kind,
        label: (
          <Tooltip title={scopeDescriptions[kind]} mouseEnterDelay={0.4}>
            <span>{scopes[kind]} {summary.count(kind)}</span>
          </Tooltip>
        ),
      }))}
    />
  );
}

export function TaskFilterStatus({ state, summary }: {
  state: FilterState;
  summary: ReturnType<typeof catalogSummary>;
}) {
  const { count, complete } = summary;
  const ended = count('ended');
  const suggestEnded = state.scope === 'active' && count('active') === 0 &&
    typeof ended === 'number' && ended > 0;
  const filtered = hasFilters(state);
  if (!filtered && !suggestEnded) return null;
  return (
    <span style={{ display: 'inline-flex', flexWrap: 'wrap', alignItems: 'center', gap: 6, fontSize: 12, color: 'var(--pudding-chat-text-muted)' }}>
      <span role="status">{!filtered ? '当前没有未结束任务' : complete
        ? `共命中 ${count('all')} 条（未结束 ${count('active')} / 已结束 ${ended}）`
        : '筛选结果同步中'}</span>
      {suggestEnded && (
        <Button size="small" type="primary" onClick={() => {
          if (state.taskView === '任务看板') state.setTaskView('列表');
          applyScopeChange(state, 'ended');
        }}>
          查看已结束 {ended} 条
        </Button>
      )}
      {filtered && <Button type="link" size="small" style={{ paddingInline: 4 }} onClick={() => clearTaskFilters(state)}>清除筛选</Button>}
    </span>
  );
}

export function TaskFilters({ state, agents, summary, activeSelectClassName, showScope = true, showStatus = true, children }: {
  state: FilterState;
  agents: WorkspaceAgentDto[];
  summary: ReturnType<typeof catalogSummary>;
  activeSelectClassName?: string;
  showScope?: boolean;
  showStatus?: boolean;
  children?: React.ReactNode;
}) {
  const { setScope, setTaskView, filters, setFilters } = state;
  return (
    <>
      {showScope && <TaskScopeSwitch state={state} summary={summary} />}
      <Select size="small" allowClear showSearch optionFilterProp="label"
        className={filters.executorId ? activeSelectClassName : undefined}
        aria-label="筛选执行者" placeholder="执行者不限" value={filters.executorId}
        options={agents.map(agent => ({ label: agent.displayName || agent.name || '智能体', value: agent.agentId }))}
        onChange={executorId => setFilters({ ...filters, executorId })} />
      <Select size="small" allowClear aria-label="筛选优先级" placeholder="优先级不限"
        className={filters.priority ? activeSelectClassName : undefined}
        value={filters.priority} onChange={priority => setFilters({ ...filters, priority })}
        options={['p0', 'p1', 'p2', 'p3'].map(value => ({ value, label: value.toUpperCase() }))} />
      <Select size="small" allowClear aria-label="筛选结案结果" placeholder="结果不限"
        className={filters.outcome ? activeSelectClassName : undefined}
        value={filters.outcome} options={['已办结', '验收通过', '讨论已结束', '已关闭', '已取消'].map(value => ({ value }))}
        onChange={outcome => {
          if (outcome) {
            setFilters({
              ...filters,
              outcome,
              boardBucket: undefined,
              onlyBlocked: undefined,
              onlyPendingForMe: undefined,
              status: filters.status && !endedTask(filters.status) ? undefined : filters.status,
            });
            setScope('ended');
            if (state.taskView !== '表格') setTaskView('列表');
          } else {
            setFilters({ ...filters, outcome });
          }
        }} />
      {children}
      {showStatus && <TaskFilterStatus state={state} summary={summary} />}
    </>
  );
}
