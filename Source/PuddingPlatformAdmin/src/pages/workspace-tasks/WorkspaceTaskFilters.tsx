import React, { useState } from 'react';
import { Button, Input, Popover, Select } from 'antd';
import dayjs from 'dayjs';
import type { WorkspaceAgentDto } from '@/services/platform/api';
import type { TaskFilters } from '@/components/tasks/taskListPagination';
import type { useTaskCatalog } from '@/components/tasks/useTaskCatalog';
import { boardKeys, boardTones, endedTask, groups } from '@/components/tasks/taskProgress';
import { taskStatusOption } from '@/services/platform/taskStatus';
import { TASK_STATUS_WIRES } from './types';

type State = Pick<ReturnType<typeof useTaskCatalog>, 'filters' | 'setFilters' | 'scope' | 'setScope' | 'taskView' | 'setTaskView'>;
type Props = { state: State; agents: WorkspaceAgentDto[] };

function MoreFilters({ state, agents, close }: Props & { close: () => void }) {
  const { filters, setFilters, setScope, taskView, setTaskView, scope } = state;
  const id = React.useId();
  const [preferredAgentId, setPreferred] = useState(filters.preferredAgentId);
  const [status, setStatus] = useState(filters.status);
  const [branch, setBranch] = useState(filters.branch ?? '');
  const [workflow, setWorkflow] = useState(filters.workflow ?? '');
  const [from, setFrom] = useState(filters.updatedFromUtc ? dayjs(filters.updatedFromUtc).format('YYYY-MM-DD') : '');
  const [to, setTo] = useState(filters.updatedBeforeUtc
    ? dayjs(filters.updatedBeforeUtc).subtract(1, 'day').format('YYYY-MM-DD') : '');
  const invalid = !!(from && to && from > to);
  const apply = (event: React.FormEvent) => {
    event.preventDefault();
    if (invalid) return;
    // Calendar days are local. Advance one day before converting to UTC, including across DST.
    const next: TaskFilters = {
      ...filters, preferredAgentId, status,
      branch: branch.trim() || undefined, workflow: workflow.trim() || undefined,
      updatedFromUtc: from ? dayjs(from).toISOString() : undefined,
      updatedBeforeUtc: to ? dayjs(to).add(1, 'day').toISOString() : undefined,
    };
    if (status && status !== filters.status) {
      if (endedTask(status)) {
        next.boardBucket = undefined;
        if (taskView === '任务看板') setTaskView('列表');
        if (scope === 'active') setScope('ended');
      } else if (scope === 'ended') setScope('active');
    }
    setFilters(next);
    close();
  };
  return (
    <form onSubmit={apply} style={{
      display: 'grid', gap: 10, alignItems: 'center',
      gridTemplateColumns: 'auto minmax(0, 1fr)', width: 'min(350px, 80vw)',
    }}>
      <label htmlFor={id + '-preferred'}>首选智能体</label>
      <Select id={id + '-preferred'} allowClear showSearch optionFilterProp="label" aria-label="筛选首选智能体"
        placeholder="不限" value={preferredAgentId} onChange={setPreferred}
        options={agents.map(a => ({ value: a.agentId, label: a.displayName || a.name || a.agentId }))} />
      <label htmlFor={id + '-status'}>原始状态</label>
      <Select id={id + '-status'} allowClear aria-label="筛选原始状态" placeholder="不限"
        value={status} onChange={setStatus}
        options={TASK_STATUS_WIRES.map(value => ({ value, label: taskStatusOption(value) }))} />
      <label htmlFor={id + '-branch'}>分支</label>
      <Input id={id + '-branch'} allowClear placeholder="完整分支名" value={branch}
        maxLength={300} onChange={e => setBranch(e.target.value)} />
      <label htmlFor={id + '-workflow'}>工作流</label>
      <Input id={id + '-workflow'} allowClear placeholder="全名、工作流 ID 或运行 ID" value={workflow}
        maxLength={300} onChange={e => setWorkflow(e.target.value)} />
      <span style={{ gridColumn: '1 / -1' }}>更新时间（含起止日）</span>
      <div style={{ gridColumn: '1 / -1', display: 'flex', flexWrap: 'wrap', alignItems: 'center', gap: 6 }}>
        <Input style={{ flex: 1 }} type="date" aria-label="更新起始日" value={from} onChange={e => setFrom(e.target.value)} />
        至
        <Input style={{ flex: 1 }} type="date" aria-label="更新截止日" value={to} onChange={e => setTo(e.target.value)} />
      </div>
      {invalid && <span style={{ gridColumn: '1 / -1' }} role="alert">截止日不能早于起始日</span>}
      <Button style={{ gridColumn: '1 / -1' }} type="primary" htmlType="submit" disabled={invalid}>应用筛选</Button>
    </form>
  );
}

export function WorkspaceTaskFilters({ state, agents, activeSelectClassName }: Props & { activeSelectClassName?: string }) {
  const [open, setOpen] = useState(false);
  const { filters, setFilters, taskView, scope, setScope } = state;
  const count = [filters.preferredAgentId, filters.status, filters.branch, filters.workflow,
    filters.updatedFromUtc || filters.updatedBeforeUtc].filter(Boolean).length;
  return <>
    {(taskView === '列表' || taskView === '表格') && scope !== 'ended' && (
      <Select size="small" allowClear aria-label="筛选看板列" placeholder="进展不限"
        className={filters.boardBucket ? activeSelectClassName : undefined}
        value={filters.boardBucket}
        options={boardTones.map(tone => ({ value: boardKeys[tone], label: groups[tone] }))}
        onChange={boardBucket => {
          if (boardBucket) {
            setFilters({ ...filters, boardBucket, outcome: undefined });
            setScope('active');
          } else {
            setFilters({ ...filters, boardBucket });
          }
        }} />
    )}
    <Popover trigger="click" placement="bottomRight" open={open} onOpenChange={setOpen} destroyOnHidden
      content={<MoreFilters state={state} agents={agents} close={() => setOpen(false)} />}>
      <Button size="small" aria-expanded={open} type={count ? 'primary' : 'default'}>
        更多筛选{count ? ` · ${count}` : ''}
      </Button>
    </Popover>
  </>;
}
