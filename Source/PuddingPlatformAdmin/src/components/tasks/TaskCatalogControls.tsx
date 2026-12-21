import React from 'react';
import { Button, Input, Select } from 'antd';
import { SearchOutlined } from '@ant-design/icons';
import type { WorkspaceAgentDto } from '@/services/platform/api';
import type { TaskScope } from '@/pages/workspace-tasks/types';
import type { useTaskCatalog } from './useTaskCatalog';
import { boardKeys, scopes } from './taskProgress';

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

export function TaskSearchInput({ state }: { state: FilterState }) {
  const { query, setQuery, setTaskView, setScope } = state;
  return (
    <Input
      prefix={<SearchOutlined />}
      allowClear
      value={query}
      maxLength={300}
      aria-label="按标题、编号、执行者或结果搜索"
      onChange={(e) => {
        if (!query.trim() && e.target.value.trim()) {
          setTaskView('列表');
          setScope('all');
        }
        setQuery(e.target.value);
      }}
      placeholder="搜索全部任务，含已结束"
    />
  );
}

export function TaskFilters({ state, agents, summary, children }: {
  state: FilterState;
  agents: WorkspaceAgentDto[];
  summary: ReturnType<typeof catalogSummary>;
  children?: React.ReactNode;
}) {
  const { taskView, scope, setScope, setTaskView, filters, setFilters } = state;
  const { count, complete } = summary;
  const board = taskView === '任务看板';
  return (
    <>
      {!board && (Object.keys(scopes) as Array<keyof typeof scopes>).map(kind => (
        <Button key={kind} size="small" aria-pressed={kind === scope}
          type={kind === scope ? 'default' : 'text'} onClick={() => setScope(kind)}>
          {scopes[kind]} {count(kind)}
        </Button>
      ))}
      <Select size="small" allowClear showSearch optionFilterProp="label"
        aria-label="筛选执行者" placeholder="执行者不限" value={filters.executorId}
        options={agents.map(agent => ({ label: agent.displayName || agent.name || 'Agent', value: agent.agentId }))}
        onChange={executorId => setFilters({ ...filters, executorId })} />
      <Select size="small" allowClear aria-label="筛选优先级" placeholder="优先级不限"
        value={filters.priority} onChange={priority => setFilters({ ...filters, priority })}
        options={['p0', 'p1', 'p2', 'p3'].map(value => ({ value, label: value.toUpperCase() }))} />
      <Select size="small" allowClear aria-label="筛选结案结果" placeholder="结果不限"
        value={filters.outcome} options={['验收通过', '讨论已结束', '已关闭', '已取消'].map(value => ({ value }))}
        onChange={outcome => {
          setFilters({ ...filters, outcome });
          if (outcome) { setScope('ended'); setTaskView('列表'); }
        }} />
      {children}
      {hasFilters(state) && <>
        <span role="status">{scopes[scope]} · {complete ? '命中 ' + count(scope) + ' 条' : '同步中'}</span>
        <Button type="link" size="small" onClick={() => clearTaskFilters(state)}>清除筛选</Button>
      </>}
    </>
  );
}
